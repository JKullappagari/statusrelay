using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Storage;

namespace StatusRelay.Core.Advisories;

/// <summary>A result of saving an advisory: whether it is news.</summary>
public sealed record AdvisoryChange(SecurityAdvisory Advisory, bool IsNew, bool BecameExploited);

public interface IAdvisoryStore
{
    /// <summary>Adds advisories, merging into any already known. A CVE seen on two feeds becomes one entry.</summary>
    Task<IReadOnlyList<AdvisoryChange>> SaveAdvisoriesAsync(IReadOnlyList<SecurityAdvisory> advisories, CancellationToken ct);

    /// <summary>Newest first. Highlighted ones come first when pinned.</summary>
    IReadOnlyList<SecurityAdvisory> GetAdvisories(int limit, string? severity = null, string? keyword = null, DateTimeOffset? from = null, DateTimeOffset? to = null, bool exploitedOnly = false);

    /// <summary>Advisories waiting for the daily digest.</summary>
    IReadOnlyList<SecurityAdvisory> GetUndigested();

    Task MarkDigestedAsync(IReadOnlyList<string> cveIds, CancellationToken ct);

    Task PruneAdvisoriesAsync(DateTimeOffset before, CancellationToken ct);

    string? GetSetting(string key);

    Task SetSettingAsync(string key, string value, CancellationToken ct);
}

