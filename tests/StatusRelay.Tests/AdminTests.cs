using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

public sealed class AdminApiTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _apps = [];
    private const string Key = "admin-key";

    private HttpClient Client(bool withKey = true, params (string, string)[] settings)
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
            b.UseSetting("StatusRelay:Auth:AdminKey", Key);
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });
        _apps.Add(app);
        var client = app.CreateClient();
        if (withKey) client.DefaultRequestHeaders.Add(StatusRelay.Web.StatusRelayAuth.AdminKeyHeader, Key);
        return client;
    }

    private static async Task<JsonElement> Config(HttpClient client) =>
        JsonDocument.Parse(await client.GetStringAsync("/api/admin/config")).RootElement;

    private static readonly object Slack = new { name = "Ops Slack", type = "slack", url = "https://hooks.slack.com/services/LITERAL-HOOK" };

    private string SavedFile => File.ReadAllText(Path.Combine(_folder, "managed-config.json"));

    [Theory]
    [InlineData("GET", "/api/admin/config")]
    [InlineData("POST", "/api/admin/sources")]
    [InlineData("PUT", "/api/admin/channels/x")]
    [InlineData("DELETE", "/api/admin/connections/x")]
    [InlineData("PUT", "/api/admin/advisories")]
    public async Task Everything_needs_an_admin(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT") request.Content = JsonContent.Create(new { name = "x" });
        var response = await Client(withKey: false).SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_new_provider_is_live_without_a_restart_and_survives_one()
    {
        var client = Client();
        var created = await client.PostAsJsonAsync("/api/admin/sources", new { name = "My Page", type = "inbound", url = "https://example.com", settings = new { token = "abc" } });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        Assert.Contains("My Page", await client.GetStringAsync("/api/sources"));
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/hooks/my-page/abc", new { id = "a", title = "Broken" })).StatusCode);

        Assert.Contains("My Page", await Client().GetStringAsync("/api/sources"));
    }

    [Fact]
    public async Task Secrets_are_encrypted_on_disk_and_never_returned()
    {
        var client = Client();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/channels", Slack)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/channels", new { name = "Bot", type = "telegram", settings = new { botToken = "LITERAL-TOKEN", chatId = "42" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/connections", new { name = "Entra", kind = "entra", settings = new { tenantId = "t1", clientSecret = "LITERAL-SECRET" } })).StatusCode);

        Assert.DoesNotContain("LITERAL", SavedFile);
        Assert.Contains("enc:", SavedFile);
        Assert.Contains("t1", SavedFile);

        foreach (var path in new[] { "/api/admin/config", "/api/channels", "/api/config/export" })
            Assert.DoesNotContain("LITERAL", await client.GetStringAsync(path));

        var config = await Config(client);
        Assert.Equal(StatusRelay.Web.AdminApi.Mask, config.GetProperty("channels")[0].GetProperty("item").GetProperty("url").GetString());
    }

    [Fact]
    public async Task References_stay_readable_and_are_not_encrypted()
    {
        var client = Client();
        Environment.SetEnvironmentVariable("STATUSRELAY_TEST_REF", "https://hooks.example/REAL-VALUE");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/channels", new { name = "Ref", type = "slack", url = "env:STATUSRELAY_TEST_REF" })).StatusCode);
        Assert.Contains("env:STATUSRELAY_TEST_REF", SavedFile);
        Assert.DoesNotContain("REAL-VALUE", SavedFile);
        Assert.DoesNotContain("resolvedUrl", SavedFile);
        Assert.Equal("env:STATUSRELAY_TEST_REF", (await Config(client)).GetProperty("channels")[0].GetProperty("item").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Saved_secrets_keep_working_after_an_edit_that_leaves_them_masked()
    {
        var client = Client();
        await client.PostAsJsonAsync("/api/admin/channels", Slack);

        var saved = await client.PutAsJsonAsync("/api/admin/channels/ops-slack", new { name = "Renamed", type = "slack", url = StatusRelay.Web.AdminApi.Mask, minimumImpact = "Degraded" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var channel = (await Config(client)).GetProperty("channels")[0].GetProperty("item");
        Assert.Equal("Renamed", channel.GetProperty("name").GetString());
        Assert.Equal("ops-slack", channel.GetProperty("id").GetString());
        Assert.Equal("Degraded", channel.GetProperty("minimumImpact").GetString());
    }

    [Fact]
    public async Task A_saved_secret_cannot_be_redirected_to_another_server()
    {
        var client = Client();
        await client.PostAsJsonAsync("/api/admin/channels", new { name = "Pushy", type = "gotify", url = "https://gotify.example", settings = new { token = "LITERAL-TOKEN" } });

        var redirected = await client.PutAsJsonAsync("/api/admin/channels/pushy", new { name = "Pushy", type = "gotify", url = "https://attacker.example", settings = new { token = StatusRelay.Web.AdminApi.Mask } });
        Assert.Equal(HttpStatusCode.BadRequest, redirected.StatusCode);
        Assert.Contains("type the saved secrets again", await redirected.Content.ReadAsStringAsync());

        await client.PostAsJsonAsync("/api/admin/connections", new { name = "Imap", kind = "imap", settings = new { host = "mail.example", password = "LITERAL-PASSWORD" } });
        var moved = await client.PutAsJsonAsync("/api/admin/connections/imap", new { name = "Imap", kind = "imap", settings = new { host = "attacker.example", password = StatusRelay.Web.AdminApi.Mask } });
        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);

        // Removing a setting to fall back on a default is a redirect too.
        await client.PostAsJsonAsync("/api/admin/connections", new { name = "Idp", kind = "entra", settings = new { tenantId = "t", clientSecret = "LITERAL", authority = "https://login.example" } });
        var dropped = await client.PutAsJsonAsync("/api/admin/connections/idp", new { name = "Idp", kind = "entra", settings = new { tenantId = "t", clientSecret = StatusRelay.Web.AdminApi.Mask } });
        Assert.Equal(HttpStatusCode.BadRequest, dropped.StatusCode);
    }

    [Fact]
    public async Task The_mask_is_not_accepted_as_a_new_secret()
    {
        var client = Client();
        var response = await client.PostAsJsonAsync("/api/admin/channels", new { name = "X", type = "telegram", settings = new { botToken = StatusRelay.Web.AdminApi.Mask, chatId = "1" } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_folder, "managed-config.json")));
    }

    public static TheoryData<string, object> BadEntries => new()
    {
        { "sources", new { name = "", type = "rss", url = "https://x.example" } },
        { "sources", new { name = "A", type = "nonsense", url = "https://x.example" } },
        { "sources", new { name = "A", type = "rss", url = "ftp://x.example" } },
        { "sources", new { name = "A", type = "rss", url = "javascript:alert(1)" } },
        { "sources", new { name = "A", type = "inbound", url = "https://x.example" } },
        { "sources", new { name = "A", type = "rss", url = "https://x.example", connection = "missing" } },
        { "channels", new { name = "A", type = "pigeon", url = "https://x.example" } },
        { "channels", new { name = "A", type = "slack", url = "not a url" } },
        { "channels", new { name = "A", type = "slack", url = "https://x.example", minimumImpact = "Terrible" } },
        { "channels", new { name = "", type = "slack", url = "https://x.example" } },
        { "connections", new { name = "A", kind = "pigeon" } },
    };

    [Theory, MemberData(nameof(BadEntries))]
    public async Task Mistakes_are_refused_with_a_reason_and_nothing_is_saved(string kind, object body)
    {
        var response = await Client().PostAsJsonAsync($"/api/admin/{kind}", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("error", await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(Path.Combine(_folder, "managed-config.json")));
    }

    [Fact]
    public async Task Names_must_be_unique_and_config_file_entries_are_read_only()
    {
        var client = Client(true,
            ("StatusRelay:Sources:0:Name", "From file"),
            ("StatusRelay:Sources:0:Type", "inbound"),
            ("StatusRelay:Sources:0:Url", "https://example.com"));

        var clash = await client.PostAsJsonAsync("/api/admin/sources", new { name = "From File", type = "rss", url = "https://x.example" });
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);

        var edit = await client.PutAsJsonAsync("/api/admin/sources/from-file", new { name = "Hacked", type = "rss", url = "https://x.example" });
        Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/admin/sources/from-file")).StatusCode);

        var entry = (await Config(client)).GetProperty("sources")[0];
        Assert.False(entry.GetProperty("managed").GetBoolean());
    }

    [Fact]
    public async Task Removing_takes_effect_and_a_connection_in_use_is_kept()
    {
        var client = Client();
        await client.PostAsJsonAsync("/api/admin/connections", new { name = "Api", kind = "bearer", settings = new { token = "abc" } });
        await client.PostAsJsonAsync("/api/admin/sources", new { name = "Feed", type = "json", url = "https://x.example", connection = "api" });

        var refused = await client.DeleteAsync("/api/admin/connections/api");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Feed", await refused.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync("/api/admin/sources/feed")).StatusCode);
        Assert.DoesNotContain("Feed", await client.GetStringAsync("/api/sources"));
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync("/api/admin/connections/api")).StatusCode);
    }

    [Fact]
    public async Task A_damaged_settings_file_is_not_overwritten()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "managed-config.json");
        await File.WriteAllTextAsync(path, "{ damaged");

        var client = Client();
        Assert.Contains("damaged", (await Config(client)).GetProperty("problem").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/admin/channels", Slack)).StatusCode);
        Assert.Equal("{ damaged", await File.ReadAllTextAsync(path));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dashboard")).StatusCode);
    }

    [Fact]
    public async Task Metrics_are_off_by_default_and_respect_a_token()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Client().GetAsync("/metrics")).StatusCode);

        var client = Client(false, ("StatusRelay:Metrics:Enabled", "true"), ("StatusRelay:Metrics:Token", "scrape"),
            ("StatusRelay:Channels:0:Name", "Ops"), ("StatusRelay:Channels:0:Type", "slack"), ("StatusRelay:Channels:0:Url", "https://x.example"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/metrics")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new("Bearer", "scrape");
        var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("# TYPE statusrelay_channel_pending gauge", text);
        Assert.Contains("statusrelay_channel_pending{channel=\"ops\"} 0", text);
        Assert.DoesNotContain("x.example", text);
    }

    [Fact]
    public async Task Advisory_settings_saved_here_replace_the_config_file_and_keep_the_key_secret()
    {
        var client = Client(true, ("StatusRelay:Advisories:Keywords:0", "PHP"));
        var services = ((WebApplicationFactory<Program>)_apps[^1]).Services;
        var advisories = (await Config(client)).GetProperty("advisories");
        Assert.False(advisories.GetProperty("managed").GetBoolean());
        Assert.Equal("PHP", advisories.GetProperty("item").GetProperty("keywords")[0].GetString());

        var body = new { enabled = true, keywords = new[] { "OpenSSL", " ", "openssl" }, maxAgeDays = 7, digestHourUtc = 9, nvdApiKey = "LITERAL-NVD", nvdInterval = "02:00:00", kevInterval = "06:00:00" };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/admin/advisories", body)).StatusCode);

        Assert.DoesNotContain("LITERAL", SavedFile);
        Assert.Contains("enc:", SavedFile);
        Assert.DoesNotContain("LITERAL", await client.GetStringAsync("/api/admin/config"));
        advisories = (await Config(client)).GetProperty("advisories");
        Assert.True(advisories.GetProperty("managed").GetBoolean());
        Assert.Equal(StatusRelay.Web.AdminApi.Mask, advisories.GetProperty("item").GetProperty("nvdApiKey").GetString());
        Assert.Equal(["OpenSSL"], advisories.GetProperty("item").GetProperty("keywords").EnumerateArray().Select(k => k.GetString()));
        Assert.Contains("\"enabled\":true", await client.GetStringAsync("/api/advisories"));

        // Sending the mask back keeps the saved key.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/admin/advisories", body with { nvdApiKey = StatusRelay.Web.AdminApi.Mask, maxAgeDays = 10 })).StatusCode);
        var current = services.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>().CurrentValue.Advisories;
        Assert.Equal("LITERAL-NVD", current.NvdApiKey);
        Assert.Equal(10, current.MaxAgeDays);

        var refused = await client.PutAsJsonAsync("/api/admin/advisories", body with { maxAgeDays = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("between 1 and 120", await refused.Content.ReadAsStringAsync());

        // Vendor scores: any spelling of the three modes is saved in the usual one, anything else is refused.
        Assert.Equal("All", current.VendorScores);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/admin/advisories", new { body.enabled, body.keywords, body.maxAgeDays, body.digestHourUtc, body.nvdInterval, body.kevInterval, vendorScores = "keywords" })).StatusCode);
        Assert.Equal("Keywords", services.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>().CurrentValue.Advisories.VendorScores);
        Assert.Equal("Keywords", (await Config(client)).GetProperty("advisories").GetProperty("item").GetProperty("vendorScores").GetString());
        var badMode = await client.PutAsJsonAsync("/api/admin/advisories", new { body.enabled, body.maxAgeDays, body.digestHourUtc, body.nvdInterval, body.kevInterval, vendorScores = "sometimes" });
        Assert.Equal(HttpStatusCode.BadRequest, badMode.StatusCode);
        Assert.Contains("All, Keywords or Off", await badMode.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync("/api/admin/advisories")).StatusCode);
        advisories = (await Config(client)).GetProperty("advisories");
        Assert.False(advisories.GetProperty("managed").GetBoolean());
        Assert.Equal("PHP", advisories.GetProperty("item").GetProperty("keywords")[0].GetString());
    }

    public void Dispose()
    {
        foreach (var app in _apps) app.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}

public sealed class ManagedConfigTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("statusrelay-managed-").FullName;
    private string Path_ => Path.Combine(_folder, "managed-config.json");

    private ManagedConfig New(string keyFolder = "keys") =>
        new(Path_, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_folder, keyFolder))));

    [Fact]
    public async Task A_file_entry_wins_over_a_saved_one_with_the_same_id()
    {
        var managed = New();
        await managed.UpdateAsync(d => d.Sources.Add(new SourceDefinition { Id = "a", Name = "Saved", Url = "https://saved" }));
        await managed.UpdateAsync(d => d.Sources.Add(new SourceDefinition { Id = "b", Name = "Other", Url = "https://other" }));

        var options = new StatusRelayOptions { Sources = [new SourceDefinition { Id = "A", Name = "File", Url = "https://file" }] };
        managed.PostConfigure(null, options);

        Assert.Equal(new[] { "File", "Other" }, options.Sources.Select(s => s.Name));
    }

    [Fact]
    public async Task A_reference_to_a_missing_variable_does_not_break_saving_or_loading()
    {
        var managed = New();
        await managed.UpdateAsync(d => d.Channels.Add(new ChannelDefinition { Id = "c", Name = "C", Type = "slack", Url = "env:STATUSRELAY_NOT_SET_ANYWHERE" }));
        Assert.Equal("env:STATUSRELAY_NOT_SET_ANYWHERE", New().Read().Channels.Single().Url);
    }

    [Fact]
    public async Task Settings_are_found_whatever_the_case_after_loading()
    {
        await New().UpdateAsync(d => d.Channels.Add(new ChannelDefinition { Id = "c", Name = "C", Type = "telegram", Settings = { ["botToken"] = "abc" } }));
        Assert.Equal("abc", New().Read().Channels.Single().Setting("BOTTOKEN"));
    }

    [Fact]
    public async Task A_saved_secret_is_readable_after_a_restart_but_a_lost_key_becomes_a_clear_problem()
    {
        await New().UpdateAsync(d => d.Channels.Add(new ChannelDefinition { Id = "c", Name = "C", Type = "slack", Url = "https://hooks.example/secret" }));
        Assert.Equal("https://hooks.example/secret", New().Read().Channels.Single().ResolvedUrl);

        var withoutKeys = New("other-keys").Read().Channels.Single();
        var ex = Assert.Throws<InvalidOperationException>(() => withoutKeys.ResolvedUrl);
        Assert.Contains("Enter it again", ex.Message);
    }

    [Fact]
    public async Task A_save_is_never_lost_to_someone_reading_the_options_at_the_same_moment()
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton(sp => new ManagedConfig(Path_, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_folder, "keys"))), () => sp.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>()));
        services.AddSingleton<IPostConfigureOptions<StatusRelayOptions>>(sp => sp.GetRequiredService<ManagedConfig>());
        services.AddSingleton<IOptionsChangeTokenSource<StatusRelayOptions>>(sp => sp.GetRequiredService<ManagedConfig>());
        using var provider = services.BuildServiceProvider();

        var monitor = provider.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>();
        var config = provider.GetRequiredService<ManagedConfig>();

        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(n => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) _ = monitor.CurrentValue;
        })).ToList();

        for (var i = 0; i < 300; i++)
        {
            var id = $"s{i}";
            await config.UpdateAsync(d => d.Sources.Add(new SourceDefinition { Id = id, Name = id, Url = "https://x" }));
            Assert.Contains(monitor.CurrentValue.Sources, s => s.Id == id);
        }

        stop.Cancel();
        await Task.WhenAll(readers);
    }

    [Fact]
    public async Task Saving_signals_a_change_so_options_reload()
    {
        var managed = New();
        var token = managed.GetChangeToken();
        Assert.False(token.HasChanged);
        await managed.UpdateAsync(d => d.Sources.Add(new SourceDefinition { Id = "a", Name = "A", Url = "https://a" }));
        Assert.True(token.HasChanged);
        Assert.False(managed.GetChangeToken().HasChanged);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}

