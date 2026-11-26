using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Storage;

namespace StatusRelay.Core.Notifications;

/// <summary>Finds the channels each new event should go to and queues it in the delivery log.</summary>
public sealed class NotificationRouter(ChannelRegistry channels, INotificationLog log, TimeProvider clock) : IStatusEventSink
{
    public async Task HandleAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var queued = new List<QueuedNotification>();
        foreach (var channel in channels.Usable())
        {
            foreach (var e in events.Where(e => NotificationRules.Matches(channel, e)))
            {
                var holdUntil = NotificationRules.HoldUntil(channel, e, now);
                queued.Add(new QueuedNotification(e.Id, channel.EffectiveId, now, holdUntil ?? now, holdUntil is not null));
            }
        }
        await log.EnqueueAsync(queued, ct);
    }
}

/// <summary>The configured channels, and what is stopping any of them from sending.</summary>
public sealed class ChannelRegistry(IOptionsMonitor<StatusRelayOptions> options, IEnumerable<INotificationChannel> senders)
{
    private readonly Dictionary<string, INotificationChannel> _senders = senders.ToDictionary(s => s.Type, StringComparer.OrdinalIgnoreCase);

    /// <summary>All configured channels with a usable id. A repeated id keeps the first.</summary>
    public IReadOnlyList<ChannelDefinition> All() =>
        options.CurrentValue.Channels
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) || !string.IsNullOrWhiteSpace(c.Id))
            .DistinctBy(c => c.EffectiveId, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Enabled channels with nothing wrong in their settings.</summary>
    public IReadOnlyList<ChannelDefinition> Usable() => All().Where(c => c.Enabled && FindProblem(c) is null).ToList();

    public ChannelDefinition? Find(string id) => All().FirstOrDefault(c => string.Equals(c.EffectiveId, id, StringComparison.OrdinalIgnoreCase));

    public INotificationChannel? Sender(ChannelDefinition channel) => _senders.GetValueOrDefault(channel.Type);

    public string? FindProblem(ChannelDefinition channel)
    {
        if (Sender(channel) is not { } sender)
            return $"'{channel.Type}' is not a channel type. Use: {string.Join(", ", _senders.Keys.Order())}.";
        try
        {
            return NotificationRules.FindProblem(channel) ?? sender.FindProblem(channel);
        }
        catch (InvalidOperationException ex)
        {
            // A secret reference that can't be read, for example an environment variable that isn't set.
            return ex.Message;
        }
    }
}

