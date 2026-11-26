using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Advisories;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

public class AdvisoryFeedTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    // Field names and shape as returned by the live API on 4 Nov 2026.
    [Fact]
    public void Nvd_entries_are_read()
    {
        var found = AdvisoryFeeds.ParseNvd(Json("""
            { "totalResults": 1, "vulnerabilities": [ { "cve": {
                "id": "CVE-2026-1", "published": "2026-10-28T17:17:25.830", "lastModified": "2026-10-28T17:17:26.133",
                "descriptions": [ { "lang": "es", "value": "Hola" }, { "lang": "en", "value": "Remote code execution" } ],
                "metrics": { "cvssMetricV31": [ { "cvssData": { "version": "3.1", "vectorString": "CVSS:3.1/AV:N", "baseScore": 9.8, "baseSeverity": "CRITICAL" } } ] },
                "references": [ { "url": "https://vendor.example/1" } ] } } ] }
            """));

        var a = Assert.Single(found);
        Assert.Equal("CVE-2026-1", a.CveId);
        Assert.Equal("Remote code execution", a.Description);
        Assert.Equal(9.8, a.Score);
        Assert.Equal("Critical", a.Severity);
        Assert.Equal("CVSS:3.1/AV:N", a.Vector);
        Assert.Equal(DateTimeOffset.Parse("2026-10-28T17:17:25.830Z"), a.PublishedAt);
        Assert.Equal("https://nvd.nist.gov/vuln/detail/CVE-2026-1", a.Link);
    }

    [Fact]
    public void Kev_entries_are_exploited_and_old_ones_are_left_out()
    {
        var found = AdvisoryFeeds.ParseKev(Json("""
            { "count": 2, "vulnerabilities": [
                { "cveID": "CVE-2026-2", "vulnerabilityName": "Name", "dateAdded": "2026-11-03", "shortDescription": "Short" },
                { "cveID": "CVE-2021-1", "dateAdded": "2021-11-03", "shortDescription": "Ancient" } ] }
            """), DateTimeOffset.Parse("2026-10-20T00:00:00Z"));

        var a = Assert.Single(found);
        Assert.True(a.IsExploited);
        Assert.Equal("Short", a.Description);
        Assert.Equal(DateTimeOffset.Parse("2026-11-03T00:00:00Z"), a.ExploitedAddedAt);
    }

    [Fact]
    public void Microsoft_entries_keep_only_serious_recent_ones()
    {
        var found = AdvisoryFeeds.ParseMicrosoft(Json("""
            { "DocumentTracking": { "InitialReleaseDate": "2026-10-14T07:00:00Z" }, "Vulnerability": [
                { "CVE": "CVE-2026-3", "Title": { "Value": "Windows RCE" }, "CVSSScoreSets": [ { "BaseScore": 9.1, "Vector": "V" } ] },
                { "CVE": "CVE-2026-4", "Title": { "Value": "Medium thing" }, "CVSSScoreSets": [ { "BaseScore": 5.5 } ] },
                { "CVE": "CVE-2026-5", "Title": { "Value": "Exploited medium" }, "CVSSScoreSets": [ { "BaseScore": 5.5 } ], "Threats": [ { "Type": 1, "Description": { "Value": "Publicly Disclosed:No;Exploited:Yes;Latest Software Release:Exploitation Detected" } } ] } ] }
            """), DateTimeOffset.Parse("2026-10-01T00:00:00Z"), includeHigh: false);

        Assert.Equal(new[] { "CVE-2026-3", "CVE-2026-5" }, found.Select(a => a.CveId));
        Assert.Equal("Critical", found[0].Severity);
        Assert.True(found[1].IsExploited);
    }

    [Theory]
    [InlineData("Critical", false, false, true)]
    [InlineData("High", false, false, false)]
    [InlineData("High", false, true, true)]
    [InlineData("Medium", true, false, true)]
    [InlineData(null, true, false, true)]
    public void Critical_and_exploited_always_show_and_high_is_optional(string? severity, bool exploited, bool includeHigh, bool shown) =>
        Assert.Equal(shown, AdvisoryRules.IsShown(new SecurityAdvisory { CveId = "C", Source = "NVD", Severity = severity, IsExploited = exploited }, includeHigh));

    [Theory]
    [InlineData("Critical", "PHP", false, true)]
    [InlineData("Critical", null, false, false)]
    [InlineData("High", "PHP", false, false)]
    [InlineData(null, null, true, true)]
    public void Only_exploited_and_matching_critical_interrupt_anyone(string? severity, string? keyword, bool exploited, bool instant) =>
        Assert.Equal(instant, AdvisoryRules.IsInstant(new SecurityAdvisory { CveId = "C", Source = "NVD", Severity = severity, Keyword = keyword, IsExploited = exploited }));

    [Fact]
    public void Keywords_are_plain_case_insensitive_text()
    {
        Assert.Equal("php", AdvisoryRules.MatchKeyword("A flaw in PHP 8", ["openssl", "php"]));
        Assert.Null(AdvisoryRules.MatchKeyword("A flaw in Ruby", ["php", " "]));
        Assert.Null(AdvisoryRules.MatchKeyword(null, ["php"]));
    }

    // Saved from NVD on 19 Nov 2026: still "Undergoing Analysis", so the only score is Oracle's (Secondary).
    [Fact]
    public void A_cve_scored_only_by_its_vendor_takes_the_vendor_score()
    {
        var a = Assert.Single(AdvisoryFeeds.ParseNvd(Json(File.ReadAllText(Path.Combine("Fixtures", "nvd-oracle-java-secondary-only.json")))));

        Assert.Equal("CVE-2026-114938", a.CveId);
        Assert.Equal("High", a.Severity);
        Assert.Equal(8.1, a.Score);
        Assert.Contains("Oracle Java SE", a.Description);
    }

    [Fact]
    public void Nvds_own_score_wins_over_the_vendors()
    {
        var a = Assert.Single(AdvisoryFeeds.ParseNvd(Json(Nvd(1, """
            { "cve": { "id": "CVE-2026-5", "published": "2026-11-18T10:00:00.000", "metrics": { "cvssMetricV31": [
                { "type": "Secondary", "cvssData": { "baseScore": 9.8, "baseSeverity": "CRITICAL" } },
                { "type": "Primary", "cvssData": { "baseScore": 7.5, "baseSeverity": "HIGH" } } ] } } }
            """))));

        Assert.Equal("High", a.Severity);
        Assert.Equal(7.5, a.Score);
    }

    [Theory]
    [InlineData(false, new[] { "CVE-CRIT-VENDOR", "CVE-CRIT-V4" })]
    [InlineData(true, new[] { "CVE-CRIT-VENDOR", "CVE-HIGH-VENDOR", "CVE-CRIT-V4" })]
    public async Task Nvd_is_asked_for_everything_and_severity_is_judged_here(bool includeHigh, string[] expected)
    {
        var web = new NvdServer(Nvd(4,
            Cve("CVE-CRIT-VENDOR", "cvssMetricV31", "Secondary", "CRITICAL"),
            Cve("CVE-HIGH-VENDOR", "cvssMetricV31", "Secondary", "HIGH"),
            Cve("CVE-MEDIUM", "cvssMetricV31", "Primary", "MEDIUM"),
            Cve("CVE-CRIT-V4", "cvssMetricV40", "Secondary", "CRITICAL")));

        var found = await new AdvisoryFeeds(new HandlerFactory(web))
            .ReadNvdAsync(new AdvisoryOptions { IncludeHigh = includeHigh }, DateTimeOffset.Parse("2026-11-19T00:00:00Z"), CancellationToken.None);

        Assert.Equal(expected, found.Select(a => a.CveId));
        var asked = Assert.Single(web.Asked);
        Assert.DoesNotContain("cvssV3Severity", asked);
        Assert.Contains("resultsPerPage=2000", asked);
        Assert.Contains("pubStartDate=2026-11-12", asked);
    }

    [Theory]
    [InlineData("All", new[] { "CVE-JAVA-VENDOR", "CVE-RUBY-VENDOR", "CVE-RUBY-NVD" })]
    [InlineData("keywords", new[] { "CVE-JAVA-VENDOR", "CVE-RUBY-NVD" })]
    [InlineData("Off", new[] { "CVE-RUBY-NVD" })]
    public async Task Vendor_scores_can_count_always_only_for_keywords_or_never(string mode, string[] expected)
    {
        static string Described(string id, string type, string text) =>
            Cve(id, "cvssMetricV31", type, "CRITICAL").Replace("\"published\"", $$"""
                "descriptions": [ { "lang": "en", "value": "{{text}}" } ], "published"
                """);
        var web = new NvdServer(Nvd(3,
            Described("CVE-JAVA-VENDOR", "Secondary", "A flaw in Oracle Java SE"),
            Described("CVE-RUBY-VENDOR", "Secondary", "A flaw in Ruby"),
            Described("CVE-RUBY-NVD", "Primary", "Another flaw in Ruby")));

        var found = await new AdvisoryFeeds(new HandlerFactory(web)).ReadNvdAsync(
            new AdvisoryOptions { VendorScores = mode, Keywords = ["java"] }, DateTimeOffset.Parse("2026-11-19T00:00:00Z"), CancellationToken.None);

        Assert.Equal(expected, found.Select(a => a.CveId));
    }

    [Fact]
    public async Task Nvd_is_never_asked_for_more_than_120_days()
    {
        var web = new NvdServer(Nvd(0));

        await new AdvisoryFeeds(new HandlerFactory(web))
            .ReadNvdAsync(new AdvisoryOptions { MaxAgeDays = 365 }, DateTimeOffset.Parse("2026-11-19T00:00:00Z"), CancellationToken.None);

        Assert.Contains("pubStartDate=2026-07-22", Assert.Single(web.Asked));
    }

    [Theory]
    [InlineData("Oracle Corporation", "Oracle Java SE", "Oracle Java SE")]
    [InlineData("Microsoft", "Windows", "Microsoft Windows")]
    [InlineData("n/a", "OpenSSL", "OpenSSL")]
    [InlineData(null, "PHP", "PHP")]
    [InlineData("The PHP Group", "PHP", "PHP")]
    [InlineData("The Apache Software Foundation", "Tomcat", "Apache Tomcat")]
    [InlineData("Cisco Systems, Inc.", "IOS XE", "Cisco IOS XE")]
    public void Product_names_add_the_vendor_only_when_needed(string? vendor, string product, string expected) =>
        Assert.Equal(expected, AdvisoryFeeds.ProductName(vendor, product));

    [Fact]
    public void Products_come_from_the_vendors_list_or_else_nvds_cpe_names_and_from_cisa()
    {
        var fromVendor = Assert.Single(AdvisoryFeeds.ParseNvd(Json(File.ReadAllText(Path.Combine("Fixtures", "nvd-oracle-java-secondary-only.json")))));
        Assert.Equal("Oracle Java SE", fromVendor.Product);

        var fromCpe = Assert.Single(AdvisoryFeeds.ParseNvd(Json(Nvd(1, """
            { "cve": { "id": "CVE-2026-6", "configurations": [ { "nodes": [ { "cpeMatch": [
                { "criteria": "cpe:2.3:a:apache:http_server:*:*:*:*:*:*:*:*" } ] } ] } ] } }
            """))));
        Assert.Equal("Apache Http Server", fromCpe.Product);

        var unknown = Assert.Single(AdvisoryFeeds.ParseNvd(Json(Nvd(1, """{ "cve": { "id": "CVE-2026-7", "affected": [ { "affectedData": [ { "vendor": "n/a", "product": "n/a" } ] } ] } }"""))));
        Assert.Null(unknown.Product);

        var kev = Assert.Single(AdvisoryFeeds.ParseKev(Json("""
            { "vulnerabilities": [ { "cveID": "CVE-2026-8", "vendorProject": "Microsoft", "product": "Windows", "dateAdded": "2026-11-18" } ] }
            """), DateTimeOffset.Parse("2026-11-10T00:00:00Z")));
        Assert.Equal("Microsoft Windows", kev.Product);
    }

    [Fact]
    public void The_top_three_put_new_cisa_additions_first_then_critical_keyword_matches_then_score()
    {
        var now = DateTimeOffset.Parse("2026-11-19T12:00:00Z");
        var since = now - AdvisoryRules.TopWindow;
        SecurityAdvisory A(string id, string severity, double score, int hoursAgo, bool exploited = false, int? exploitedHoursAgo = null, string? keyword = null) => new()
        {
            CveId = id, Source = "NVD", Severity = severity, Score = score, Keyword = keyword, PublishedAt = now.AddHours(-hoursAgo),
            IsExploited = exploited, ExploitedAddedAt = exploitedHoursAgo is { } h ? now.AddHours(-h) : null,
        };

        var top = AdvisoryRules.Top(
        [
            A("HIGHEST-SCORE", "Critical", 10.0, 5),
            A("KEYWORD", "Critical", 9.0, 5, keyword: "php"),
            A("OLD-CVE-NEWLY-EXPLOITED", "High", 7.0, 24 * 400, exploited: true, exploitedHoursAgo: 3),
            A("TOO-OLD", "Critical", 10.0, 49),
            A("EXPLOITED-LONG-AGO", "Critical", 10.0, 24 * 30, exploited: true, exploitedHoursAgo: 24 * 10),
            A("HIGH-WHILE-HIGH-IS-OFF", "High", 8.9, 1),
            A("SAME-SCORE-OLDER", "Critical", 10.0, 20),
        ], since, includeHigh: false);

        Assert.Equal(["OLD-CVE-NEWLY-EXPLOITED", "KEYWORD", "HIGHEST-SCORE"], top.Select(a => a.CveId));
    }

    [Fact]
    public void Advisories_are_kept_for_7_days_and_use_vendor_scores_unless_set_otherwise()
    {
        var defaults = new AdvisoryOptions();
        Assert.Equal(7, defaults.MaxAgeDays);
        Assert.Equal(VendorScoreModes.All, defaults.VendorScores);
    }

    [Fact]
    public async Task Nvd_pages_are_read_until_the_total_is_reached()
    {
        var web = new NvdServer(Nvd(4500), Nvd(4500), Nvd(4500), Nvd(4500));

        await new AdvisoryFeeds(new HandlerFactory(web))
            .ReadNvdAsync(new AdvisoryOptions(), DateTimeOffset.Parse("2026-11-19T00:00:00Z"), CancellationToken.None, pauseOverride: TimeSpan.Zero);

        Assert.Equal(["startIndex=0", "startIndex=2000", "startIndex=4000"], web.Asked.Select(a => a[a.IndexOf("startIndex", StringComparison.Ordinal)..]));
    }

    private static string Nvd(int total, params string[] cves) =>
        $$"""{ "totalResults": {{total}}, "vulnerabilities": [ {{string.Join(",", cves)}} ] }""";

    private static string Cve(string id, string metric, string type, string severity) =>
        $$"""{ "cve": { "id": "{{id}}", "published": "2026-11-18T10:00:00.000", "metrics": { "{{metric}}": [ { "type": "{{type}}", "cvssData": { "baseScore": 9, "baseSeverity": "{{severity}}" } } ] } } }""";

    /// <summary>Answers each NVD request with the next page and records what was asked.</summary>
    private sealed class NvdServer(params string[] pages) : HttpMessageHandler
    {
        private readonly Queue<string> _pages = new(pages);
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(_pages.Dequeue()) });
        }
    }
}