public class ExtraChannelTests
{
    private static NotificationMessage Message(StatusEventKind kind = StatusEventKind.IncidentOpened, ServiceHealth impact = ServiceHealth.MajorOutage) =>
        MessageRenderer.Render(new ChannelDefinition { Name = "x", Type = "x" },
            Samples.Event(kind, impact, title: "Outage <users/all> @room") with { IncidentId = "inc1" }, "https://dash.example/");

    private static ChannelDefinition Channel(string url = "", params (string, string)[] settings)
    {
        var channel = new ChannelDefinition { Name = "C", Type = "x", Url = url };
        foreach (var (key, value) in settings) channel.Settings[key] = value;
        return channel;
    }

    private static async Task<(JsonElement Json, HttpRequestMessage Request)> Send(Func<IHttpClientFactory, INotificationChannel> make, ChannelDefinition channel, NotificationMessage? message = null)
    {
        var handler = new RecordingHandler();
        await make(new HandlerFactory(handler)).SendAsync(channel, message ?? Message(), CancellationToken.None);
        var sent = handler.Sent.Single();
        return (JsonDocument.Parse(sent.Body).RootElement, sent.Request);
    }

    [Fact]
    public async Task Google_chat_escapes_so_provider_text_cannot_alert_everyone()
    {
        var (json, _) = await Send(f => new GoogleChatChannel(f), Channel("https://chat.example/hook"));
        var text = json.GetProperty("text").GetString()!;
        Assert.Contains("&lt;users/all&gt;", text);
        Assert.Contains("<https://status.example.com/incidents/1|Open status page>", text);
    }

