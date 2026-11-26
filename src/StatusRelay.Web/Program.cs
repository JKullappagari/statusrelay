using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using StatusRelay.Core;
using StatusRelay.Core.Advisories;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;
using StatusRelay.Web;

if (args is ["hash-password", ..])
{
    Console.Error.WriteLine("Type the password, then press Enter:");
    var password = Console.ReadLine();
    if (string.IsNullOrEmpty(password)) return 1;
    Console.WriteLine(StatusRelayAuth.HashPassword(password));
    return 0;
}

var builder = WebApplication.CreateBuilder(args);

// Sources can live in a separate file so a deployment can keep them in version control.
// Default location: ./config/statusrelay.json (in Docker: /app/config/statusrelay.json, mount a volume there).
var configFile = Path.GetFullPath(Path.Combine(
    builder.Environment.ContentRootPath,
    builder.Configuration["StatusRelay:ConfigFile"] ?? Path.Combine("config", "statusrelay.json")));
builder.Configuration.AddJsonFile(configFile, optional: true, reloadOnChange: true);

// The same settings as YAML, for keeping a deployment's setup in version control. Beats the JSON file where both set a value.
var yamlFile = Path.GetFullPath(Path.Combine(
    builder.Environment.ContentRootPath,
    builder.Configuration["StatusRelay:YamlFile"] ?? Path.Combine("config", "statusrelay.yaml")));
builder.Configuration.AddYamlFile(yamlFile, optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();

builder.Services.AddStatusRelay(builder.Configuration, builder.Environment.ContentRootPath);
var pluginNotes = PluginLoader.LoadInto(builder.Services, Path.GetFullPath(Path.Combine(
    builder.Environment.ContentRootPath,
    builder.Configuration["StatusRelay:PluginsPath"] ?? "plugins")));
var auth = builder.AddStatusRelayAuth();
builder.Services.AddHealthChecks().AddCheck<PollerHealthCheck>("poller");
builder.Services.AddSingleton<DashboardCache>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var app = builder.Build();

foreach (var note in pluginNotes) app.Logger.LogInformation("{Note}", note);
var keyNotes = app.Services.GetRequiredService<KeyProtectionNotes>().Notes;
for (var i = 0; i < keyNotes.Count; i++)
{
    if (i == 0) app.Logger.LogInformation("{Note}", keyNotes[i]);
    else app.Logger.LogWarning("{Note}", keyNotes[i]);
}

// Browser protections on every response. The page uses only its own scripts, styles and images, with no inline
// code, so it can forbid everything else; frame-ancestors stops other sites showing it in a frame.
app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.ContentSecurityPolicy = SecurityHeaders.ContentSecurityPolicy;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    return next();
});

app.UseStatusRelayAuth(auth);

app.UseDefaultFiles();
// Revalidate on every load, or browsers keep running an old app.js after an upgrade.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
});
app.MapHealthChecks("/health");
app.MapStatusRelayAuth(auth);
app.MapMetrics();

var api = app.MapGroup("/api").RequireAuthorization(AuthPolicies.View);

// Everything the dashboard needs in one call.
api.MapGet("/dashboard", (IStatusStore store, IOptionsMonitor<StatusRelayOptions> options, PollingService poller, TimeProvider clock, DashboardCache cache) =>
    cache.Get(store.WriteCount, options.CurrentValue, () => Dashboard(store, options.CurrentValue, poller, clock)));

static object Dashboard(IStatusStore store, StatusRelayOptions options, PollingService poller, TimeProvider clock)
{
    var states = store.GetSources().ToDictionary(s => s.SourceId, StringComparer.OrdinalIgnoreCase);
    var sources = poller.EnabledSources(options)
        .Select(def => SourceView.From(def, states.GetValueOrDefault(def.EffectiveId)))
        .OrderByDescending(s => s.Health)
        .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    // Incidents first (worst and most recently updated on top), then maintenance under way,
    // then upcoming maintenance with the soonest first.
    var all = sources.SelectMany(s => s.Incidents.Select(i => new IncidentView(s.Id, s.Name, i))).ToList();
    var upcoming = all.Where(i => i.Incident.State == IncidentState.MaintenanceScheduled).ToList();
    var incidents = all.Except(upcoming)
        .OrderBy(i => i.Incident.IsMaintenance ? 1 : 0)
        .ThenByDescending(i => i.Incident.Impact)
        .ThenByDescending(i => i.Incident.UpdatedAt ?? i.Incident.StartedAt)
        .Concat(upcoming.OrderBy(i => i.Incident.ScheduledFor ?? i.Incident.StartedAt ?? DateTimeOffset.MaxValue))
        .ToList();

