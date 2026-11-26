using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>
/// The whole app, as it runs: the real host with its background services, a real SQLite database, and only the
/// outside world faked. A provider's status page changes, and a webhook channel receives the alert, passing through
/// the poller, change detection, the store, routing, the delivery log and the dispatcher on the way.
/// </summary>
public sealed class EndToEndTests : IDisposable
{
    private const string PageUrl = "https://status.vendor.test";
    private const string HookUrl = "https://hooks.example.test/statusrelay";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _app;
    private readonly FakeProvider _provider = new();
    private readonly ConcurrentQueue<string> _alerts = new();

    /// <summary>A Statuspage-style vendor whose page says whatever the test sets.</summary>
    private sealed class FakeProvider
    {
        public volatile string Summary = Page(incident: null);
        public int Requests;
    }

    private sealed class ProviderHandler(FakeProvider provider) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref provider.Requests);
            var found = request.RequestUri!.AbsoluteUri == PageUrl + "/api/v2/summary.json";
            return Task.FromResult(found
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(provider.Summary, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>The receiving end of a webhook channel.</summary>
    private sealed class HookHandler(ConcurrentQueue<string> alerts) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsoluteUri != HookUrl) return new HttpResponseMessage(HttpStatusCode.NotFound);
            alerts.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    public EndToEndTests()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
            b.UseSetting("StatusRelay:Sources:0:Name", "Vendor");
            b.UseSetting("StatusRelay:Sources:0:Type", "statuspage");
            b.UseSetting("StatusRelay:Sources:0:Url", PageUrl);
            b.UseSetting("StatusRelay:Channels:0:Name", "Ops hook");
            b.UseSetting("StatusRelay:Channels:0:Type", "webhook");
            b.UseSetting("StatusRelay:Channels:0:Url", HookUrl);
            b.ConfigureTestServices(services =>
            {
                // Only the network is replaced; everything in between is the real thing.
                services.AddHttpClient(AdapterSupport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ProviderHandler(_provider));
                services.AddHttpClient(HttpChannel.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new HookHandler(_alerts));
            });
        });
    }

    [Fact]
    public async Task A_change_on_a_provider_page_reaches_a_channel_and_so_does_its_resolution()
    {
        var client = _app.CreateClient();
        var poller = _app.Services.GetRequiredService<PollingService>();

        // The first look is a quiet baseline: the source is checked, but nothing is sent.
        await Until(async () => (await Source(client)).GetProperty("pending").GetBoolean() == false, "the first check");
        Assert.Equal("Operational", (await Source(client)).GetProperty("health").GetString());
        Assert.True(_provider.Requests >= 1);
        Assert.Empty(_alerts);

        // The vendor reports an incident.
        _provider.Summary = Page(incident: "investigating");
        poller.RequestRefresh("vendor");
        var opened = await NextAlert("the incident alert");
        Assert.Contains("API errors", opened);
        Assert.Contains("We are looking into it.", opened);
        Assert.Equal("Degraded", (await Source(client)).GetProperty("health").GetString());

        // The vendor fixes it, and the channel hears that too.
        _provider.Summary = Page(incident: null);
        poller.RequestRefresh("vendor");
        var resolved = await NextAlert("the resolution alert");
        Assert.Contains("API errors", resolved);
        Assert.Contains("resolved", resolved, StringComparison.OrdinalIgnoreCase);

        // Each change was sent exactly once, and the history shows both.
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.Empty(_alerts);
        var events = JsonDocument.Parse(await client.GetStringAsync("/api/events")).RootElement;
        var kinds = events.EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToList();
        Assert.Contains("IncidentOpened", kinds);
        Assert.Contains("IncidentResolved", kinds);
    }

    private static async Task<JsonElement> Source(HttpClient client)
    {
        var dashboard = JsonDocument.Parse(await client.GetStringAsync("/api/dashboard")).RootElement;
        return dashboard.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "vendor").Clone();
    }

    private async Task<string> NextAlert(string what)
    {
        string? alert = null;
        await Until(() => Task.FromResult(_alerts.TryDequeue(out alert)), what);
        return alert!;
    }

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Waited {Patience.TotalSeconds} s for {what}.");
            await Task.Delay(200);
        }
    }

    private static string Page(string? incident)
    {
        var incidents = incident is null ? "[]" : $$"""
            [{
              "id": "inc1", "name": "API errors", "status": "{{incident}}", "impact": "minor",
              "created_at": "2026-11-09T10:00:00Z", "updated_at": "2026-11-09T10:05:00Z",
              "shortlink": "https://stspg.io/inc1",
              "incident_updates": [{ "status": "{{incident}}", "body": "We are looking into it.", "created_at": "2026-11-09T10:05:00Z" }],
              "components": [{ "id": "c1", "name": "API" }]
            }]
            """;
        return $$"""
            {
              "page": { "id": "p1", "name": "Vendor", "url": "{{PageUrl}}" },
              "status": { "indicator": "{{(incident is null ? "none" : "minor")}}", "description": "{{(incident is null ? "All Systems Operational" : "Minor Service Outage")}}" },
              "components": [{ "id": "c1", "name": "API", "status": "{{(incident is null ? "operational" : "degraded_performance")}}" }],
              "incidents": {{incidents}},
              "scheduled_maintenances": []
            }
            """;
    }

    public void Dispose()
    {
        _app.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