/// <summary>
/// Works through the delivery log. Each channel keeps its own order and its own back-off, and runs on its
/// own, so one slow or unavailable service delays only its own messages, never another channel's. Because the log is in the database, messages
/// waiting for a retry survive a restart.
/// </summary>
public sealed class NotificationDispatcher(
    ChannelRegistry channels,
    INotificationLog log,
    IOptionsMonitor<StatusRelayOptions> options,
    TimeProvider clock,
    ILogger<NotificationDispatcher> logger,
    InstanceLease? lease = null) : BackgroundService
{
    private const int MaxPerTick = 20;
    public const int MaxAttempts = 8;

    /// <summary>
    /// After this many failed attempts a message waits on its own, so newer messages can pass it. Until then the whole
    /// channel waits, which keeps the order and gives a service that is down room to recover, unless the next message
    /// gets through when tried once (see TrySendAsync).
    /// </summary>
    public const int HoldChannelAttempts = 3;

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Pacing = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TestInterval = TimeSpan.FromSeconds(30);

    // Long enough that a message held for a whole quiet period still goes out.
    private static readonly TimeSpan MaxWaiting = TimeSpan.FromHours(48);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastTest = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Doesn't wait for the sends: a channel still busy from an earlier round is skipped, the rest carry on.
                // Ticks every 5 s, so on the active copy this is also what keeps the lease renewed.
                if (lease is null || await lease.HoldAsync(stoppingToken)) await StartRoundsAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Sending notifications failed.");
            }

            try
            {
                await Task.Delay(Tick, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Let sends in progress see the cancellation and finish before the app shuts down. Rounds never throw.
        await Task.WhenAll(_running.Values);
    }

    /// <summary>One round for every channel, waiting until all have finished. Used by tests.</summary>
    internal async Task RunOnceAsync(CancellationToken ct) => await Task.WhenAll(await StartRoundsAsync(ct));

    /// <summary>Starts a round for each channel that isn't still busy with the last one, and returns the rounds started.</summary>
    internal async Task<IReadOnlyList<Task>> StartRoundsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();

        // Old alerts are no use to anyone: a channel that was off for a week should not replay it.
        await log.ExpireAsync(now - MaxWaiting, ct);
        if (now - _lastPrune > TimeSpan.FromHours(1))
        {
            await log.PruneAsync(now - TimeSpan.FromDays(30), ct);
            _lastPrune = now;
        }

        var started = new List<Task>();
        foreach (var channel in channels.Usable())
        {
            if (_running.TryGetValue(channel.EffectiveId, out var busy) && !busy.IsCompleted) continue;
            var round = RunChannelAsync(channel, ct);
            _running[channel.EffectiveId] = round;
            started.Add(round);
        }
        return started;
    }

    private async Task RunChannelAsync(ChannelDefinition channel, CancellationToken ct)
    {
        try
        {
            // Off the calling thread, so reading one channel's queue never holds up starting the others.
            await Task.Run(() => SendDueAsync(channel, ct), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Sending notifications to {Channel} failed.", channel.Name);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task SendDueAsync(ChannelDefinition channel, CancellationToken ct)
    {
        var id = channel.EffectiveId;
        var due = log.GetDue(id, clock.GetUtcNow(), 200);
        var publicUrl = options.CurrentValue.PublicUrl;

        var items = due.Where(d => !d.IsDigest).Take(MaxPerTick).ToList();
        for (var i = 0; i < items.Count; i++)
        {
            // If this message fails, one try of the next tells whether the message or the service is the problem.
            var next = i + 1 < items.Count ? items[i + 1] : null;
            var probed = false;
            Func<Task<bool>>? probe = next is null ? null : async () =>
            {
                probed = true;
                await Task.Delay(Pacing, clock, ct);
                return await TrySendAsync(channel, MessageRenderer.Render(channel, next.Event, publicUrl), [next], ct);
            };

            var carryOn = await TrySendAsync(channel, MessageRenderer.Render(channel, items[i].Event, publicUrl), [items[i]], ct, probe);
            if (probed) i++;
            if (!carryOn) return;
            await Task.Delay(Pacing, clock, ct);
        }

        var digest = due.Where(d => d.IsDigest).ToList();
        if (digest.Count > 0)
            await TrySendAsync(channel, MessageRenderer.RenderDigest(digest.Select(d => d.Event).ToList(), publicUrl), digest, ct);
    }

    /// <summary>
    /// Returns false when the channel should stop for now, because its service looks unavailable. <paramref name="probe"/>
    /// sends the next message and says whether the channel can carry on.
    /// </summary>
    private async Task<bool> TrySendAsync(ChannelDefinition channel, NotificationMessage message, IReadOnlyList<DueNotification> items, CancellationToken ct, Func<Task<bool>>? probe = null)
    {
        var id = channel.EffectiveId;
        var eventIds = items.Select(i => i.Event.Id).ToList();
        try
        {
            await Send(channel, message, ct);
            await log.MarkSentAsync(id, eventIds, clock.GetUtcNow(), ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error = SafeError(ex);
            var attempts = items.Max(i => i.Attempts) + 1;
            logger.LogWarning("Notification to {Channel} failed (attempt {Attempts}): {Error}", channel.Name, attempts, error);

            if (ex is NotificationException { Permanent: true } || attempts >= MaxAttempts)
            {
                // Giving up on this message; the next one may still work.
                await log.MarkFailedAsync(id, eventIds, attempts, error, clock.GetUtcNow(), ct);
                return ex is NotificationException { Permanent: true };
            }

            // A message may be the problem itself (a 5xx only it causes), so it shouldn't block the rest for long.
            // When the service answered with an error and didn't ask us to back off, the next message is tried once:
            // if that gets through, only this one waits. A timeout, a refused connection or Retry-After means the
            // service is down or busy, so the channel waits without probing. Either way, after HoldChannelAttempts
            // a message waits on its own; if the service is really down, the next one fails too and holds the channel.
            var retryAfter = (ex as NotificationException)?.RetryAfter;
            var alone = attempts >= HoldChannelAttempts;
            if (!alone && probe is not null && ex is NotificationException && retryAfter is null)
                alone = await probe();
            var wait = retryAfter ?? RetryDelay(attempts);
            await log.PostponeAsync(id, eventIds, attempts, error, clock.GetUtcNow() + wait, ct, holdChannel: !alone);
            return alone;
        }
    }

    /// <summary>1, 2, 4, 8, 16 and 32 minutes, then hourly.</summary>
    internal static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(attempts - 1, 10))));

    /// <summary>Sends a sample message straight away, for the dashboard's "Send test" button. Limited so it can't be used to flood a channel.</summary>
    public async Task<string?> SendTestAsync(ChannelDefinition channel, CancellationToken ct)
    {
        if (channels.FindProblem(channel) is { } problem) return problem;

        var now = clock.GetUtcNow();
        var id = channel.EffectiveId;
        var last = _lastTest.GetValueOrDefault(id, DateTimeOffset.MinValue);
        if (now - last < TestInterval) return "A test was sent a moment ago. Try again in 30 seconds.";
        _lastTest[id] = now;

        try
        {
            await Send(channel, MessageRenderer.RenderTest(channel, options.CurrentValue.PublicUrl), ct);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return SafeError(ex);
        }
    }

    private Task Send(ChannelDefinition channel, NotificationMessage message, CancellationToken ct) =>
        channels.Sender(channel)!.SendAsync(channel, message, ct);

    /// <summary>What can be stored and shown. Other exceptions could quote a webhook address, which is a secret.</summary>
    internal static string SafeError(Exception ex) => ex switch
    {
        NotificationException => ex.Message,
        InvalidOperationException => ex.Message,
        TaskCanceledException => "The request timed out.",
        HttpRequestException http => $"Could not reach the server ({http.HttpRequestError}).",
        _ => $"Could not send the message ({ex.GetType().Name}).",
    };
}