    return new
    {
        GeneratedAt = clock.GetUtcNow(),
        Overall = sources.Select(s => s.Health).Where(h => h != ServiceHealth.Unknown).Worst(sources.Count == 0 ? ServiceHealth.Unknown : ServiceHealth.Operational),
        Counts = new
        {
            Sources = sources.Count,
            Affected = sources.Count(s => s.Health > ServiceHealth.Maintenance),
            Maintenance = sources.Count(s => s.Health == ServiceHealth.Maintenance),
            Failing = sources.Count(s => s.IsFailing),
            OpenIncidents = incidents.Count(i => !i.Incident.IsMaintenance),
        },
        Sources = sources,
        Incidents = incidents,
        Events = store.GetEvents(50),
    };
}

api.MapGet("/sources", (IStatusStore store, IOptionsMonitor<StatusRelayOptions> options, PollingService poller) =>
{
    var states = store.GetSources().ToDictionary(s => s.SourceId, StringComparer.OrdinalIgnoreCase);
    return poller.EnabledSources(options.CurrentValue).Select(def => SourceView.From(def, states.GetValueOrDefault(def.EffectiveId)));
});

api.MapGet("/sources/{id}", (string id, IStatusStore store, IOptionsMonitor<StatusRelayOptions> options, PollingService poller) =>
{
    var def = poller.EnabledSources(options.CurrentValue).FirstOrDefault(s => string.Equals(s.EffectiveId, id, StringComparison.OrdinalIgnoreCase));
    return def is null ? Results.NotFound() : Results.Ok(SourceView.From(def, store.GetSource(def.EffectiveId), includeComponents: true));
});

api.MapGet("/events", (IStatusStore store, int? limit, string? source, DateTimeOffset? from, DateTimeOffset? to, ServiceHealth? impact) =>
    store.GetEvents(limit ?? 100, source, from, to, impact));

api.MapGet("/advisories", (IAdvisoryStore store, AdvisoryService service, IOptionsMonitor<StatusRelayOptions> options, string? severity, string? keyword, DateTimeOffset? from, DateTimeOffset? to, bool? exploited, int? limit) => new
{
    options.CurrentValue.Advisories.Enabled,
    Problems = service.Problems,
    Items = store.GetAdvisories(limit ?? 100, severity, keyword, from, to, exploited ?? false),
});

// The strip under the provider list: the top three of the last two days.
api.MapGet("/advisories/top", (IAdvisoryStore store, IOptionsMonitor<StatusRelayOptions> options, TimeProvider clock) =>
{
    var settings = options.CurrentValue.Advisories;
    if (!settings.Enabled) return Results.Ok(new { Enabled = false, Items = Array.Empty<SecurityAdvisory>() });

    var since = clock.GetUtcNow() - AdvisoryRules.TopWindow;
    // Exploited ones may have been published long ago, so they're asked for separately from the recent ones.
    var candidates = store.GetAdvisories(500, exploitedOnly: true)
        .Concat(store.GetAdvisories(500, "Critical", from: since))
        .Concat(settings.IncludeHigh ? store.GetAdvisories(500, "High", from: since) : []);
    return Results.Ok(new { Enabled = true, Items = AdvisoryRules.Top(candidates, since, settings.IncludeHigh) });
});

api.MapGet("/channels", (ChannelRegistry registry, INotificationLog log) =>
    registry.All().Select(c => ChannelView.From(c, registry, log)))
    .RequireAuthorization(AuthPolicies.Admin);

// For keeping the setup in version control. Sign-in settings and secrets are left out.
api.MapAdminApi();

api.MapGet("/config/export", (IOptionsMonitor<StatusRelayOptions> options) =>
    Results.Text(YamlConfig.Export(options.CurrentValue), "text/yaml"))
    .RequireAuthorization(AuthPolicies.Admin);

// A read-only copy can hand out its providers, so a visitor can start their own copy with them. Off unless turned on.
api.MapGet("/setup", (IOptionsMonitor<StatusRelayOptions> options) =>
    auth.ReadOnly && auth.ReadOnlyDownload
        ? Results.File(System.Text.Encoding.UTF8.GetBytes(YamlConfig.ExportShared(options.CurrentValue)), "application/json", "statusrelay.json")
        : Results.NotFound());

// Sends a sample message so a new channel can be checked without waiting for an incident.
api.MapPost("/channels/{id}/test", async (string id, ChannelRegistry registry, NotificationDispatcher dispatcher, CancellationToken ct) =>
{
    if (registry.Find(id) is not { } channel) return Results.NotFound();
    var error = await dispatcher.SendTestAsync(channel, ct);
    return Results.Ok(new { Success = error is null, Error = error });
}).RequireAuthorization(AuthPolicies.Admin);

