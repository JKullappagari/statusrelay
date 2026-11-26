using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Web;
using Xunit;

namespace StatusRelay.Tests;

public sealed class AuthTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _factories = [];
    private static readonly string Hash = StatusRelayAuth.HashPassword("correct horse");

    private WebApplicationFactory<Program> App(params (string Key, string Value)[] settings)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("StatusRelay:DataPath", _folder);
            builder.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "no-such-file.json"));
            foreach (var (key, value) in settings)
                builder.UseSetting(key.StartsWith("StatusRelay:", StringComparison.Ordinal) ? key : "StatusRelay:Auth:" + key, value);
        });
        _factories.Add(factory);
        return factory;
    }

    private static readonly (string, string)[] LocalUsers =
    [
        ("Mode", "Local"),
        ("Users:0:Username", "viewer"), ("Users:0:PasswordHash", Hash), ("Users:0:Role", "Viewer"),
        ("Users:1:Username", "admin"), ("Users:1:PasswordHash", Hash), ("Users:1:Role", "Admin"),
    ];

    private static Task<HttpResponseMessage> Login(HttpClient client, string user, string password = "correct horse") =>
        client.PostAsJsonAsync("/auth/login", new { username = user, password });

    private static async Task<JsonElement> Me(HttpClient client) =>
        JsonDocument.Parse(await client.GetStringAsync("/api/me")).RootElement;

    private static Task<HttpResponseMessage> AdminAction(HttpClient client) => client.PostAsync("/api/refresh", null);

    [Fact]
    public async Task With_no_sign_in_everything_is_open()
    {
        var client = App().CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await AdminAction(client)).StatusCode);
        Assert.True((await Me(client)).GetProperty("canAdmin").GetBoolean());
    }

    [Fact]
    public async Task An_admin_key_protects_admin_actions_only()
    {
        var client = App(("AdminKey", "s3cret")).CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AdminAction(client)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/channels")).StatusCode);

        client.DefaultRequestHeaders.Add(StatusRelayAuth.AdminKeyHeader, "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await AdminAction(client)).StatusCode);

        client.DefaultRequestHeaders.Remove(StatusRelayAuth.AdminKeyHeader);
        client.DefaultRequestHeaders.Add(StatusRelayAuth.AdminKeyHeader, "s3cret");
        Assert.Equal(HttpStatusCode.Accepted, (await AdminAction(client)).StatusCode);
    }

    [Fact]
    public async Task A_read_only_copy_shows_status_but_refuses_every_change()
    {
        var client = App(("ReadOnly", "true"), ("ReadOnlyLink", "https://github.com/example/statusrelay")).CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events")).StatusCode);
        Assert.False((await AdminAction(client)).IsSuccessStatusCode);
        Assert.False((await client.GetAsync("/api/channels")).IsSuccessStatusCode);
        Assert.False((await client.GetAsync("/api/admin/config")).IsSuccessStatusCode);
        Assert.False((await client.PostAsJsonAsync("/api/admin/sources", new { id = "x", type = "statuspage", url = "https://example.com" })).IsSuccessStatusCode);
        Assert.False((await client.PostAsJsonAsync("/api/detect", new { url = "https://example.com" })).IsSuccessStatusCode);

        var me = await Me(client);
        Assert.True(me.GetProperty("canView").GetBoolean());
        Assert.False(me.GetProperty("canAdmin").GetBoolean());
        Assert.True(me.GetProperty("readOnly").GetBoolean());
        Assert.Equal("https://github.com/example/statusrelay", me.GetProperty("readOnlyLink").GetString());
    }

    [Fact]
    public async Task Read_only_wins_over_the_admin_key_and_an_admin_sign_in()
    {
        var keyed = App(("ReadOnly", "true"), ("AdminKey", "s3cret")).CreateClient();
        keyed.DefaultRequestHeaders.Add(StatusRelayAuth.AdminKeyHeader, "s3cret");
        Assert.False((await AdminAction(keyed)).IsSuccessStatusCode);
        Assert.False((await Me(keyed)).GetProperty("adminKeyAccepted").GetBoolean());

        var signedIn = App([.. LocalUsers, ("ReadOnly", "true")]).CreateClient();
        Assert.True((await Login(signedIn, "admin")).IsSuccessStatusCode);
        Assert.False((await AdminAction(signedIn)).IsSuccessStatusCode);
        Assert.False((await Me(signedIn)).GetProperty("canAdmin").GetBoolean());
    }

    [Fact]
    public void A_read_only_copy_drops_channels_connections_and_sources_that_take_things_in()
    {
        var app = App(("ReadOnly", "true"),
            ("StatusRelay:Sources:0:Name", "Public page"), ("StatusRelay:Sources:0:Type", "statuspage"), ("StatusRelay:Sources:0:Url", "https://status.vendor.test"),
            ("StatusRelay:Sources:1:Name", "Vendor hook"), ("StatusRelay:Sources:1:Type", "inbound"),
            ("StatusRelay:Sources:2:Name", "Mailbox"), ("StatusRelay:Sources:2:Type", "email"),
            ("StatusRelay:Sources:3:Name", "Tenant"), ("StatusRelay:Sources:3:Type", "microsoft365"), ("StatusRelay:Sources:3:Connection", "m365"),
            ("StatusRelay:Connections:0:Name", "m365"), ("StatusRelay:Connections:0:Kind", "bearer"), ("StatusRelay:Connections:0:Settings:token", "abc"),
            ("StatusRelay:Channels:0:Name", "Team"), ("StatusRelay:Channels:0:Type", "webhook"), ("StatusRelay:Channels:0:Url", "https://hooks.vendor.test/x"));
        app.CreateClient();

        var options = app.Services.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>().CurrentValue;
        Assert.Equal(["Public page"], options.Sources.Select(s => s.Name));
        Assert.Empty(options.Channels);
        Assert.Empty(options.Connections);
    }

    [Fact]
    public async Task A_read_only_copy_hands_out_its_setup_only_when_allowed_and_without_secrets()
    {
        (string, string)[] sources =
        [
            ("StatusRelay:Sources:0:Id", "vendor"), ("StatusRelay:Sources:0:Name", "Vendor"), ("StatusRelay:Sources:0:Type", "statuspage"),
            ("StatusRelay:Sources:0:Url", "https://status.vendor.test"), ("StatusRelay:Sources:0:Components:0", "API"),
            ("StatusRelay:Sources:1:Id", "feed"), ("StatusRelay:Sources:1:Name", "Feed"), ("StatusRelay:Sources:1:Type", "json"),
            ("StatusRelay:Sources:1:Url", "https://bob:hunter2@feed.vendor.test/status"),
            ("StatusRelay:Sources:1:Settings:itemsPath", "$.incidents"), ("StatusRelay:Sources:1:Settings:apiKey", "Bearer abc"), ("StatusRelay:Sources:1:Settings:header:Authorization", "Bearer xyz"),
            ("StatusRelay:Sources:1:Settings:token", "env:FEED_TOKEN"),
            ("StatusRelay:Channels:0:Name", "Team"), ("StatusRelay:Channels:0:Type", "webhook"), ("StatusRelay:Channels:0:Url", "https://hooks.vendor.test/x"),
            ("StatusRelay:Advisories:Enabled", "true"), ("StatusRelay:Advisories:Keywords:0", "PHP"), ("StatusRelay:Advisories:NvdApiKey", "nvd-key"),
        ];

        // Off unless asked for, and never on a full install, where the settings screen has an export of its own.
        var off = App([("ReadOnly", "true"), .. sources]).CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await off.GetAsync("/api/setup")).StatusCode);
        Assert.False((await Me(off)).GetProperty("setupDownload").GetBoolean());
        var full = App([("ReadOnlyDownload", "true"), .. sources]).CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await full.GetAsync("/api/setup")).StatusCode);

        var onApp = App([("ReadOnly", "true"), ("ReadOnlyDownload", "true"), .. sources]);
        var on = onApp.CreateClient();
        // The app itself keeps the header setting under its full name.
        Assert.Equal("Bearer xyz", onApp.Services.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>().CurrentValue.Sources[1].Settings["header:Authorization"]);
        Assert.True((await Me(on)).GetProperty("setupDownload").GetBoolean());
        var response = await on.GetAsync("/api/setup");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("statusrelay.json", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var text = await response.Content.ReadAsStringAsync();
        foreach (var secret in new[] { "hunter2", "bob", "Bearer abc", "Bearer xyz", "header", "FEED_TOKEN", "nvd-key", "hooks.vendor.test", "Channels" })
            Assert.DoesNotContain(secret, text);

        // The file starts a new copy with the same providers.
        var copy = new StatusRelayOptions();
        new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text))).Build()
            .GetSection("StatusRelay").Bind(copy);
        Assert.Equal(["vendor", "feed"], copy.Sources.Select(s => s.Id));
        Assert.Equal(["API"], copy.Sources[0].Components);
        Assert.Equal("https://feed.vendor.test/status", copy.Sources[1].Url);
        Assert.Equal(new Dictionary<string, string> { ["itemsPath"] = "$.incidents" }, copy.Sources[1].Settings);
        Assert.True(copy.Advisories.Enabled);
        Assert.Equal(["PHP"], copy.Advisories.Keywords);
    }

    private string MakeCertificate(string password)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=StatusRelay keys", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "keys.pfx");
        File.WriteAllBytes(path, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, password));
        return path;
    }

    [Fact]
    public void With_a_certificate_the_keys_on_disk_are_encrypted_and_still_work_after_a_restart()
    {
        var pfx = MakeCertificate("pfx-pass");
        Environment.SetEnvironmentVariable("STATUSRELAY_TEST_PFX_PASSWORD", "pfx-pass");
        (string, string)[] settings =
        [
            ("StatusRelay:KeyProtection:Mode", "Certificate"),
            ("StatusRelay:KeyProtection:CertificatePath", pfx),
            ("StatusRelay:KeyProtection:CertificatePassword", "env:STATUSRELAY_TEST_PFX_PASSWORD"),
        ];

        var first = App(settings);
        first.CreateClient();
        var secret = first.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector("test").Protect("hello");

        var keyFiles = Directory.GetFiles(Path.Combine(_folder, "keys"), "key-*.xml");
        Assert.NotEmpty(keyFiles);
        Assert.All(keyFiles, f => Assert.Contains("<encryptedSecret", File.ReadAllText(f)));
        Assert.Equal(0, KeyProtection.UnprotectedKeys(Path.Combine(_folder, "keys")));

        var again = App(settings);
        again.CreateClient();
        Assert.Equal("hello", again.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector("test").Unprotect(secret));
    }

    [Theory]
    [InlineData("Certificate", null, "needs")]
    [InlineData("Certificate", "no-such.pfx", "doesn't exist")]
    [InlineData("Vault", null, "not valid")]
    public void Wrong_key_protection_settings_stop_the_app_from_starting(string mode, string? path, string message)
    {
        var settings = new List<(string, string)> { ("StatusRelay:KeyProtection:Mode", mode) };
        if (path is not null) settings.Add(("StatusRelay:KeyProtection:CertificatePath", Path.Combine(_folder, path)));
        var ex = Assert.ThrowsAny<Exception>(() => App([.. settings]).CreateClient());
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void A_wrong_certificate_password_stops_the_app_from_starting()
    {
        var pfx = MakeCertificate("right");
        var ex = Assert.ThrowsAny<Exception>(() => App(
            ("StatusRelay:KeyProtection:Mode", "Certificate"),
            ("StatusRelay:KeyProtection:CertificatePath", pfx),
            ("StatusRelay:KeyProtection:CertificatePassword", "wrong")).CreateClient());
        Assert.Contains("can't be opened", ex.Message);
    }

    [Fact]
    public void Dpapi_protects_the_keys_on_windows_and_is_refused_elsewhere()
    {
        var app = App(("StatusRelay:KeyProtection:Mode", "Dpapi"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("only works on Windows", Assert.ThrowsAny<Exception>(() => app.CreateClient()).Message);
            return;
        }

        app.CreateClient();
        app.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector("test").Protect("hello");
        Assert.Equal(0, KeyProtection.UnprotectedKeys(Path.Combine(_folder, "keys")));
    }

    [Fact]
    public void A_bad_read_only_link_stops_the_app_from_starting()
    {
        var ex = Assert.ThrowsAny<Exception>(() => App(("ReadOnly", "true"), ("ReadOnlyLink", "javascript:alert(1)")).CreateClient());
        Assert.Contains("ReadOnlyLink", ex.Message);
    }

    [Theory]
    [InlineData("/api/dashboard")]
    [InlineData("/api/sources")]
    [InlineData("/api/events")]
    [InlineData("/api/channels")]
    public async Task Local_mode_keeps_all_data_behind_sign_in(string path)
    {
        var client = App(LocalUsers).CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task The_page_itself_health_and_me_stay_reachable_for_the_sign_in_form()
    {
        var client = App(LocalUsers).CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.False((await Me(client)).GetProperty("canView").GetBoolean());
    }

    [Fact]
    public async Task Admin_actions_refuse_anyone_who_is_not_signed_in()
    {
        var client = App(LocalUsers).CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await AdminAction(client)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/detect", new { url = "https://example.com" })).StatusCode);
    }

    [Fact]
    public async Task A_viewer_can_view_but_not_administer()
    {
        var client = App(LocalUsers).CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await Login(client, "viewer")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminAction(client)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/channels")).StatusCode);
        Assert.Equal("viewer", (await Me(client)).GetProperty("user").GetString());
    }

    [Fact]
    public async Task An_admin_can_do_everything_until_signing_out()
    {
        var client = App(LocalUsers).CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await Login(client, "ADMIN")).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await AdminAction(client)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/channels")).StatusCode);

        await client.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/dashboard")).StatusCode);
    }

    [Theory]
    [InlineData("admin", "wrong")]
    [InlineData("nobody", "correct horse")]
    [InlineData("", "")]
    public async Task Bad_credentials_are_refused(string user, string password)
    {
        var client = App(LocalUsers).CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(client, user, password)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/dashboard")).StatusCode);
    }

    [Fact]
    public async Task Repeated_login_attempts_are_limited()
    {
        var client = App(LocalUsers).CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++) codes.Add((await Login(client, "admin", "guess" + i)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, codes[0]);
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[^1]);
    }

    [Fact]
    public async Task Sign_in_cookie_cannot_be_read_by_scripts_or_sent_cross_site()
    {
        var client = App(LocalUsers).CreateClient();
        var cookie = (await Login(client, "admin")).Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=lax", cookie);
    }

    private async Task<string> CookieFrom(string user, params (string, string)[] settings)
    {
        var response = await Login(App(settings).CreateClient(), user);
        return response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private async Task<HttpStatusCode> DashboardWith(string cookie, params (string, string)[] settings)
    {
        var client = App(settings).CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard");
        request.Headers.Add("Cookie", cookie);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task A_session_survives_a_restart_with_the_same_settings()
    {
        var cookie = await CookieFrom("admin", LocalUsers);
        Assert.Equal(HttpStatusCode.OK, await DashboardWith(cookie, LocalUsers));
    }

    [Fact]
    public async Task Removing_a_user_ends_their_session()
    {
        var cookie = await CookieFrom("viewer", LocalUsers);
        Assert.Equal(HttpStatusCode.Unauthorized, await DashboardWith(cookie,
            ("Mode", "Local"), ("Users:0:Username", "admin"), ("Users:0:PasswordHash", Hash), ("Users:0:Role", "Admin")));
    }

    [Fact]
    public async Task Changing_a_role_ends_the_session_so_old_rights_do_not_linger()
    {
        var cookie = await CookieFrom("admin", LocalUsers);
        Assert.Equal(HttpStatusCode.Unauthorized, await DashboardWith(cookie,
            ("Mode", "Local"), ("Users:0:Username", "admin"), ("Users:0:PasswordHash", Hash), ("Users:0:Role", "Viewer")));
    }

    [Fact]
    public async Task A_session_from_another_sign_in_mode_is_not_accepted()
    {
        var cookie = await CookieFrom("admin", LocalUsers);
        Assert.Equal(HttpStatusCode.Unauthorized, await DashboardWith(cookie,
            ("Mode", "Oidc"), ("Oidc:Authority", "https://idp.example"), ("Oidc:ClientId", "x")));
    }

    [Fact]
    public async Task Anonymous_viewing_still_protects_admin_actions()
    {
        var client = App([.. LocalUsers, ("AnonymousViewer", "true")]).CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AdminAction(client)).StatusCode);
    }

    [Fact]
    public async Task Proxy_header_from_an_untrusted_address_is_ignored()
    {
        var client = App(("Mode", "ProxyHeader"), ("TrustedProxies:0", "10.9.9.9"), ("Proxy:AdminUsers:0", "root")).CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-User", "root");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AdminAction(client)).StatusCode);
    }

    [Theory]
    [InlineData("10.9.9.9", true)]
    [InlineData("::ffff:10.9.9.9", true)]
    [InlineData("10.9.9.8", false)]
    [InlineData(null, false)]
    public void Only_listed_proxy_addresses_are_trusted(string? address, bool trusted)
    {
        var auth = new AuthOptions { TrustedProxies = ["10.9.9.9"] };
        Assert.Equal(trusted, StatusRelayAuth.IsTrustedProxy(auth, address is null ? null : IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("Everyone")]    // an unknown mode must not fall back to an open dashboard
    [InlineData("Local")]       // no users
    [InlineData("Oidc")]        // no authority
    [InlineData("ProxyHeader")] // no trusted proxies
    public void Wrong_sign_in_settings_stop_the_app_from_starting(string mode)
    {
        var ex = Assert.ThrowsAny<Exception>(() => App(("Mode", mode)).CreateClient());
        Assert.Contains(mode == "Everyone" ? "not valid" : "needs", ex.Message);
    }

    [Fact]
    public async Task Windows_mode_asks_for_sign_in_on_data_and_never_falls_back_to_open()
    {
        // A real web server: Windows sign-in works per connection, which the in-memory test server doesn't have.
        var app = App(("Mode", "Windows")).WithWebHostBuilder(b => b.UseUrls("http://127.0.0.1:0"));
        _factories.Add(app);
        app.UseKestrel();
        var client = app.CreateClient();

        foreach (var path in new[] { "/api/dashboard", "/api/me", "/api/channels" })
        {
            var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains("Negotiate", response.Headers.WwwAuthenticate.ToString());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
    }

    [Theory]
    [InlineData("CONTOSO\\alice", true)]
    [InlineData("contoso\\ALICE", true)]
    [InlineData("CONTOSO\\bob", false)]
    public async Task Windows_users_are_viewers_unless_listed(string name, bool admin)
    {
        var auth = new AuthOptions { Windows = { AdminUsers = ["CONTOSO\\alice"] } };
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "Negotiate"));

        var result = await new WindowsRoleClaims(auth).TransformAsync(user);

        Assert.Equal(admin, result.HasClaim(ClaimTypes.Role, AuthRoles.Admin));
        Assert.Equal(!admin, result.HasClaim(ClaimTypes.Role, AuthRoles.Viewer));
    }

    [Fact]
    public void A_user_with_an_unknown_role_stops_the_app_from_starting()
    {
        var auth = new AuthOptions { Mode = "Local", Users = [new LocalUser { Username = "a", PasswordHash = Hash, Role = "Owner" }] };
        Assert.Throws<InvalidOperationException>(() => StatusRelayAuth.Validate(auth));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/app.js")]
    [InlineData("/health")]
    [InlineData("/api/dashboard")] // refused: the headers are there on errors too
    public async Task Every_response_carries_the_browser_protections(string path)
    {
        var response = await App(LocalUsers).CreateClient().GetAsync(path);

        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("frame-ancestors 'none'", SecurityHeaders.ContentSecurityPolicy);
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Theory]
    [InlineData("https://status.example.com", true)]
    [InlineData("http://status.example.com", false)]
    [InlineData(null, false)]
    public async Task The_sign_in_cookie_is_marked_secure_when_the_public_address_is_https(string? publicUrl, bool secure)
    {
        var app = App(LocalUsers).WithWebHostBuilder(b => { if (publicUrl is not null) b.UseSetting("StatusRelay:PublicUrl", publicUrl); });
        _factories.Add(app);
        // The test client talks plain http, as the app does behind a proxy that handles TLS.
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await Login(client, "admin");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("StatusRelay.Auth="));
        Assert.Equal(secure, cookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        foreach (var factory in _factories) factory.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
