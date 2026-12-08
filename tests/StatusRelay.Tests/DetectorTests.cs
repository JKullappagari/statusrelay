using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>The "Add a provider" helper: addresses typed without https://, and pages whose feed must be known in advance.</summary>
public sealed class DetectorTests : IDisposable
{
    private const string Feed = """<?xml version="1.0"?><rss version="2.0"><channel><title>Status</title></channel></rss>""";
    private const string AppShell = "<!doctype html><html><head><title>Microsoft service health status</title></head><body><div id=root></div></body></html>";
    private const string M365Feed = "https://status.cloud.microsoft/api/feed/mac";
    private const string ConsumerFeed = "https://status.cloud.microsoft/api/posts/m365Consumer";
    private const string PowerPlatformFeed = "https://status.cloud.microsoft/api/feed/ppac";
    private const string AzureFeed = "https://rssfeed.azure.status.microsoft/en-us/status/feed/";

    private static FakeWeb MicrosoftFeeds() => new()
    {
        [M365Feed] = Feed,
        [ConsumerFeed] = """[{"ServiceDisplayName":"Microsoft Copilot","Status":"Operational"}]""",
        [PowerPlatformFeed] = Feed,
        [AzureFeed] = Feed,
    };

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("status.cloud.microsoft", "https://status.cloud.microsoft")]
    [InlineData("  www.githubstatus.com/  ", "https://www.githubstatus.com/")]
    [InlineData("http://status.example.com", "http://status.example.com")]
    [InlineData("https://status.example.com/page", "https://status.example.com/page")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void An_address_without_a_scheme_gets_https(string? typed, string expected) =>
        Assert.Equal(expected, SourceTypeDetector.NormaliseUrl(typed));

    [Theory]
    [InlineData("https://status.cloud.microsoft")]
    [InlineData("https://status.cloud.microsoft/m365/referrer=serviceStatusRedirect")]
    [InlineData("https://STATUS.cloud.microsoft/")]
    public async Task The_Microsoft_page_offers_each_of_its_feeds(string url)
    {
        var web = MicrosoftFeeds();

        var result = await new SourceTypeDetector(web).DetectAsync(url, CancellationToken.None);

        // Microsoft 365 comes first and is what the result itself describes.
        Assert.Equal(SourceTypes.Rss, result.Type);
        Assert.Equal(M365Feed, result.Url);
        Assert.Equal("Microsoft 365", result.Name);
        Assert.Contains("choose which to add", result.Explanation);
        Assert.Equal(["Microsoft 365", "Microsoft 365 consumer apps", "Power Platform", "Azure"], result.Choices.Select(c => c.Name));

        var consumer = result.Choices[1];
        Assert.Equal(SourceTypes.Json, consumer.Type);
        Assert.Equal(ConsumerFeed, consumer.Url);
        Assert.Equal("$", consumer.Settings["itemsPath"]);
        Assert.Contains("Operational", consumer.Settings["closedStatuses"]);
        Assert.Contains("Microsoft 365 type with a connection", result.Choices[0].Explanation);

        // The feeds are enough: the page itself, and the Statuspage check, are never fetched.
        Assert.DoesNotContain(web.Requested, r => r.Contains("summary.json") || r.Contains("referrer"));
    }

    [Fact]
    public async Task A_feed_that_has_moved_is_left_out_of_the_choices()
    {
        var web = MicrosoftFeeds();
        web.Remove(PowerPlatformFeed);

        var result = await new SourceTypeDetector(web).DetectAsync("https://status.cloud.microsoft", CancellationToken.None);

        Assert.Equal(["Microsoft 365", "Microsoft 365 consumer apps", "Azure"], result.Choices.Select(c => c.Name));
    }

    [Fact]
    public async Task With_only_one_feed_left_there_is_nothing_to_choose()
    {
        var web = new FakeWeb { [M365Feed] = Feed };

        var result = await new SourceTypeDetector(web).DetectAsync("https://status.cloud.microsoft", CancellationToken.None);

        Assert.Equal(M365Feed, result.Url);
        Assert.Empty(result.Choices);
        Assert.Contains("Microsoft 365 type with a connection", result.Explanation);
    }

    [Fact]
    public async Task An_old_address_that_redirects_to_a_known_page_finds_its_feed()
    {
        // The service health link in Microsoft's admin portal isn't in the list, but it redirects to a page that is.
        var web = new FakeWeb { [M365Feed] = Feed, ["https://portal.office.com/servicestatus"] = AppShell };
        web.Redirects["https://portal.office.com/servicestatus"] = "https://status.cloud.microsoft/m365/referrer=serviceStatusRedirect";

        var result = await new SourceTypeDetector(web).DetectAsync("https://portal.office.com/servicestatus", CancellationToken.None);

        Assert.Equal(SourceTypes.Rss, result.Type);
        Assert.Equal(M365Feed, result.Url);
    }

    [Fact]
    public async Task If_a_known_feed_has_moved_detection_carries_on_as_usual()
    {
        // No feed at the known address: the page is checked like any other and nothing is suggested.
        var web = new FakeWeb { ["https://status.cloud.microsoft"] = AppShell };

        var result = await new SourceTypeDetector(web).DetectAsync("https://status.cloud.microsoft", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Microsoft service health status", result.Name);
        Assert.Contains(M365Feed, web.Requested);
        Assert.Contains("https://status.cloud.microsoft", web.Requested);
    }

    [Fact]
    public async Task The_Azure_page_is_read_through_its_feed()
    {
        var web = new FakeWeb { [AzureFeed] = Feed };

        var result = await new SourceTypeDetector(web).DetectAsync("https://azure.status.microsoft/en-us/status", CancellationToken.None);

        Assert.Equal(SourceTypes.Rss, result.Type);
        Assert.Equal(AzureFeed, result.Url);
        Assert.Contains("Azure Service Health", result.Explanation);
        Assert.Empty(result.Choices);
    }

    [Fact]
    public async Task The_Zendesk_page_uses_the_zendesk_type()
    {
        var web = new FakeWeb { ["https://status.zendesk.com/api/incidents/active"] = """{"data":[],"included":[]}""" };

        var result = await new SourceTypeDetector(web).DetectAsync("https://status.zendesk.com/", CancellationToken.None);

        Assert.Equal(SourceTypes.Zendesk, result.Type);
        Assert.Equal("https://status.zendesk.com", result.Url);
        Assert.Equal("Zendesk", result.Name);
        Assert.Contains("status API", result.Explanation);
        Assert.Empty(result.Choices);
    }

    [Fact]
    public async Task An_AdminLabs_page_is_read_through_its_status_api()
    {
        const string page = """<html><head><title>Document360 Status</title></head><body><script>url: "/status/subscribe/id/107010e5-4082-11e8-88e9-000c29d658bc"</script></body></html>""";
        var web = new FakeWeb
        {
            ["https://status.document360.com/"] = page,
            ["https://status.document360.com/status/api/id/107010e5-4082-11e8-88e9-000c29d658bc"] = """{"status_page_id":"107010e5-4082-11e8-88e9-000c29d658bc","components":[]}""",
        };

        var result = await new SourceTypeDetector(web).DetectAsync("https://status.document360.com/", CancellationToken.None);

        Assert.Equal(SourceTypes.AdminLabs, result.Type);
        Assert.Equal("https://status.document360.com", result.Url);
        Assert.Equal("Document360 Status", result.Name);
        Assert.Equal("107010e5-4082-11e8-88e9-000c29d658bc", result.Settings["pageId"]);
    }

    [Fact]
    public async Task If_the_Zendesk_api_answers_with_something_else_nothing_is_suggested()
    {
        var web = new FakeWeb { ["https://status.zendesk.com/api/incidents/active"] = """{"error":"gone"}""", ["https://status.zendesk.com/"] = AppShell };

        var result = await new SourceTypeDetector(web).DetectAsync("https://status.zendesk.com/", CancellationToken.None);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task The_api_accepts_an_address_without_https()
    {
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
        });
        var client = app.CreateClient();

        // "localhost" becomes https://localhost, which is then refused as a local address rather than as a bad address.
        var response = await client.PostAsJsonAsync("/api/detect", new { url = "localhost" });
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(PublicAddresses.Refused, error);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Answers from a fixed set of pages, follows the given redirects and records every address asked for.</summary>
    private sealed class FakeWeb : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, string> _pages = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Redirects { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Requested { get; } = [];

        public string this[string url] { set => _pages[url] = value; }
        public void Remove(string url) => _pages.Remove(url);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.OriginalString;
            Requested.Add(url);
            if (!_pages.TryGetValue(url, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            // Where the real client would have ended up after following a redirect.
            var final = Redirects.TryGetValue(url, out var target) ? new HttpRequestMessage(HttpMethod.Get, target) : request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body), RequestMessage = final });
        }
    }
}