// Webhooks from providers. They can't sign in, so the token in the address is the credential, and a wrong
// token looks exactly like a source that doesn't exist.
app.MapPost("/hooks/{id}/{token}", async (string id, string token, HttpContext context, PollingService poller, IOptionsMonitor<StatusRelayOptions> options, ILogger<Program> logger, CancellationToken ct) =>
{
    var source = poller.EnabledSources(options.CurrentValue).FirstOrDefault(s =>
        string.Equals(s.Type, SourceTypes.Inbound, StringComparison.OrdinalIgnoreCase)
        && string.Equals(s.EffectiveId, id, StringComparison.OrdinalIgnoreCase));
    if (source?.Setting("token") is not { } expected
        || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(token)), SHA256.HashData(Encoding.UTF8.GetBytes(expected))))
        return Results.NotFound();

    if (context.Request.ContentLength > MaxWebhookBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    using var limited = new MemoryStream();
    var buffer = new byte[16 * 1024];
    int read;
    while ((read = await context.Request.Body.ReadAsync(buffer, ct)) > 0)
    {
        limited.Write(buffer, 0, read);
        if (limited.Length > MaxWebhookBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    try
    {
        using var payload = JsonDocument.Parse(limited.ToArray());
        await poller.ApplyPushAsync(source, previous => InboundWebhook.Apply(previous, payload.RootElement, source), ct);
        return Results.Accepted();
    }
    catch (Exception ex) when (ex is JsonException or SourceFormatException)
    {
        logger.LogWarning("A webhook message for {Source} could not be understood: {Message}", source.Name, ex.Message);
        return Results.BadRequest(new { error = "The message could not be understood." });
    }
}).RequireRateLimiting(StatusRelayAuth.WebhookRateLimit);

// Polls immediately rather than waiting for the next scheduled check.
api.MapPost("/refresh", (PollingService poller, string? source) =>
{
    poller.RequestRefresh(source);
    return Results.Accepted();
}).RequireAuthorization(AuthPolicies.Admin);

// Suggests the source type for a status page URL, so users can paste the page they normally visit.
api.MapPost("/detect", async (DetectRequest request, SourceTypeDetector detector, IOptionsMonitor<StatusRelayOptions> options, CancellationToken ct) =>
{
    if (!options.CurrentValue.AllowSourceDetection)
        return Results.Problem("Source detection is turned off (StatusRelay:AllowSourceDetection).", statusCode: StatusCodes.Status403Forbidden);

    // "status.example.com" is taken to mean https://status.example.com.
    var url = SourceTypeDetector.NormaliseUrl(request.Url);
    var error = await SourceTypeDetector.ValidatePublicUrlAsync(url, ct);
    if (error is not null) return Results.BadRequest(new { error });

    var result = await detector.DetectAsync(url, ct, publicOnly: true);
    return Results.Ok(new
    {
        result.Success,
        result.Type,
        result.Url,
        result.Name,
        result.Settings,
        result.Explanation,
        // Ready to paste into the Sources list of config/statusrelay.json.
        Config = result.Success ? new { Name = result.Name ?? "", Type = result.Type, Url = result.Url, Settings = result.Settings } : null,
        // When the page has several feeds (Microsoft's), each with its own config; the first matches Config.
        Choices = result.Choices.Select(c => new
        {
            c.Name,
            c.Explanation,
            Config = new { c.Name, c.Type, c.Url, c.Settings },
        }),
    });
}).RequireAuthorization(AuthPolicies.Admin);

app.Run();
return 0;

public partial class Program
{
    private const int MaxWebhookBytes = 1024 * 1024;
}

/// <summary>
/// Holds the last /api/dashboard answer, which is the same for every viewer, so a page open on many screens reads
/// the database once rather than once per screen. It is rebuilt when this copy writes to the store or the settings
/// change, and after <see cref="MaxAge"/> at most, which covers writes by another copy sharing the database.
/// </summary>
public sealed class DashboardCache(TimeProvider clock)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private object? _value;
    private long _writes;
    private object? _options;
    private DateTimeOffset _builtAt;

    public object Get(long writeCount, object options, Func<object> build)
    {
        // Built inside the lock, so a burst of viewers after a change causes one rebuild, not one each.
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (_value is null || writeCount < 0 || writeCount != _writes || !ReferenceEquals(options, _options) || now - _builtAt >= MaxAge)
            {
                _value = build();
                (_writes, _options, _builtAt) = (writeCount, options, now);
            }
            return _value;
        }
    }
}

public static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
}