/// <summary>
/// Polls the security feeds, saves what's new and raises events. Events go through the same routing and
/// delivery log as status changes, so channels opt in by listing AdvisoryAlert or AdvisoryDigest.
/// </summary>
public sealed class AdvisoryService(
    AdvisoryFeeds feeds,
    IAdvisoryStore store,
    PollingService poller,
    IOptionsMonitor<StatusRelayOptions> options,
    TimeProvider clock,
    ILogger<AdvisoryService> logger,
    InstanceLease? lease = null) : BackgroundService
{
    public const string SourceId = "security-advisories";
    public const string SourceName = "Security advisories";
    private const int MaxDigestLines = 30;
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, DateTimeOffset> _nextDue = [];

    /// <summary>What the last NVD read covered, so a settings change that widens or narrows it reads again at once.</summary>
    private string? _nvdCoverage;

    /// <summary>The last problem per feed, for the dashboard. A feed that works again clears its own.</summary>
    public IReadOnlyDictionary<string, string> Problems => _problems;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _problems = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (options.CurrentValue.Advisories is { Enabled: true } settings && (lease is null || await lease.HoldAsync(stoppingToken)))
                    await RunOnceAsync(settings, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Checking security advisories failed.");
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
    }

    internal async Task RunOnceAsync(AdvisoryOptions settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow();

        // Turning on High or vendor scores, or keeping more days, shouldn't wait up to NvdInterval to show.
        var coverage = $"{AdvisoryRules.NvdScope(settings)}.days-{settings.MaxAgeDays}";
        if (_nvdCoverage is not null && _nvdCoverage != coverage) _nextDue.Remove("NVD");
        _nvdCoverage = coverage;

        await PollFeedAsync("NVD", settings.NvdInterval, () => feeds.ReadNvdAsync(settings, now, ct), settings, ct);
        await PollFeedAsync("KEV", settings.KevInterval, () => feeds.ReadKevAsync(settings, now, ct), settings, ct);
        if (settings.IncludeMicrosoft)
            await PollFeedAsync("MSRC", settings.KevInterval, () => feeds.ReadMicrosoftAsync(settings, now, ct), settings, ct);

        await SendDigestIfDueAsync(settings, ct);
        await store.PruneAdvisoriesAsync(now.AddDays(-Math.Max(settings.MaxAgeDays, 1)), ct);
    }

    private async Task PollFeedAsync(string feed, TimeSpan interval, Func<Task<IReadOnlyList<SecurityAdvisory>>> read, AdvisoryOptions settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_nextDue.TryGetValue(feed, out var next) && next > now) return;
        _nextDue[feed] = now + interval;

        IReadOnlyList<SecurityAdvisory> found;
        try
        {
            found = await read();
            _problems.TryRemove(feed, out _);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Reading the {Feed} feed failed: {Message}", feed, ex.Message);
            _problems[feed] = ex.Message;
            return;
        }

        await ApplyAsync(feed, found, settings, ct);
    }

    /// <summary>
    /// The first read of a feed records what's there and alerts on nothing, as with a new status source,
    /// so turning this on doesn't send a week of CVEs at once. For NVD the same happens whenever what it
    /// covers changes (<see cref="AdvisoryRules.NvdScope"/>), such as turning on High or vendor scores.
    /// </summary>
    internal async Task ApplyAsync(string feed, IReadOnlyList<SecurityAdvisory> found, AdvisoryOptions settings, CancellationToken ct)
    {
        var baselineKey = feed == "NVD" ? $"advisories.baseline.NVD.{AdvisoryRules.NvdScope(settings)}" : $"advisories.baseline.{feed}";
        var isBaseline = store.GetSetting(baselineKey) is null;

        var withKeywords = found.Select(a => a with { Keyword = AdvisoryRules.MatchKeyword(a.Description, settings.Keywords) }).ToList();
        var changes = await store.SaveAdvisoriesAsync(withKeywords, ct);
        var now = clock.GetUtcNow();

        if (isBaseline)
        {
            await store.MarkDigestedAsync(changes.Select(c => c.Advisory.CveId).ToList(), ct);
            await store.SetSettingAsync(baselineKey, now.ToString("O", CultureInfo.InvariantCulture), ct);
            return;
        }

        var alerts = changes
            .Where(c => (c.IsNew && AdvisoryRules.IsInstant(c.Advisory)) || c.BecameExploited)
            .Select(c => ToEvent(c.Advisory, now))
            .ToList();
        await poller.PublishEventsAsync(alerts, ct);

        // Told about already: no need to repeat it in the digest.
        await store.MarkDigestedAsync(alerts.Select(a => a.IncidentId!).ToList(), ct);
    }

    internal async Task SendDigestIfDueAsync(AdvisoryOptions settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (now.Hour < settings.DigestHourUtc || store.GetSetting("advisories.digest.date") == today) return;

        var waiting = store.GetUndigested();
        await store.SetSettingAsync("advisories.digest.date", today, ct);
        if (waiting.Count == 0) return;

        var lines = waiting.Take(MaxDigestLines).Select(a => $"{a.CveId}{(a.Score is { } s ? $" ({s.ToString("0.0", CultureInfo.InvariantCulture)})" : "")}: {Shorten(a.Description)}").ToList();
        if (waiting.Count > MaxDigestLines) lines.Add($"And {waiting.Count - MaxDigestLines} more.");

        await poller.PublishEventsAsync(
        [
            new StatusEvent
            {
                At = now,
                SourceId = SourceId,
                SourceName = SourceName,
                Kind = StatusEventKind.AdvisoryDigest,
                Title = waiting.Count == 1 ? "1 new security advisory" : $"{waiting.Count} new security advisories",
                Message = string.Join("\n", lines),
            },
        ], ct);
        await store.MarkDigestedAsync(waiting.Select(a => a.CveId).ToList(), ct);
    }

    private static StatusEvent ToEvent(SecurityAdvisory a, DateTimeOffset now) => new()
    {
        At = now,
        SourceId = SourceId,
        SourceName = SourceName,
        Kind = StatusEventKind.AdvisoryAlert,
        IncidentId = a.CveId,
        Title = $"{a.CveId}{(a.IsExploited ? " is being actively exploited" : "")}",
        Message = a.Description,
        Url = a.Link,
    };

    private static string Shorten(string? text) =>
        text is null ? "" : text.Length <= 140 ? text : text[..139] + "…";
}
