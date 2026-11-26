using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;

namespace StatusRelay.Web;

/// <summary>Sign-in settings, from "StatusRelay:Auth". Read once at startup, so changes need a restart.</summary>
public sealed class AuthOptions
{
    public const string SectionName = "StatusRelay:Auth";

    /// <summary>None, Local, Oidc, ProxyHeader or Windows.</summary>
    public string Mode { get; set; } = AuthModes.None;

    /// <summary>Let anyone view the dashboard while admin actions still need sign-in.</summary>
    public bool AnonymousViewer { get; set; }

    /// <summary>Allows admin actions when sent in the X-Admin-Key header, in any mode. Accepts env: and file:.</summary>
    public string? AdminKey { get; set; }

    /// <summary>
    /// A look-only copy, such as a public demo: nobody can change anything, not even with sign-in or the admin key.
    /// The page hides the settings and explains what a full install adds.
    /// </summary>
    public bool ReadOnly { get; set; }

    /// <summary>Where the read-only page points people to find out more, such as the project's repository.</summary>
    public string? ReadOnlyLink { get; set; }

    /// <summary>
    /// Lets visitors of a read-only copy download its providers and advisory settings as a config file, to start their
    /// own copy with. Off by default, because it shows each source's address; nothing secret is included.
    /// </summary>
    public bool ReadOnlyDownload { get; set; }

    /// <summary>Addresses of reverse proxies whose forwarded headers are believed. Nothing else can set them.</summary>
    public List<string> TrustedProxies { get; set; } = [];

    public List<LocalUser> Users { get; set; } = [];
    public OidcOptions Oidc { get; set; } = new();
    public ProxyOptions Proxy { get; set; } = new();
    public WindowsAuthOptions Windows { get; set; } = new();
}

public static class AuthModes
{
    public const string None = "None";
    public const string Local = "Local";
    public const string Oidc = "Oidc";
    public const string ProxyHeader = "ProxyHeader";
    public const string Windows = "Windows";
}

/// <summary>A local account. Create the hash with: StatusRelay.Web hash-password</summary>
public sealed class LocalUser
{
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";

    /// <summary>Viewer or Admin.</summary>
    public string Role { get; set; } = AuthRoles.Viewer;
}

public sealed class OidcOptions
{
    public string Authority { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string? ClientSecret { get; set; }
    public List<string> Scopes { get; set; } = ["openid", "profile", "email"];

    /// <summary>Claim holding the name to show.</summary>
    public string NameClaim { get; set; } = "preferred_username";

    /// <summary>Claim holding roles or groups, and the values in it that make someone an admin.</summary>
    public string RoleClaim { get; set; } = "roles";
    public List<string> AdminRoles { get; set; } = [];

    /// <summary>User names that are admins whatever their roles.</summary>
    public List<string> AdminUsers { get; set; } = [];

    /// <summary>Only turn this off for a local test identity provider.</summary>
    public bool RequireHttps { get; set; } = true;
}

public sealed class ProxyOptions
{
    public string UserHeader { get; set; } = "X-Forwarded-User";
    public string? RolesHeader { get; set; }
    public List<string> AdminRoles { get; set; } = [];
    public List<string> AdminUsers { get; set; } = [];
}

/// <summary>Windows sign-in for intranets: everyone who signs in is a viewer unless listed here.</summary>
public sealed class WindowsAuthOptions
{
    /// <summary>User names as Windows gives them, for example CONTOSO\\alice.</summary>
    public List<string> AdminUsers { get; set; } = [];

