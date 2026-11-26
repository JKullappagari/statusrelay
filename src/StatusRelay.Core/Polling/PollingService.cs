using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;

namespace StatusRelay.Core.Polling;

/// <summary>
/// Background worker that polls each enabled source on its own schedule, detects changes,
/// saves state and passes events to the registered sinks. Configuration changes (for example an
/// edited sources file) are picked up without a restart.
/// </summary>
public sealed class PollingService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxBackOff = TimeSpan.FromHours(1);

    private readonly IOptionsMonitor<StatusRelayOptions> _options;
    private readonly IStatusStore _store;
    private readonly Dictionary<string, ISourceAdapter> _adapters;
    private readonly SourceTypeDetector _detector;
    private readonly IEnumerable<IStatusEventSink> _sinks;
    private readonly TimeProvider _clock;
    private readonly ILogger<PollingService> _logger;
    private readonly InstanceLease? _lease;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextDue = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DetectionResult> _detected = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _pushGate = new(1, 1);

    public PollingService(
        IOptionsMonitor<StatusRelayOptions> options,
        IStatusStore store,
        IEnumerable<ISourceAdapter> adapters,
        SourceTypeDetector detector,
        IEnumerable<IStatusEventSink> sinks,
        TimeProvider clock,
        ILogger<PollingService> logger,
        InstanceLease? lease = null)
    {
        _lease = lease;
        _options = options;
        _store = store;
        _adapters = adapters.ToDictionary(a => a.Type, StringComparer.OrdinalIgnoreCase);
        _detector = detector;
        _sinks = sinks;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Asks for one source (or all, when null) to be polled as soon as possible.</summary>
    public void RequestRefresh(string? sourceId = null)
    {
        var now = _clock.GetUtcNow();
        foreach (var key in _nextDue.Keys)
            if (sourceId is null || string.Equals(key, sourceId, StringComparison.OrdinalIgnoreCase))
                _nextDue[key] = now;
        _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WaitForStoreAsync(stoppingToken);
        if (stoppingToken.IsCancellationRequested) return;
        _logger.LogInformation("StatusRelay polling started with {Count} configured sources.", _options.CurrentValue.Sources.Count);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // On standby while another copy is active; checked each tick, so this one takes over if that one stops.
                if (_lease is null || await _lease.HoldAsync(stoppingToken)) await RunDueSourcesAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Polling cycle failed.");
            }

            try
            {
                await _wake.WaitAsync(Tick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>A database server may still be starting. The app keeps trying; /health reports unhealthy meanwhile.</summary>
    private async Task WaitForStoreAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _store.InitializeAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or TimeoutException or System.Net.Sockets.SocketException)
            {
                _logger.LogWarning("Could not reach the database, trying again in 5 seconds: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _clock, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunDueSourcesAsync(CancellationToken ct)
    {
        var options = _options.CurrentValue;
        var sources = EnabledSources(options);
        await _store.RemoveSourcesExceptAsync(sources.Select(s => s.EffectiveId).ToList(), ct);

        var now = _clock.GetUtcNow();
        var due = new List<SourceDefinition>();
        var stagger = 0;
        foreach (var source in sources.Where(s => !string.Equals(s.Type, SourceTypes.Inbound, StringComparison.OrdinalIgnoreCase)))
        {
            var id = source.EffectiveId;
            // New sources start shortly after each other rather than all at once.
            var next = _nextDue.GetOrAdd(id, _ => now.AddSeconds(stagger++ * 2));
            if (next <= now && !_running.ContainsKey(id)) due.Add(source);
        }

        if (due.Count == 0) return;

        using var throttle = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentPolls));
        await Task.WhenAll(due.Select(async source =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                await PollAsync(source, options, ct);
            }
            finally
            {
                throttle.Release();
            }
        }));
    }

    /// <summary>Enabled sources with usable ids. Duplicate ids keep the first and log a warning.</summary>
    public IReadOnlyList<SourceDefinition> EnabledSources(StatusRelayOptions options)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceDefinition>();
        foreach (var source in options.Sources.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Url)))
        {
            if (!seen.Add(source.EffectiveId))
            {
                _logger.LogWarning("Source id '{Id}' is used more than once; only the first is polled.", source.EffectiveId);
                continue;
            }
            result.Add(source);
        }
        return result;
    }

    internal async Task PollAsync(SourceDefinition source, StatusRelayOptions options, CancellationToken ct)
    {
        var id = source.EffectiveId;
        if (!_running.TryAdd(id, 0)) return;
        try
        {
            var interval = source.PollInterval ?? options.DefaultPollInterval;
            if (interval < options.MinimumPollInterval) interval = options.MinimumPollInterval;

            var previous = _store.GetSource(id);
            var name = string.IsNullOrWhiteSpace(source.Name) ? id : source.Name;
            var started = _clock.GetUtcNow();
            _nextDue[id] = started + interval;

            string? type = null;
            try
            {
                (type, var effective) = await ResolveAsync(source, ct);
                if (!_adapters.TryGetValue(type, out var adapter))
                    throw new SourceFormatException($"Unknown source type '{type}'. Known types: {string.Join(", ", _adapters.Keys)}.");

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(options.RequestTimeout * 2);
                var snapshot = await adapter.FetchAsync(effective, timeout.Token);

                var now = _clock.GetUtcNow();
                var comparison = ChangeDetector.Compare(id, name, previous?.Snapshot, previous?.FirstSeen, snapshot, now);
                var events = comparison.Events.ToList();
                if (previous is { IsFailing: true })
                    events.Add(SourceEvent(StatusEventKind.SourceRecovered, id, name, now, "Polling works again."));

                await _store.SaveSourceAsync(new SourceState
                {
                    SourceId = id,
                    Name = name,
                    ResolvedType = type,
                    Url = source.Url,
                    Snapshot = snapshot,
                    LastCheckedAt = now,
                    LastSuccessAt = now,
                    FirstSeen = comparison.FirstSeen,
                }, ct);

                await PublishAsync(events, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var failures = (previous?.ConsecutiveFailures ?? 0) + 1;
                var message = ex is TaskCanceledException ? "The request timed out." : ex.Message;
                _logger.LogWarning("Polling {Source} failed ({Failures} in a row): {Message}", name, failures, message);

                _nextDue[id] = _clock.GetUtcNow() + RetryDelay(failures, interval);

                var now = _clock.GetUtcNow();
                await _store.SaveSourceAsync((previous ?? new SourceState { SourceId = id, Name = name }) with
                {
                    Name = name,
                    ResolvedType = type ?? previous?.ResolvedType,
                    Url = source.Url,
                    LastCheckedAt = now,
                    LastError = message,
                    ConsecutiveFailures = failures,
                }, ct);

                if (failures == 3)
                    await PublishAsync([SourceEvent(StatusEventKind.SourceFailing, id, name, now, message)], ct);
            }
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Handles a message pushed by a provider. Unlike a poll, the very first one raises events:
    /// it is news, not a baseline of what was already open.
    /// </summary>
    public async Task ApplyPushAsync(SourceDefinition source, Func<SourceSnapshot?, SourceSnapshot> update, CancellationToken ct)
    {
        var id = source.EffectiveId;
        await _pushGate.WaitAsync(ct);
        try
        {
            // Read, compare and save as one step in the database, so a push that reaches another copy at the same
            // moment starts from this one's result instead of the same old snapshot.
            var now = _clock.GetUtcNow();
            var name = string.IsNullOrWhiteSpace(source.Name) ? id : source.Name;
            IReadOnlyList<StatusEvent> events = [];
            await _store.UpdateSourceAsync(id, previous =>
            {
                var snapshot = update(previous?.Snapshot);
                var comparison = ChangeDetector.Compare(id, name, previous?.Snapshot ?? new SourceSnapshot(), previous?.FirstSeen, snapshot, now);
                events = comparison.Events;
                return new SourceState
                {
                    SourceId = id,
                    Name = name,
                    ResolvedType = SourceTypes.Inbound,
                    Url = source.Url,
                    Snapshot = snapshot,
                    LastCheckedAt = now,
                    LastSuccessAt = now,
                    FirstSeen = comparison.FirstSeen,
                };
            }, ct);
            await PublishAsync(events, ct);
        }
        finally
        {
            _pushGate.Release();
        }
    }

    /// <summary>
    /// Retries quickly after the first two failures, since most are brief. A source that keeps failing is
    /// then tried less often: the normal interval, doubling each time, up to an hour.
    /// </summary>
    internal static TimeSpan RetryDelay(int failures, TimeSpan interval)
    {
        if (failures < 3) return TimeSpan.FromSeconds(Math.Min(interval.TotalSeconds, 30 * failures));
        var longest = interval > MaxBackOff ? interval : MaxBackOff;
        var delay = interval * Math.Pow(2, Math.Min(failures - 3, 20));
        return delay < longest ? delay : longest;
    }

    /// <summary>
    /// Returns the adapter type to use and the source definition to pass to it. For "auto" sources the
    /// detection result is cached and applied to a copy, so the configured definition is never changed.
    /// </summary>
    private async Task<(string Type, SourceDefinition Effective)> ResolveAsync(SourceDefinition source, CancellationToken ct)
    {
        if (!string.Equals(source.Type, SourceTypes.Auto, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(source.Type))
            return (source.Type.Trim().ToLowerInvariant(), source);

        var key = source.EffectiveId + "|" + source.Url;
        if (!_detected.TryGetValue(key, out var detection))
        {
            detection = await _detector.DetectAsync(source.Url, ct);
            if (!detection.Success)
                throw new SourceFormatException("Could not detect the source type: " + detection.Explanation);
            _detected[key] = detection;
            _logger.LogInformation("Detected {Source} as {Type}: {Explanation}", source.Name, detection.Type, detection.Explanation);
        }

        var effective = new SourceDefinition
        {
            Id = source.EffectiveId,
            Name = source.Name,
            Type = detection.Type!,
            // Detection may find a better URL, such as the feed a page links to.
            Url = detection.Type == SourceTypes.Rss ? detection.Url : source.Url,
            PollInterval = source.PollInterval,
            Enabled = source.Enabled,
            Components = source.Components,
            Settings = new Dictionary<string, string>(source.Settings, StringComparer.OrdinalIgnoreCase),
        };
        foreach (var (k, v) in detection.Settings) effective.Settings.TryAdd(k, v);
        return (detection.Type!, effective);
    }

    /// <summary>Records events and passes them to the sinks, for parts of the app other than polling.</summary>
    public Task PublishEventsAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct) => PublishAsync(events, ct);

    private async Task PublishAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct)
    {
        if (events.Count == 0) return;
        await _store.AppendEventsAsync(events, ct);
        foreach (var sink in _sinks)
        {
            try
            {
                await sink.HandleAsync(events, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Event sink {Sink} failed.", sink.GetType().Name);
            }
        }
    }

    private static StatusEvent SourceEvent(StatusEventKind kind, string id, string name, DateTimeOffset at, string message) => new()
    {
        At = at,
        SourceId = id,
        SourceName = name,
        Kind = kind,
        Title = kind == StatusEventKind.SourceFailing ? $"Cannot read {name}" : $"{name} can be read again",
        Impact = ServiceHealth.Unknown,
        Message = message,
    };
}