public sealed class AdvisoryServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteStatusStore _store;
    private readonly AdvisoryService _service;
    private readonly TestClock _clock = new() { Now = DateTimeOffset.Parse("2026-11-04T07:00:00Z") };
    private readonly AdvisoryOptions _settings = new() { Keywords = ["php"], DigestHourUtc = 8 };

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly FeedServer _feeds = new();

    public AdvisoryServiceTests()
    {
        var options = new StatusRelayOptions();
        var monitor = new StaticOptions(options);
        _store = new SqliteStatusStore(Options.Create(options), new DataFolder(_folder), NullLogger<SqliteStatusStore>.Instance);
        var poller = new PollingService(monitor, _store, [], new SourceTypeDetector(new HandlerFactory(new RecordingHandler())), [], _clock, NullLogger<PollingService>.Instance);
        _service = new AdvisoryService(new AdvisoryFeeds(new HandlerFactory(_feeds)), _store, poller, monitor, _clock, NullLogger<AdvisoryService>.Instance);
    }

    /// <summary>Empty NVD and KEV answers, counting how often NVD is asked.</summary>
    private sealed class FeedServer : HttpMessageHandler
    {
        public int NvdReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var nvd = request.RequestUri!.Host.Contains("nvd", StringComparison.Ordinal);
            if (nvd) NvdReads++;
            var body = nvd ? """{ "totalResults": 0, "vulnerabilities": [] }""" : """{ "vulnerabilities": [] }""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Nvd_is_read_again_at_once_when_what_it_covers_changes()
    {
        await _service.RunOnceAsync(_settings, CancellationToken.None);
        _clock.Now = _clock.Now.AddMinutes(1);
        await _service.RunOnceAsync(_settings, CancellationToken.None);
        Assert.Equal(1, _feeds.NvdReads); // not due for another two hours

        _settings.IncludeHigh = true;
        _clock.Now = _clock.Now.AddMinutes(1);
        await _service.RunOnceAsync(_settings, CancellationToken.None);
        Assert.Equal(2, _feeds.NvdReads);

        _settings.MaxAgeDays = 30;
        _clock.Now = _clock.Now.AddMinutes(1);
        await _service.RunOnceAsync(_settings, CancellationToken.None);
        Assert.Equal(3, _feeds.NvdReads);

        // Something that doesn't change what NVD covers waits as usual.
        _settings.DigestHourUtc = 9;
        _clock.Now = _clock.Now.AddMinutes(1);
        await _service.RunOnceAsync(_settings, CancellationToken.None);
        Assert.Equal(3, _feeds.NvdReads);
    }

    private static SecurityAdvisory Cve(string id, string severity = "Critical", string description = "Some flaw", bool exploited = false, string source = "NVD", double? score = 9.8) => new()
    {
        CveId = id,
        Source = source,
        Severity = severity,
        Description = description,
        Score = score,
        IsExploited = exploited,
        PublishedAt = DateTimeOffset.Parse("2026-11-03T00:00:00Z"),
    };

    private Task Apply(string feed, params SecurityAdvisory[] found) => _service.ApplyAsync(feed, found, _settings, CancellationToken.None);

    private IReadOnlyList<StatusEvent> Events => _store.GetEvents(100);

    [Fact]
    public async Task The_first_read_records_a_baseline_and_alerts_on_nothing()
    {
        await Apply("KEV", Cve("CVE-1", exploited: true));

        Assert.Empty(Events);
        Assert.Single(_store.GetAdvisories(10));
        Assert.Empty(_store.GetUndigested());
    }

    [Fact]
    public async Task New_exploited_and_matching_critical_alert_at_once_and_the_rest_wait_for_the_digest()
    {
        await Apply("NVD");
        await Apply("NVD",
            Cve("CVE-A", exploited: true),
            Cve("CVE-B", description: "A flaw in PHP"),
            Cve("CVE-C", description: "A flaw in Ruby"));

        var alerts = Events.Where(e => e.Kind == StatusEventKind.AdvisoryAlert).Select(e => e.IncidentId).OrderBy(i => i);
        Assert.Equal(new[] { "CVE-A", "CVE-B" }, alerts);
        Assert.Equal("CVE-C", Assert.Single(_store.GetUndigested()).CveId);
    }

    [Theory]
    [InlineData("vendorScores")]
    [InlineData("includeHigh")]
    [InlineData("keywords")]
    public async Task Changing_what_nvd_covers_records_the_backlog_quietly(string change)
    {
        if (change == "keywords") _settings.VendorScores = VendorScoreModes.Keywords;
        await Apply("NVD");

        switch (change)
        {
            case "vendorScores": _settings.VendorScores = VendorScoreModes.Off; break;
            case "includeHigh": _settings.IncludeHigh = true; break;
            default: _settings.Keywords = ["php", "java"]; break;
        }

        // The CVEs the new setting lets in are a backlog: recorded, but no alert and no digest.
        await Apply("NVD", Cve("CVE-BACKLOG", description: "A flaw in PHP"));
        Assert.Empty(Events);
        Assert.Empty(_store.GetUndigested());

        // From then on, new ones alert as usual.
        await Apply("NVD", Cve("CVE-NEW", description: "A flaw in PHP"));
        Assert.Equal("CVE-NEW", Assert.Single(Events).IncidentId);
    }

    [Fact]
    public async Task Other_settings_and_other_feeds_keep_their_baseline()
    {
        await Apply("NVD");
        await Apply("KEV");
        _settings.MaxAgeDays = 30;
        _settings.Keywords = ["php", "java"]; // only part of the scope in Keywords mode

        await Apply("NVD", Cve("CVE-A", description: "A flaw in PHP"));
        await Apply("KEV", Cve("CVE-B", exploited: true));

        Assert.Equal(["CVE-A", "CVE-B"], Events.Select(e => e.IncidentId).Order());
    }

    [Fact]
    public async Task Seeing_a_known_cve_again_does_not_alert_again()
    {
        await Apply("NVD");
        await Apply("NVD", Cve("CVE-A", exploited: true));
        await Apply("NVD", Cve("CVE-A", exploited: true));
        Assert.Single(Events);
    }

    [Fact]
    public async Task A_known_cve_appearing_on_the_exploited_list_alerts_and_keeps_its_score()
    {
        await Apply("NVD");
        await Apply("KEV");
        await Apply("NVD", Cve("CVE-A", description: "From NVD"));
        Assert.Empty(Events);

        await Apply("KEV", new SecurityAdvisory { CveId = "CVE-A", Source = "KEV", Description = "From KEV", IsExploited = true });

        var alert = Assert.Single(Events);
        Assert.Contains("actively exploited", alert.Title);
        Assert.Equal("https://nvd.nist.gov/vuln/detail/CVE-A", alert.Url);
        var merged = Assert.Single(_store.GetAdvisories(10));
        Assert.True(merged.IsExploited);
        Assert.Equal(9.8, merged.Score);
        Assert.Equal("From NVD", merged.Description);
        Assert.Empty(_store.GetUndigested());
    }

    [Fact]
    public async Task The_digest_goes_out_once_a_day_after_its_hour_and_only_with_news()
    {
        await Apply("NVD");
        await Apply("NVD", Cve("CVE-C", description: "A flaw in Ruby"), Cve("CVE-D", description: "Another", score: null));

        await _service.SendDigestIfDueAsync(_settings, CancellationToken.None);
        Assert.Empty(Events); // before 08:00

        _clock.Now = DateTimeOffset.Parse("2026-11-04T08:05:00Z");
        await _service.SendDigestIfDueAsync(_settings, CancellationToken.None);
        var digest = Assert.Single(Events);
        Assert.Equal(StatusEventKind.AdvisoryDigest, digest.Kind);
        Assert.Equal("2 new security advisories", digest.Title);
        Assert.Contains("CVE-C (9.8): A flaw in Ruby", digest.Message);
        Assert.Empty(_store.GetUndigested());

        await Apply("NVD", Cve("CVE-E", description: "Later today"));
        await _service.SendDigestIfDueAsync(_settings, CancellationToken.None);
        Assert.Single(Events); // not twice in one day

        _clock.Now = DateTimeOffset.Parse("2026-11-05T09:00:00Z");
        await _service.SendDigestIfDueAsync(_settings, CancellationToken.None);
        Assert.Equal(2, Events.Count);

        _clock.Now = DateTimeOffset.Parse("2026-11-06T09:00:00Z");
        await _service.SendDigestIfDueAsync(_settings, CancellationToken.None);
        Assert.Equal(2, Events.Count); // nothing new, nothing sent
    }

    [Fact]
    public async Task The_list_can_be_filtered_and_pins_keyword_matches()
    {
        await Apply("NVD", Cve("CVE-1", description: "Ruby thing"), Cve("CVE-2", severity: "High", description: "PHP 100% thing"), Cve("CVE-3", description: "Other", exploited: true));

        Assert.Equal("CVE-2", _store.GetAdvisories(10)[0].CveId);
        Assert.Equal(new[] { "CVE-2" }, _store.GetAdvisories(10, severity: "high").Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-1" }, _store.GetAdvisories(10, keyword: "ruby").Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-3" }, _store.GetAdvisories(10, exploitedOnly: true).Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-2" }, _store.GetAdvisories(10, keyword: "100%").Select(a => a.CveId));
        Assert.Empty(_store.GetAdvisories(10, keyword: "1%0"));
        Assert.Empty(_store.GetAdvisories(10, from: DateTimeOffset.Parse("2026-11-04T00:00:00Z")));
        Assert.Equal(3, _store.GetAdvisories(10, to: DateTimeOffset.Parse("2026-11-04T00:00:00Z")).Count);
    }

    [Fact]
    public async Task Old_advisories_are_removed()
    {
        await Apply("NVD", Cve("CVE-1"));
        await _store.PruneAdvisoriesAsync(DateTimeOffset.Parse("2026-11-04T00:00:00Z"), CancellationToken.None);
        Assert.Empty(_store.GetAdvisories(10));
    }

    [Fact]
    public void Channels_only_get_advisories_when_they_ask()
    {
        var alert = new StatusEvent { SourceId = AdvisoryService.SourceId, SourceName = "S", Title = "T", Kind = StatusEventKind.AdvisoryAlert };
        var plain = new ChannelDefinition { Name = "C", Type = "slack" };
        Assert.False(NotificationRules.Matches(plain, alert));

        var asks = new ChannelDefinition { Name = "C", Type = "slack", Events = ["AdvisoryAlert"], MinimumImpact = "MajorOutage", Components = ["API"] };
        Assert.True(NotificationRules.Matches(asks, alert));

        // A provider list is about status pages, so ticking "Security alerts" is enough on its own.
        var someProviders = new ChannelDefinition { Name = "C", Type = "slack", Events = ["IncidentOpened", "AdvisoryAlert"], Sources = ["GitHub"] };
        Assert.True(NotificationRules.Matches(someProviders, alert));
        Assert.False(NotificationRules.Matches(someProviders, alert with { Kind = StatusEventKind.AdvisoryDigest }));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