    /// <summary>Windows groups, for example CONTOSO\\StatusRelay Admins.</summary>
    public List<string> AdminGroups { get; set; } = [];
}

/// <summary>Gives a Windows user their role when they sign in, since Windows knows nothing about StatusRelay's roles.</summary>
public sealed class WindowsRoleClaims(AuthOptions auth) : IClaimsTransformation
{
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } || principal.HasClaim(c => c.Type == ClaimTypes.Role && c.Value is AuthRoles.Admin or AuthRoles.Viewer))
            return Task.FromResult(principal);

        var isAdmin = auth.Windows.AdminUsers.Contains(principal.Identity.Name ?? "", StringComparer.OrdinalIgnoreCase)
            || auth.Windows.AdminGroups.Any(principal.IsInRole);
        var extra = new ClaimsIdentity([new Claim(ClaimTypes.Role, isAdmin ? AuthRoles.Admin : AuthRoles.Viewer)]);
        var copy = new ClaimsPrincipal(principal.Identities.Append(extra));
        return Task.FromResult(copy);
    }
}

public static class AuthRoles
{
    public const string Viewer = "Viewer";
    public const string Admin = "Admin";
}

public static class AuthPolicies
{
    public const string View = "View";
    public const string Admin = "Admin";
}

public static class StatusRelayAuth
{
    public const string AdminKeyHeader = "X-Admin-Key";
    public const string LoginRateLimit = "login";
    public const string WebhookRateLimit = "webhook";
    private const string ProxyScheme = "ProxyHeader";
    private const string RemoteAddressItem = "StatusRelay.RemoteAddress";
    private const string ModeClaim = "statusrelay:mode";

    /// <summary>Always secure when the dashboard's public address is https; otherwise it follows each request.</summary>
    internal static CookieSecurePolicy CookiePolicy(string? publicUrl) =>
        Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;

    /// <summary>
    /// Sets up sign-in. A mistake in these settings stops the app from starting: carrying on could
    /// leave a dashboard open that was meant to be private.
    /// </summary>
    public static AuthOptions AddStatusRelayAuth(this WebApplicationBuilder builder)
    {
        var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        Validate(auth);
        builder.Services.AddSingleton(auth);

        // A read-only copy is meant to be public, so it sends nothing, holds no credentials and takes
        // nothing in, whatever the config file or a saved settings entry says. This runs after the saved
        // entries are added, and again on every reload.
        if (auth.ReadOnly)
            builder.Services.PostConfigure<StatusRelayOptions>(options =>
            {
                options.Channels.Clear();
                options.Connections.Clear();
                options.Sources.RemoveAll(s =>
                    string.Equals(s.Type, SourceTypes.Inbound, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s.Type, SourceTypes.Email, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(s.Connection));
            });

        // Sign-in cookies stay valid across restarts because the keys live with the data.
        var dataPath = builder.Configuration["StatusRelay:DataPath"] ?? "data";
        var keys = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, dataPath, "keys"));
        var protection = builder.Services.AddDataProtection().SetApplicationName("StatusRelay").PersistKeysToFileSystem(new DirectoryInfo(keys));
        builder.Services.AddSingleton(new KeyProtectionNotes(KeyProtection.Apply(protection, builder.Configuration, keys)));

        var isProxy = IsMode(auth, AuthModes.ProxyHeader);
        var isWindows = IsMode(auth, AuthModes.Windows);
        var authentication = builder.Services.AddAuthentication(options =>
        {
            options.DefaultScheme = isProxy ? ProxyScheme
                : isWindows ? NegotiateDefaults.AuthenticationScheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
        });

        authentication.AddCookie(options =>
        {
            options.Cookie.Name = "StatusRelay.Auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            // Behind a proxy that ends TLS, requests reach the app as plain http, so "same as request" would leave the
            // cookie unmarked. When the public address is https, the cookie is always marked Secure.
            options.Cookie.SecurePolicy = CookiePolicy(builder.Configuration["StatusRelay:PublicUrl"]);
            options.ExpireTimeSpan = TimeSpan.FromHours(12);
            options.SlidingExpiration = true;
            // The API answers with a status; the dashboard shows the sign-in form itself.
            options.Events.OnValidatePrincipal = async context =>
            {
                if (!IsSessionStillValid(auth, context.Principal))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            };
            options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });

        if (isProxy)
            authentication.AddScheme<AuthenticationSchemeOptions, ProxyHeaderHandler>(ProxyScheme, null);

        if (IsMode(auth, AuthModes.Oidc))
            AddOidc(authentication, auth.Oidc);