/// <summary>Reading Microsoft's feeds, saved from status.cloud.microsoft on 14 Nov 2026.</summary>
public class MicrosoftFeedTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-14T06:00:00Z");

    private static string Fixture(string name) => File.ReadAllText(Path.Combine("Fixtures", name));

    [Fact]
    public void An_item_whose_status_element_says_something_is_wrong_is_open()
    {
        // <status>ServiceDegradation</status>, during the 12-13 Nov Microsoft 365 incident.
        var snapshot = RssAdapter.Parse(Fixture("microsoft-365.rss"), new SourceDefinition { Url = "https://x" }, Now);

        var incident = Assert.Single(snapshot.Incidents);
        Assert.Equal("78aed2ae-2c7a-4748-8d46-674dec2631b7", incident.ExternalId);
        Assert.NotEqual(ServiceHealth.Operational, snapshot.Overall);
    }

    [Fact]
    public void It_stays_open_past_the_usual_age_limits_until_the_status_changes()
    {
        var weeksLater = Now.AddDays(30);
        var snapshot = RssAdapter.Parse(Fixture("microsoft-365.rss"), new SourceDefinition { Url = "https://x", Settings = new() { ["unknownIsActive"] = "false" } }, weeksLater);

        Assert.Single(snapshot.Incidents);
    }

    [Fact]
    public void An_item_marked_available_is_not_an_incident()
    {
        // Power Platform's feed always holds one item explaining the page, rebuilt every few minutes.
        var snapshot = RssAdapter.Parse(Fixture("microsoft-power-platform.rss"), new SourceDefinition { Url = "https://x" }, Now);

        Assert.Empty(snapshot.Incidents);
        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);
    }

    [Theory]
    [InlineData("Available")]
    [InlineData("Service restored")]
    [InlineData("ServiceOperational")]
    [InlineData("falsePositive")]
    public void Other_all_is_well_statuses_close_the_item_too(string status)
    {
        var xml = Fixture("microsoft-365.rss").Replace("<status>ServiceDegradation</status>", $"<status>{status}</status>");
        Assert.Empty(RssAdapter.Parse(xml, new SourceDefinition { Url = "https://x" }, Now).Incidents);
    }

    [Fact]
    public void Consumer_apps_show_only_those_with_a_problem()
    {
        var source = ConsumerSource();
        var all = Fixture("microsoft-365-consumer.json");

        // As saved: nine apps operational and one restored, so nothing is open.
        var calm = JsonFeedAdapter.Parse(JsonDocument.Parse(all).RootElement, source);
        Assert.Empty(calm.Incidents);

        // One app with a problem becomes the only incident.
        var troubled = JsonFeedAdapter.Parse(JsonDocument.Parse(all.Replace("\"Status\":\"Service restored\"", "\"Status\":\"Service degradation\"")).RootElement, source);
        var incident = Assert.Single(troubled.Incidents);
        Assert.Equal("M365Consumer", incident.ExternalId);
        Assert.StartsWith("Users may be unable to access", incident.Title);
        Assert.Contains("Final status", incident.LatestMessage);
    }

    /// <summary>The settings the "Add a provider" helper offers for Microsoft 365 consumer apps.</summary>
    private static SourceDefinition ConsumerSource() => new()
    {
        Url = "https://status.cloud.microsoft/api/posts/m365Consumer",
        Type = SourceTypes.Json,
        Settings = new()
        {
            ["itemsPath"] = "$",
            ["statusPath"] = "Status",
            ["closedStatuses"] = "Operational,Available,Service restored,Resolved",
            ["titlePath"] = "Title",
            ["messagePath"] = "Message",
            ["idPath"] = "ServiceWorkloadName",
            ["updatedPath"] = "LastUpdatedTime",
            ["impactPath"] = "Status",
        },
    };
}
