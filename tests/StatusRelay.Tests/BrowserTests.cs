using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using StatusRelay.Core.Advisories;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>
/// Runs only when STATUSRELAY_TEST_BROWSER is set, as it is in CI, because it needs Playwright's Chromium:
/// <c>pwsh tests/StatusRelay.Tests/bin/Debug/net10.0/playwright.ps1 install chromium</c>.
/// </summary>
public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STATUSRELAY_TEST_BROWSER")))
            Skip = "No browser tests. Install Playwright's Chromium and set STATUSRELAY_TEST_BROWSER=1.";
    }
}

/// <summary>
/// One running copy of the app on a real port, and one headless Chromium, shared by the browser tests. Two providers
/// ("Vendor" reads fine, "Other" fails), some history for each, and two security advisories.
/// </summary>
public class BrowserApp : IAsyncLifetime
{
    private const string PageUrl = "https://status.vendor.test";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program>? _factory;
    private IPlaywright? _playwright;

    public IBrowser Browser { get; private set; } = null!;
    public Uri Address { get; private set; } = null!;
    public IServiceProvider Services => _factory!.Services;

    private sealed class ProviderHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsoluteUri == PageUrl + "/api/v2/summary.json"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""
                        {
                          "page": { "id": "p1", "name": "Vendor", "url": "{{PageUrl}}" },
                          "status": { "indicator": "none", "description": "All Systems Operational" },
                          "components": [{ "id": "c1", "name": "API", "status": "operational" }],
                          "incidents": [], "scheduled_maintenances": []
                        }
                        """, Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STATUSRELAY_TEST_BROWSER"))) return;

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseUrls("http://127.0.0.1:0");
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
            b.UseSetting("StatusRelay:Sources:0:Name", "Vendor");
            b.UseSetting("StatusRelay:Sources:0:Type", "statuspage");
            b.UseSetting("StatusRelay:Sources:0:Url", PageUrl);
            b.UseSetting("StatusRelay:Sources:1:Name", "Other");
            b.UseSetting("StatusRelay:Sources:1:Type", "statuspage");
            b.UseSetting("StatusRelay:Sources:1:Url", "https://status.other.test");
            b.UseSetting("StatusRelay:Advisories:Enabled", "true");
            // Every outside request, the advisory feeds' included, goes to the fake provider.
            b.ConfigureTestServices(services =>
                services.AddHttpClient(AdapterSupport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ProviderHandler()));
            Configure(b);
        });
        _factory.UseKestrel();
        Address = _factory.CreateClient().BaseAddress!;

        var store = _factory.Services.GetRequiredService<IStatusStore>();
        await store.AppendEventsAsync(
        [
            Samples.Event(source: "vendor", title: "Vendor slow logins", impact: ServiceHealth.Degraded, at: DateTimeOffset.UtcNow.AddHours(-3)),
            Samples.Event(source: "other", title: "Other is down", impact: ServiceHealth.MajorOutage, at: DateTimeOffset.UtcNow.AddHours(-2)),
        ], CancellationToken.None);
        await _factory.Services.GetRequiredService<IAdvisoryStore>().SaveAdvisoriesAsync(
        [
            new() { CveId = "CVE-2026-1001", Source = "nvd", Severity = "Critical", Score = 9.8, Description = "Critical but not exploited.", Product = "Oracle Java SE", PublishedAt = DateTimeOffset.UtcNow.AddDays(-1) },
            new() { CveId = "CVE-2026-1002", Source = "kev", Severity = "High", Score = 8.1, Description = "Exploited in the wild.", Product = "Microsoft Windows", IsExploited = true, PublishedAt = DateTimeOffset.UtcNow.AddDays(-2), ExploitedAddedAt = DateTimeOffset.UtcNow.AddHours(-5) },
        ], CancellationToken.None);

        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { Headless = true });
    }

    /// <summary>Extra settings for a fixture that needs them.</summary>
    protected virtual void Configure(IWebHostBuilder builder) { }

    public async Task DisposeAsync()
    {
        if (_playwright is null) return;
        await Browser.DisposeAsync();
        _playwright.Dispose();
        _factory!.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}

/// <summary>The same app as a public read-only copy.</summary>
public sealed class ReadOnlyBrowserApp : BrowserApp
{
    public const string Link = "https://example.test/run-your-own";

    protected override void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("StatusRelay:Auth:ReadOnly", "true");
        builder.UseSetting("StatusRelay:Auth:ReadOnlyLink", Link);
        builder.UseSetting("StatusRelay:Auth:ReadOnlyDownload", "true");
    }
}

/// <summary>A fresh browser tab per test. Every script error and console error on the page is collected.</summary>
public abstract class BrowserPage(BrowserApp app) : IAsyncLifetime
{
    private IBrowserContext _context = null!;
    protected IPage _page = null!;
    protected readonly List<string> _errors = [];

    public async Task InitializeAsync()
    {
        if (app.Browser is null) return;
        _context = await app.Browser.NewContextAsync(new() { BaseURL = app.Address.ToString() });
        _context.SetDefaultTimeout(15_000);
        _page = await _context.NewPageAsync();
        _page.PageError += (_, error) => _errors.Add("Script error: " + error);
        _page.Console += (_, message) => { if (message.Type == "error") _errors.Add("Console error: " + message.Text); };
    }

    public async Task DisposeAsync()
    {
        if (_context is not null) await _context.DisposeAsync();
    }

    protected async Task OpenDashboard()
    {
        await _page.GotoAsync("/");
        await Assertions.Expect(_page.Locator("#src-vendor")).ToBeVisibleAsync();
    }
}

/// <summary>
/// The dashboard and the settings screen in a real browser, so a mistake in app.js or settings.js fails a test
/// instead of being found by hand. Every script error and console error on the page fails the test.
/// </summary>
public sealed class BrowserTests(BrowserApp app) : BrowserPage(app), IClassFixture<BrowserApp>
{
    [BrowserFact]
    public async Task History_filters_by_provider_and_severity()
    {
        await OpenDashboard();
        await _page.Locator("#events-title").ClickAsync();
        var events = _page.Locator("#events");
        await Assertions.Expect(events).ToContainTextAsync("Vendor slow logins");
        await Assertions.Expect(events).ToContainTextAsync("Other is down");

        await _page.Locator("#history-source").SelectOptionAsync("vendor");
        await Assertions.Expect(events).Not.ToContainTextAsync("Other is down");
        await Assertions.Expect(events).ToContainTextAsync("Vendor slow logins");

        await _page.Locator("#history-source").SelectOptionAsync("");
        await _page.Locator("#history-impact").SelectOptionAsync("MajorOutage");
        await Assertions.Expect(events).Not.ToContainTextAsync("Vendor slow logins");
        await Assertions.Expect(events).ToContainTextAsync("Other is down");

        await _page.Locator("#history-source").SelectOptionAsync("vendor");
        await Assertions.Expect(_page.Locator("#no-events")).ToHaveTextAsync("Nothing matches these filters.");
        Assert.Empty(_errors);
    }

    [BrowserFact]
    public async Task Security_advisories_show_and_filter_to_actively_exploited()
    {
        await OpenDashboard();
        var section = _page.Locator("#advisories-section");
        await Assertions.Expect(section).ToBeVisibleAsync();
        await _page.Locator("#advisories-title").ClickAsync();

        var list = _page.Locator("#advisories");
        await Assertions.Expect(list.Locator("li")).ToHaveCountAsync(2);
        await Assertions.Expect(list.Locator("li", new() { HasText = "CVE-2026-1002" })).ToContainTextAsync("Actively exploited");

        await _page.Locator("#advisory-exploited").CheckAsync();
        await Assertions.Expect(list.Locator("li")).ToHaveCountAsync(1);
        await Assertions.Expect(list).ToContainTextAsync("CVE-2026-1002");

        // The feeds are faked and answer 404, so the page says it couldn't read them; that is the only thing allowed.
        Assert.Empty(_errors);
    }

    [BrowserFact]
    public async Task The_top_advisories_show_under_the_providers_newly_exploited_first()
    {
        await OpenDashboard();
        var strip = _page.Locator("#top-advisories");
        await Assertions.Expect(strip).ToBeVisibleAsync();

        var rows = strip.Locator("li");
        await Assertions.Expect(rows).ToHaveCountAsync(2);
        await Assertions.Expect(rows.Nth(0)).ToContainTextAsync("CVE-2026-1002");
        await Assertions.Expect(rows.Nth(0)).ToContainTextAsync("Microsoft Windows");
        await Assertions.Expect(rows.Nth(0)).ToContainTextAsync("Actively exploited");
        await Assertions.Expect(rows.Nth(1)).ToContainTextAsync("CVE-2026-1001");
        await Assertions.Expect(rows.Nth(1)).ToContainTextAsync("Oracle Java SE");
        await Assertions.Expect(rows.Nth(1)).ToContainTextAsync("Critical 9.8");

        // "See all" opens the full list.
        await _page.Locator("#all-advisories").ClickAsync();
        await Assertions.Expect(_page.Locator("#advisories li")).ToHaveCountAsync(2);
        Assert.Empty(_errors);
    }

    [BrowserFact]
    public async Task The_dashboard_shows_a_provider_without_errors()
    {
        await _page.GotoAsync("/");

        await Assertions.Expect(_page.Locator("#src-vendor .name")).ToHaveTextAsync("Vendor");
        await Assertions.Expect(_page.Locator("#checked")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^Updated"));
        await Assertions.Expect(_page.Locator("#headline")).Not.ToHaveTextAsync("Loading provider status…");
        Assert.Empty(_errors);
    }

    [BrowserFact]
    public async Task Every_type_the_server_knows_has_a_settings_form_that_draws()
    {
        var response = await _page.APIRequest.GetAsync("api/admin/config");
        using var config = JsonDocument.Parse(await response.TextAsync());
        await OpenSettings();

        foreach (var (kind, one, typesFrom, extra) in new[]
        {
            ("sources", "provider", "sourceTypes", new[] { "auto", "inbound" }),
            ("channels", "channel", "channelTypes", Array.Empty<string>()),
            ("connections", "connection", "connectionKinds", Array.Empty<string>()),
        })
        {
            var group = _page.Locator($"#settings-{kind}");
            await group.GetByRole(AriaRole.Button, new() { Name = $"Add {one}", Exact = true }).ClickAsync();
            var form = group.Locator("form.settings-form");
            var type = form.Locator("select").Nth(0);

            // A type the server has but the page has no form for would be missing from this list.
            var known = config.RootElement.GetProperty(typesFrom).EnumerateArray().Select(t => t.GetString()!).Concat(extra).Distinct().Order().ToList();
            var offered = (await type.Locator("option").EvaluateAllAsync<string[]>("options => options.map(o => o.value)")).Order().ToList();
            Assert.Equal(known, offered);

            foreach (var value in offered)
            {
                await type.SelectOptionAsync(value);
                Assert.True(await form.Locator("input, select, textarea").CountAsync() >= 3, $"The {value} {one} form drew no fields.");
            }
            await form.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        }
        Assert.Empty(_errors);
    }

    [BrowserFact]
    public async Task A_channel_added_and_edited_on_the_settings_screen_keeps_its_saved_address()
    {
        const string hook = "https://hooks.example.test/kept-secret";
        await OpenSettings();
        var group = _page.Locator("#settings-channels");

        // Add a webhook channel.
        await group.GetByRole(AriaRole.Button, new() { Name = "Add channel", Exact = true }).ClickAsync();
        var form = group.Locator("form.settings-form");
        await form.GetByLabel("Name", new() { Exact = true }).FillAsync("Browser hook");
        await form.GetByLabel("Type", new() { Exact = true }).SelectOptionAsync("webhook");
        await form.GetByLabel("Address", new() { Exact = true }).FillAsync(hook);
        await form.GetByRole(AriaRole.Button, new() { Name = "Add channel" }).ClickAsync();

        var row = group.Locator(".settings-row", new() { HasText = "Browser hook" });
        await Assertions.Expect(row).ToBeVisibleAsync();

        // Edit only the severity. The address comes back masked and is sent back masked; the saved one must stay.
        await row.GetByRole(AriaRole.Button, new() { Name = "Edit" }).ClickAsync();
        form = group.Locator("form.settings-form");
        await Assertions.Expect(form.GetByLabel("Address", new() { Exact = true })).ToHaveValueAsync("********");
        await form.GetByLabel("Lowest severity (optional)", new() { Exact = true }).SelectOptionAsync("MajorOutage");
        await form.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(form).ToBeHiddenAsync();

        var saved = await Until(() => app.Services.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>().CurrentValue.Channels
            .FirstOrDefault(c => c.Name == "Browser hook" && c.MinimumImpact is not null));
        Assert.Equal(hook, saved.Url);
        Assert.Equal("MajorOutage", saved.MinimumImpact);
        Assert.Empty(_errors);
    }

    [BrowserFact]
    public async Task Changing_where_a_channel_sends_while_a_secret_is_masked_shows_why_it_was_not_saved()
    {
        await OpenSettings();
        var group = _page.Locator("#settings-channels");

        await group.GetByRole(AriaRole.Button, new() { Name = "Add channel", Exact = true }).ClickAsync();
        var form = group.Locator("form.settings-form");
        await form.GetByLabel("Name", new() { Exact = true }).FillAsync("Browser ntfy");
        await form.GetByLabel("Type", new() { Exact = true }).SelectOptionAsync("ntfy");
        await form.GetByLabel("Topic address", new() { Exact = true }).FillAsync("https://ntfy.example.test/ops");
        await form.GetByLabel("Access token (optional)", new() { Exact = true }).FillAsync("tk_test_only");
        await form.GetByRole(AriaRole.Button, new() { Name = "Add channel" }).ClickAsync();

        var row = group.Locator(".settings-row", new() { HasText = "Browser ntfy" });
        await row.GetByRole(AriaRole.Button, new() { Name = "Edit" }).ClickAsync();
        form = group.Locator("form.settings-form");
        await form.GetByLabel("Topic address", new() { Exact = true }).FillAsync("https://elsewhere.example.test/ops");
        await form.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Assertions.Expect(form.GetByRole(AriaRole.Alert)).ToContainTextAsync("type the saved secrets again");
        var saved = app.Services.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>().CurrentValue.Channels.Single(c => c.Name == "Browser ntfy");
        Assert.Equal("https://ntfy.example.test/ops", saved.Url);
        Assert.Equal("tk_test_only", saved.Settings["token"]);

        // The refusal is a 400 the page expects, so the browser logs it; nothing else may go wrong.
        Assert.DoesNotContain(_errors, e => !e.Contains("400"));
    }

    private async Task OpenSettings()
    {
        await OpenDashboard();
        await _page.Locator("#settings-fold > summary").ClickAsync();
        await Assertions.Expect(_page.Locator("#settings-channels")).ToBeVisibleAsync();
    }

    private static async Task<T> Until<T>(Func<T?> read) where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            if (read() is { } value) return value;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The saved settings never took effect.");
            await Task.Delay(100);
        }
    }
}

/// <summary>A public read-only copy: status and history for everyone, nothing to change, and a note on what a full install does.</summary>
public sealed class ReadOnlyBrowserTests(ReadOnlyBrowserApp app) : BrowserPage(app), IClassFixture<ReadOnlyBrowserApp>
{
    [BrowserFact]
    public async Task A_read_only_copy_explains_itself_and_offers_nothing_to_change()
    {
        await OpenDashboard();

        var note = _page.Locator("#readonly-note");
        await Assertions.Expect(note).ToBeVisibleAsync();
        await Assertions.Expect(note).ToContainTextAsync("Alerts.");
        await Assertions.Expect(note.GetByRole(AriaRole.Link, new() { Name = "How to run your own copy" }))
            .ToHaveAttributeAsync("href", ReadOnlyBrowserApp.Link);

        // The setup can be taken away to start another copy, without leaving the page.
        var download = _page.WaitForDownloadAsync();
        await note.GetByRole(AriaRole.Link, new() { Name = "Download this setup" }).ClickAsync();
        var file = await download;
        Assert.Equal("statusrelay.json", file.SuggestedFilename);
        Assert.Contains("\"Vendor\"", await File.ReadAllTextAsync(await file.PathAsync()));

        foreach (var hidden in new[] { "#refresh", "#signin-open", "#key-open", "#add-section", "#settings-section", "#channels-section" })
            await Assertions.Expect(_page.Locator(hidden)).ToBeHiddenAsync();

        // Status and history are still there for everyone.
        await Assertions.Expect(_page.Locator("#src-vendor .name")).ToHaveTextAsync("Vendor");
        await _page.Locator("#events-title").ClickAsync();
        await Assertions.Expect(_page.Locator("#events")).ToContainTextAsync("Vendor slow logins");
        Assert.Empty(_errors);
    }
}