        if (isWindows)
        {
            authentication.AddNegotiate();
            builder.Services.AddSingleton<IClaimsTransformation, WindowsRoleClaims>();
        }

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.View, policy => policy.RequireAssertion(context => CanView(auth, context.User, context.Resource as HttpContext)))
            .AddPolicy(AuthPolicies.Admin, policy => policy.RequireAssertion(context => CanAdmin(auth, context.User, context.Resource as HttpContext)));

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(LoginRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
            options.AddPolicy(WebhookRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
        });

        if (auth.TrustedProxies.Count > 0)
        {
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
                foreach (var proxy in auth.TrustedProxies) options.KnownProxies.Add(IPAddress.Parse(proxy));
            });
        }
        return auth;
    }

    public static void UseStatusRelayAuth(this WebApplication app, AuthOptions auth)
    {
        // Forwarded headers replace the remote address, and the proxy check needs the real one.
        app.Use((context, next) =>
        {
            context.Items[RemoteAddressItem] = context.Connection.RemoteIpAddress;
            return next();
        });
        if (auth.TrustedProxies.Count > 0) app.UseForwardedHeaders();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
    }

    public static void MapStatusRelayAuth(this WebApplication app, AuthOptions auth)
    {
        // What the dashboard needs to decide what to show. Always reachable, and reveals nothing else.
        var me = app.MapGet("/api/me", (HttpContext context) => new
        {
            Mode = auth.Mode,
            Authenticated = context.User.Identity?.IsAuthenticated == true,
            User = context.User.Identity?.Name,
            CanView = CanView(auth, context.User, context),
            CanAdmin = CanAdmin(auth, context.User, context),
            AdminKeyAccepted = !string.IsNullOrEmpty(auth.AdminKey) && !auth.ReadOnly,
            ReadOnly = auth.ReadOnly,
            ReadOnlyLink = auth.ReadOnly ? auth.ReadOnlyLink : null,
            SetupDownload = auth.ReadOnly && auth.ReadOnlyDownload,
        });

        // Windows sign-in only happens in answer to a 401, so this is what makes the browser sign in.
        if (IsMode(auth, AuthModes.Windows) && !auth.AnonymousViewer)
            me.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = NegotiateDefaults.AuthenticationScheme });

        if (IsMode(auth, AuthModes.Local))
        {
            app.MapPost("/auth/login", async (LoginRequest request, HttpContext context) =>
            {
                var user = FindLocalUser(auth, request.Username ?? "", request.Password ?? "");
                if (user is null) return Results.Unauthorized();

                var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user.Username), new Claim(ClaimTypes.Role, user.Role), new Claim(ModeClaim, AuthModes.Local)], CookieAuthenticationDefaults.AuthenticationScheme);
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
                return Results.NoContent();
            }).RequireRateLimiting(LoginRateLimit);
        }

        if (IsMode(auth, AuthModes.Windows))
        {
            app.MapGet("/auth/login", (HttpContext context) => context.User.Identity?.IsAuthenticated == true
                ? Results.Redirect("/")
                : Results.Challenge(null, [NegotiateDefaults.AuthenticationScheme]));
        }

        if (IsMode(auth, AuthModes.Oidc))
        {
            app.MapGet("/auth/login", () => Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [OpenIdConnectDefaults.AuthenticationScheme]));
        }

        app.MapPost("/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });
    }

    /// <summary>Creates a hash for a local account. Reads the password from standard input, so it stays out of the command line and shell history.</summary>
    public static string HashPassword(string password) => new PasswordHasher<string>().HashPassword("", password);

    /// <summary>
    /// A cookie outlives the settings that issued it, so it is checked on every request: a session from
    /// another sign-in mode ends, and so does a local account's once it is removed or its role changes.
    /// </summary>
    internal static bool IsSessionStillValid(AuthOptions auth, ClaimsPrincipal? principal)
    {
        var mode = principal?.FindFirst(ModeClaim)?.Value;
        if (mode is null || !IsMode(auth, mode)) return false;
        if (!IsMode(auth, AuthModes.Local)) return true;

        var name = principal!.FindFirst(ClaimTypes.Name)?.Value;
        var user = auth.Users.FirstOrDefault(u => string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase));
        return user is not null && principal.HasClaim(ClaimTypes.Role, user.Role);
    }

    /// <summary>Runs the full check for an unknown name too, so response time doesn't reveal which names exist.</summary>
    internal static LocalUser? FindLocalUser(AuthOptions auth, string username, string password)
    {
        var hasher = new PasswordHasher<string>();
        var user = auth.Users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        var result = hasher.VerifyHashedPassword("", user?.PasswordHash ?? DummyHash.Value, password);
        return user is not null && result != PasswordVerificationResult.Failed ? user : null;
    }

    private static readonly Lazy<string> DummyHash = new(() => HashPassword(Guid.NewGuid().ToString()));

    internal static void Validate(AuthOptions auth)
    {
        if (!new[] { AuthModes.None, AuthModes.Local, AuthModes.Oidc, AuthModes.ProxyHeader, AuthModes.Windows }.Any(m => IsMode(auth, m)))
            throw new InvalidOperationException($"StatusRelay:Auth:Mode '{auth.Mode}' is not valid. Use None, Local, Oidc, ProxyHeader or Windows.");

        if (!string.IsNullOrEmpty(auth.ReadOnlyLink)
            && !(Uri.TryCreate(auth.ReadOnlyLink, UriKind.Absolute, out var link) && (link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("StatusRelay:Auth:ReadOnlyLink needs a full http or https address.");

        if (IsMode(auth, AuthModes.Local))
        {
            if (auth.Users.Count == 0)
                throw new InvalidOperationException("Auth mode Local needs at least one user in StatusRelay:Auth:Users.");
            foreach (var user in auth.Users)
            {
                if (string.IsNullOrWhiteSpace(user.Username) || string.IsNullOrWhiteSpace(user.PasswordHash))
                    throw new InvalidOperationException("Every local user needs a Username and a PasswordHash. Create the hash with the hash-password command.");
                if (!string.Equals(user.Role, AuthRoles.Viewer, StringComparison.OrdinalIgnoreCase) && !string.Equals(user.Role, AuthRoles.Admin, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"User '{user.Username}' has role '{user.Role}'. Use Viewer or Admin.");
            }
        }

        if (IsMode(auth, AuthModes.Oidc) && (string.IsNullOrWhiteSpace(auth.Oidc.Authority) || string.IsNullOrWhiteSpace(auth.Oidc.ClientId)))
            throw new InvalidOperationException("Auth mode Oidc needs an Authority and a ClientId in StatusRelay:Auth:Oidc.");

        if (IsMode(auth, AuthModes.ProxyHeader) && auth.TrustedProxies.Count == 0)
            throw new InvalidOperationException("Auth mode ProxyHeader needs StatusRelay:Auth:TrustedProxies. Without it anyone could claim to be any user.");

        foreach (var proxy in auth.TrustedProxies)
        {
            if (!IPAddress.TryParse(proxy, out _))
                throw new InvalidOperationException($"TrustedProxies entry '{proxy}' is not an IP address.");
        }

        if (!string.IsNullOrEmpty(auth.AdminKey)) SecretValue.Resolve(auth.AdminKey);
    }

    internal static bool IsMode(AuthOptions auth, string mode) => string.Equals(auth.Mode, mode, StringComparison.OrdinalIgnoreCase);

    internal static bool CanView(AuthOptions auth, ClaimsPrincipal user, HttpContext? context) =>
        IsMode(auth, AuthModes.None) || auth.AnonymousViewer || user.Identity?.IsAuthenticated == true || HasValidAdminKey(auth, context);

    /// <summary>With no sign-in and no admin key, everything is open: that is the "trusted internal network" setup.</summary>
    internal static bool CanAdmin(AuthOptions auth, ClaimsPrincipal user, HttpContext? context)
    {
        // Every admin route and the page's admin controls go through here, so this one line closes them all.
        if (auth.ReadOnly) return false;
        if (HasValidAdminKey(auth, context)) return true;
        if (IsMode(auth, AuthModes.None)) return string.IsNullOrEmpty(auth.AdminKey);
        return user.Identity?.IsAuthenticated == true && user.HasClaim(ClaimTypes.Role, AuthRoles.Admin);
    }

    private static bool HasValidAdminKey(AuthOptions auth, HttpContext? context)
    {
        if (string.IsNullOrEmpty(auth.AdminKey) || context is null) return false;
        if (!context.Request.Headers.TryGetValue(AdminKeyHeader, out var sent)) return false;
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(sent.ToString())),
            SHA256.HashData(Encoding.UTF8.GetBytes(SecretValue.Resolve(auth.AdminKey))));
    }

    internal static IPAddress? RemoteAddress(HttpContext context) =>
        context.Items.TryGetValue(RemoteAddressItem, out var value) ? value as IPAddress : context.Connection.RemoteIpAddress;

    internal static bool IsTrustedProxy(AuthOptions auth, IPAddress? address)
    {
        if (address is null) return false;
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return auth.TrustedProxies.Any(p => IPAddress.TryParse(p, out var trusted) && trusted.Equals(plain));
    }

    private static void AddOidc(AuthenticationBuilder authentication, OidcOptions oidc)
    {
        authentication.AddOpenIdConnect(options =>
        {
            options.Authority = oidc.Authority;
            options.ClientId = oidc.ClientId;
            options.ClientSecret = string.IsNullOrEmpty(oidc.ClientSecret) ? null : SecretValue.Resolve(oidc.ClientSecret);
            options.RequireHttpsMetadata = oidc.RequireHttps;
            options.ResponseType = "code";
            options.UsePkce = true;
            // The reply comes back as a normal redirect, so sign-in also works with Lax cookies and behind plain proxies.
            options.ResponseMode = "query";
            options.NonceCookie.SameSite = SameSiteMode.Lax;
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.SaveTokens = false;
            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.TokenValidationParameters.NameClaimType = oidc.NameClaim;
            options.Scope.Clear();
            foreach (var scope in oidc.Scopes) options.Scope.Add(scope);

            options.Events.OnTokenValidated = context =>
            {
                if (context.Principal?.Identity is ClaimsIdentity identity)
                {
                    var name = identity.FindFirst(oidc.NameClaim)?.Value;
                    var isAdmin = oidc.AdminUsers.Contains(name ?? "", StringComparer.OrdinalIgnoreCase)
                        || identity.FindAll(oidc.RoleClaim).Any(c => oidc.AdminRoles.Contains(c.Value, StringComparer.OrdinalIgnoreCase));
                    identity.AddClaim(new Claim(ClaimTypes.Role, isAdmin ? AuthRoles.Admin : AuthRoles.Viewer));
                    identity.AddClaim(new Claim(ModeClaim, AuthModes.Oidc));
                }
                return Task.CompletedTask;
            };
        });
    }
}

public sealed record LoginRequest(string? Username, string? Password);

/// <summary>Trusts a user name set by a reverse proxy such as oauth2-proxy or Authelia, but only when the request really came from that proxy.</summary>
public sealed class ProxyHeaderHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AuthOptions auth) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!StatusRelayAuth.IsTrustedProxy(auth, StatusRelayAuth.RemoteAddress(Context)))
            return Task.FromResult(AuthenticateResult.NoResult());

        var name = Request.Headers[auth.Proxy.UserHeader].ToString().Trim();
        if (name.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());

        var roles = auth.Proxy.RolesHeader is null
            ? []
            : Request.Headers[auth.Proxy.RolesHeader].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var isAdmin = auth.Proxy.AdminUsers.Contains(name, StringComparer.OrdinalIgnoreCase)
            || roles.Any(r => auth.Proxy.AdminRoles.Contains(r, StringComparer.OrdinalIgnoreCase));

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, isAdmin ? AuthRoles.Admin : AuthRoles.Viewer)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