    [Fact]
    public async Task Telegram_sends_plain_text_to_the_bot_address()
    {
        var (json, request) = await Send(f => new TelegramChannel(f), Channel("", ("botToken", "123:abc"), ("chatId", "-100")));
        Assert.Equal("https://api.telegram.org/bot123:abc/sendMessage", request.RequestUri!.AbsoluteUri);
        Assert.Equal("-100", json.GetProperty("chat_id").GetString());
        Assert.False(json.TryGetProperty("parse_mode", out _));
    }

    [Fact]
    public async Task Telegram_failures_do_not_quote_the_token()
    {
        var channel = new TelegramChannel(new HandlerFactory(new RecordingHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        var ex = await Assert.ThrowsAsync<NotificationException>(() => channel.SendAsync(Channel("", ("botToken", "SECRET"), ("chatId", "1")), Message(), CancellationToken.None));
        Assert.DoesNotContain("SECRET", ex.Message);
        Assert.True(ex.Permanent);
    }

    [Fact]
    public async Task Gotify_uses_its_key_header_and_priority()
    {
        var (json, request) = await Send(f => new GotifyChannel(f), Channel("https://gotify.example/", ("token", "abc")));
        Assert.Equal("https://gotify.example/message", request.RequestUri!.AbsoluteUri);
        Assert.Equal("abc", request.Headers.GetValues("X-Gotify-Key").Single());
        Assert.Equal(9, json.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task Matrix_puts_with_a_stable_transaction_and_no_mentions()
    {
        var message = Message();
        var (json, request) = await Send(f => new MatrixChannel(f), Channel("https://matrix.example", ("accessToken", "tok"), ("roomId", "!room:example")), message);

        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Contains("/rooms/%21room%3Aexample/send/m.room.message/" + message.Events[0].Id.ToString("N"), request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer tok", request.Headers.Authorization!.ToString());
        Assert.Equal(JsonValueKind.Object, json.GetProperty("m.mentions").ValueKind);
        Assert.Empty(json.GetProperty("m.mentions").EnumerateObject());
    }

    [Fact]
    public async Task PagerDuty_triggers_then_resolves_the_same_alert()
    {
        var channel = Channel("", ("routingKey", "rk"));
        var (open, request) = await Send(f => new PagerDutyChannel(f), channel);

        Assert.Equal(PagerDutyChannel.DefaultUrl, request.RequestUri!.AbsoluteUri);
        Assert.Equal("trigger", open.GetProperty("event_action").GetString());
        Assert.Equal("critical", open.GetProperty("payload").GetProperty("severity").GetString());
        Assert.Equal("github/inc1", open.GetProperty("dedup_key").GetString());

        var (closed, _) = await Send(f => new PagerDutyChannel(f), channel, Message(StatusEventKind.IncidentResolved));
        Assert.Equal("resolve", closed.GetProperty("event_action").GetString());
        Assert.Equal("github/inc1", closed.GetProperty("dedup_key").GetString());
        Assert.False(closed.TryGetProperty("payload", out _));
    }

    [Fact]
    public void Missing_settings_are_explained()
    {
        var factory = new HandlerFactory(new RecordingHandler());
        Assert.NotNull(new TelegramChannel(factory).FindProblem(Channel()));
        Assert.NotNull(new GotifyChannel(factory).FindProblem(Channel("https://g.example")));
        Assert.NotNull(new MatrixChannel(factory).FindProblem(Channel("https://m.example", ("roomId", "r"))));
        Assert.NotNull(new PagerDutyChannel(factory).FindProblem(Channel()));
        Assert.NotNull(new GoogleChatChannel(factory).FindProblem(Channel()));
        Assert.Null(new PagerDutyChannel(factory).FindProblem(Channel("", ("routingKey", "rk"))));
    }
}

public sealed class CertificateTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "statusrelay-cert-" + Guid.NewGuid().ToString("N") + ".pfx");
    private readonly X509Certificate2 _certificate;

    public CertificateTests()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=StatusRelay test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(_path, _certificate.Export(X509ContentType.Pfx, "pw"));
    }

    private static byte[] Decode(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/').PadRight(text.Length + (4 - text.Length % 4) % 4, '='));

    [Fact]
    public void The_assertion_is_signed_by_the_certificate_and_names_the_app()
    {
        var now = DateTimeOffset.Parse("2026-11-04T10:00:00Z");
        var parts = ConnectionAuthenticator.BuildAssertion(_path, "pw", "client-1", "https://login.example/token", now).Split('.');

        var head = JsonDocument.Parse(Decode(parts[0])).RootElement;
        Assert.Equal("PS256", head.GetProperty("alg").GetString());
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(_certificate.RawData)).TrimEnd('=').Replace('+', '-').Replace('/', '_'), head.GetProperty("x5t#S256").GetString());

        var body = JsonDocument.Parse(Decode(parts[1])).RootElement;
        Assert.Equal("client-1", body.GetProperty("iss").GetString());
        Assert.Equal("client-1", body.GetProperty("sub").GetString());
        Assert.Equal("https://login.example/token", body.GetProperty("aud").GetString());
        Assert.Equal(now.AddMinutes(10).ToUnixTimeSeconds(), body.GetProperty("exp").GetInt64());

        using var key = _certificate.GetRSAPublicKey()!;
        Assert.True(key.VerifyData(Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}"), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    }

    [Fact]
    public async Task A_connection_with_a_certificate_sends_it_instead_of_a_secret()
    {
        var connection = new ConnectionDefinition { Id = "c", Kind = "entra" };
        connection.Settings["tenantId"] = "t1";
        connection.Settings["clientId"] = "id";
        connection.Settings["certificateFile"] = _path;
        connection.Settings["certificatePassword"] = "pw";
        var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "access_token": "tok", "expires_in": 3600 }""") });
        var auth = new ConnectionAuthenticator(new HandlerFactory(handler), new StaticOptions(new StatusRelayOptions { Connections = [connection] }), TimeProvider.System);

        Assert.Equal("tok", await auth.GetAccessTokenAsync("c", "scope", CancellationToken.None));

        var body = handler.Sent.Single().Body;
        Assert.Contains("client_assertion=", body);
        Assert.Contains("jwt-bearer", body);
        Assert.DoesNotContain("client_secret", body);
    }

    public void Dispose()
    {
        _certificate.Dispose();
        File.Delete(_path);
    }
}
