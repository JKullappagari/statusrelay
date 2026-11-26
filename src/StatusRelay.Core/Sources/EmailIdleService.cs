using MailKit;
using MailKit.Net.Imap;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Polling;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Picks up vendor email within seconds: holds an IMAP IDLE connection for each email source and asks for
/// a check as soon as new mail arrives. Reading still happens in the normal poll, which also carries on as
/// the fallback if a server doesn't offer IDLE or the connection drops. Set "idle" to "false" to turn it off.
/// </summary>
public sealed class EmailIdleService(
    ImapMailboxReader reader,
    PollingService poller,
    IOptionsMonitor<StatusRelayOptions> options,
    ILogger<EmailIdleService> logger) : BackgroundService
{
    private static readonly TimeSpan ReviewEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackOff = TimeSpan.FromMinutes(5);

    // Servers may drop an idle connection after 30 minutes, so it is renewed well before that.
    private static readonly TimeSpan RenewIdleEvery = TimeSpan.FromMinutes(9);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var watching = new Dictionary<string, CancellationTokenSource>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var wanted = poller.EnabledSources(options.CurrentValue)
                    .Where(s => string.Equals(s.Type, SourceTypes.Email, StringComparison.OrdinalIgnoreCase) && !string.Equals(s.Setting("idle"), "false", StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(s => $"{s.EffectiveId}|{s.Connection}", StringComparer.OrdinalIgnoreCase);

                foreach (var gone in watching.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
                {
                    watching[gone].Cancel();
                    watching[gone].Dispose();
                    watching.Remove(gone);
                }
                foreach (var (key, source) in wanted)
                {
                    if (watching.ContainsKey(key)) continue;
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    watching[key] = stop;
                    _ = WatchAsync(source, stop.Token);
                }

                await Task.Delay(ReviewEvery, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            foreach (var stop in watching.Values) stop.Cancel();
        }
    }

    private async Task WatchAsync(SourceDefinition source, CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(30);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = await reader.ConnectAsync(source, ct);
                if (!client.Capabilities.HasFlag(ImapCapabilities.Idle))
                {
                    logger.LogInformation("The mail server for {Source} doesn't offer IDLE, so it is checked on its normal schedule.", source.Name);
                    return;
                }

                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
                wait = TimeSpan.FromSeconds(30);

                while (!ct.IsCancellationRequested)
                {
                    using var done = new CancellationTokenSource(RenewIdleEvery);
                    var changed = false;
                    void OnChange(object? sender, EventArgs e)
                    {
                        changed = true;
                        done.Cancel();
                    }

                    inbox.CountChanged += OnChange;
                    try
                    {
                        await client.IdleAsync(done.Token, ct);
                    }
                    finally
                    {
                        inbox.CountChanged -= OnChange;
                    }

                    // Any change, not only a rise: a poll moving mail out while new mail arrives can leave the count
                    // where it was. When the change was only that move, the extra check finds nothing and stops there.
                    if (changed) poller.RequestRefresh(source.EffectiveId);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug("Waiting for mail for {Source} stopped, trying again in {Wait}: {Message}", source.Name, wait, ex.Message);
            }

            try
            {
                await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            wait = wait * 2 < MaxBackOff ? wait * 2 : MaxBackOff;
        }
    }
}
