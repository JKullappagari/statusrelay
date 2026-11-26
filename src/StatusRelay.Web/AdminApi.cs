using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;

namespace StatusRelay.Web;

/// <summary>The admin screen's API. Saved secrets never come back out: they are replaced by <see cref="Mask"/>.</summary>
public static class AdminApi
{
    public const string Mask = "********";

    private static readonly string[] ConnectionKindList =
        [ConnectionKinds.Entra, ConnectionKinds.OAuth2, ConnectionKinds.Bearer, ConnectionKinds.ApiKey, ConnectionKinds.Basic, ConnectionKinds.Imap, ConnectionKinds.Smtp];

    public static void MapAdminApi(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").RequireAuthorization(AuthPolicies.Admin);

        admin.MapGet("/config", (ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options, AuthOptions auth, IEnumerable<ISourceAdapter> adapters, IEnumerable<INotificationChannel> senders) =>
        {
            var saved = managed.Read();
            var current = options.CurrentValue;
            return new
            {
                managed.Problem,
                // Worth saying out loud: with this, anyone who can reach the page can change these settings.
                OpenToEveryone = StatusRelayAuth.IsMode(auth, AuthModes.None) && string.IsNullOrEmpty(auth.AdminKey),
                SourceTypes = adapters.Select(a => a.Type).Order().ToList(),
                ChannelTypes = senders.Select(s => s.Type).Order().ToList(),
                ConnectionKinds = ConnectionKindList,
                Sources = current.Sources.Select(s => new { Managed = saved.Sources.Any(m => SameId(m.EffectiveId, s.EffectiveId)), Item = MaskSource(s) }),
                Channels = current.Channels.Select(c => new { Managed = saved.Channels.Any(m => SameId(m.EffectiveId, c.EffectiveId)), Item = MaskChannel(c) }),
                Connections = current.Connections.Select(c => new { Managed = saved.Connections.Any(m => SameId(m.EffectiveId, c.EffectiveId)), Item = MaskConnection(c) }),
                Advisories = new { Managed = saved.Advisories is not null, Item = MaskAdvisories(current.Advisories) },
            };
        });

        admin.MapPut("/advisories", (AdvisoryOptions item, ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options) =>
            Save(managed, async () =>
            {
                // The key only ever goes to NVD, so keeping the saved one while other settings change is safe.
                if (item.NvdApiKey == Mask) item.NvdApiKey = options.CurrentValue.Advisories.NvdApiKey;
                if (string.IsNullOrWhiteSpace(item.NvdApiKey)) item.NvdApiKey = null;
                ValidateAdvisories(item);
                await managed.UpdateAsync(d => d.Advisories = item);
                return MaskAdvisories(item);
            }));

        admin.MapDelete("/advisories", (ManagedConfig managed) =>
            Save(managed, async () =>
            {
                await managed.UpdateAsync(d => d.Advisories = null);
                return new { };
            }));

        admin.MapPost("/sources", (SourceDefinition item, ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options, IEnumerable<ISourceAdapter> adapters) =>
            Save(managed, async () =>
            {
                item.Id = NewId(item.Id, item.Name, options.CurrentValue.Sources.Select(s => s.EffectiveId));
                ValidateSource(item, options.CurrentValue, adapters);
                KeepSecrets(item.Settings, [], null, null);
                await managed.UpdateAsync(d => d.Sources.Add(item));
                return MaskSource(item);
            }));

        admin.MapPut("/sources/{id}", (string id, SourceDefinition item, ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options, IEnumerable<ISourceAdapter> adapters) =>
            Save(managed, async () =>
            {
                var old = FindManaged(managed.Read().Sources, s => s.EffectiveId, id);
                item.Id = old.EffectiveId;
                KeepSecrets(item.Settings, old.Settings, item.Url, old.Url);
                ValidateSource(item, options.CurrentValue, adapters);
                await managed.UpdateAsync(d => Replace(d.Sources, s => s.EffectiveId, id, item));
                return MaskSource(item);
            }));

        admin.MapDelete("/sources/{id}", (string id, ManagedConfig managed) =>
            Save(managed, async () =>
            {
                FindManaged(managed.Read().Sources, s => s.EffectiveId, id);
                await managed.UpdateAsync(d => d.Sources.RemoveAll(s => SameId(s.EffectiveId, id)));
                return new { Id = id };
            }));

        admin.MapPost("/channels", (ChannelDefinition item, ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options, ChannelRegistry registry) =>
            Save(managed, async () =>
            {
                item.Id = NewId(item.Id, item.Name, options.CurrentValue.Channels.Select(c => c.EffectiveId));
                ValidateChannel(item, registry);
                await managed.UpdateAsync(d => d.Channels.Add(item));
                return MaskChannel(item);
            }));

        admin.MapPut("/channels/{id}", (string id, ChannelDefinition item, ManagedConfig managed, ChannelRegistry registry) =>
            Save(managed, async () =>
            {
                var old = FindManaged(managed.Read().Channels, c => c.EffectiveId, id);
                item.Id = old.EffectiveId;
                // A channel's address is usually a secret itself.
                var keptAddress = item.Url == Mask;
                if (keptAddress) item.Url = old.Url;
                KeepSecrets(item.Settings, old.Settings, item.Url, old.Url);
                ValidateChannel(item, registry);
                await managed.UpdateAsync(d => Replace(d.Channels, c => c.EffectiveId, id, item));
                return MaskChannel(item);
            }));

        admin.MapDelete("/channels/{id}", (string id, ManagedConfig managed) =>
            Save(managed, async () =>
            {
                FindManaged(managed.Read().Channels, c => c.EffectiveId, id);
                await managed.UpdateAsync(d => d.Channels.RemoveAll(c => SameId(c.EffectiveId, id)));
                return new { Id = id };
            }));

        admin.MapPost("/connections", (ConnectionDefinition item, ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options) =>
            Save(managed, async () =>
            {
                item.Id = NewId(item.Id, item.Name, options.CurrentValue.Connections.Select(c => c.EffectiveId));
                ValidateConnection(item);
                KeepSecrets(item.Settings, [], null, null);
                await managed.UpdateAsync(d => d.Connections.Add(item));
                return MaskConnection(item);
            }));

        admin.MapPut("/connections/{id}", (string id, ConnectionDefinition item, ManagedConfig managed) =>
            Save(managed, async () =>
            {
                var old = FindManaged(managed.Read().Connections, c => c.EffectiveId, id);
                item.Id = old.EffectiveId;
                KeepSecrets(item.Settings, old.Settings, null, null);
                ValidateConnection(item);
                await managed.UpdateAsync(d => Replace(d.Connections, c => c.EffectiveId, id, item));
                return MaskConnection(item);
            }));

        admin.MapDelete("/connections/{id}", (string id, ManagedConfig managed, IOptionsMonitor<StatusRelayOptions> options) =>
            Save(managed, async () =>
            {
                FindManaged(managed.Read().Connections, c => c.EffectiveId, id);
                var current = options.CurrentValue;
                var user = current.Sources.Where(s => SameId(s.Connection ?? "", id)).Select(s => s.Name)
                    .Concat(current.Connections.Where(c => c.Settings.TryGetValue("oauthConnection", out var o) && SameId(o, id)).Select(c => c.EffectiveId))
                    .Concat(current.Channels.Where(c => new[] { "oauthConnection", "mailServer" }.Any(k => c.Settings.TryGetValue(k, out var o) && SameId(o, id))).Select(c => c.Name))
                    .FirstOrDefault();
                if (user is not null) throw new AdminException($"'{user}' still uses this connection.");
                await managed.UpdateAsync(d => d.Connections.RemoveAll(c => SameId(c.EffectiveId, id)));
                return new { Id = id };
            }));
    }

    /// <summary>Optional Prometheus metrics. Off by default; a Token, when set, must be sent as a bearer token.</summary>
    public static void MapMetrics(this WebApplication app)
    {
        app.MapGet("/metrics", (HttpContext context, IOptionsMonitor<StatusRelayOptions> options, IStatusStore store, INotificationLog log, ChannelRegistry channels) =>
        {
            var settings = options.CurrentValue.Metrics;
            if (!settings.Enabled) return Results.NotFound();

            if (!string.IsNullOrEmpty(settings.Token))
            {
                var sent = context.Request.Headers.Authorization.ToString();
                var expected = "Bearer " + SecretValue.Resolve(settings.Token);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(sent)), SHA256.HashData(Encoding.UTF8.GetBytes(expected))))
                    return Results.Unauthorized();
            }
            return Results.Text(RenderMetrics(store, log, channels), "text/plain; version=0.0.4");
        }).AllowAnonymous();
    }

    internal static string RenderMetrics(IStatusStore store, INotificationLog log, ChannelRegistry channels)
    {
        var text = new StringBuilder();
        void Metric(string name, string help, IEnumerable<(string Labels, double Value)> values)
        {
            text.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
            text.Append("# TYPE ").Append(name).Append(" gauge\n");
            foreach (var (labels, value) in values)
                text.Append(name).Append('{').Append(labels).Append("} ").Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        var sources = store.GetSources();
        string Source(string id) => $"source=\"{Escape(id)}\"";
        Metric("statusrelay_source_health", "0 unknown, 1 operational, 2 maintenance, 3 degraded, 4 partial outage, 5 major outage.",
            sources.Select(s => (Source(s.SourceId), (double)(s.IsFailing ? 0 : (int)(s.Snapshot?.Overall ?? 0)))));
        Metric("statusrelay_source_failing", "1 when the source can't be read.", sources.Select(s => (Source(s.SourceId), s.IsFailing ? 1d : 0d)));
        Metric("statusrelay_source_last_success_timestamp_seconds", "When the source was last read.",
            sources.Where(s => s.LastSuccessAt is not null).Select(s => (Source(s.SourceId), (double)s.LastSuccessAt!.Value.ToUnixTimeSeconds())));
        Metric("statusrelay_source_open_incidents", "Open incidents, not counting maintenance.",
            sources.Select(s => (Source(s.SourceId), (double)(s.Snapshot?.Incidents.Count(i => !i.IsMaintenance) ?? 0))));

        var summaries = channels.All().Select(c => (Id: c.EffectiveId, Summary: log.GetSummary(c.EffectiveId))).ToList();
        Metric("statusrelay_channel_pending", "Messages waiting to be sent.", summaries.Select(c => ($"channel=\"{Escape(c.Id)}\"", (double)c.Summary.Pending)));
        Metric("statusrelay_channel_failed", "Messages given up on.", summaries.Select(c => ($"channel=\"{Escape(c.Id)}\"", (double)c.Summary.Failed)));
        return text.ToString();
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    private sealed class AdminException(string message, int status = StatusCodes.Status400BadRequest) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private static async Task<IResult> Save<T>(ManagedConfig managed, Func<Task<T>> save)
    {
        try
        {
            return Results.Ok(await save());
        }
        catch (AdminException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
        }
        catch (InvalidOperationException ex)
        {
            // A secret reference that can't be read, or a damaged settings file.
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string NewId(string? id, string name, IEnumerable<string> taken)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new AdminException("A name is required.");
        var effective = string.IsNullOrWhiteSpace(id) ? Slug.From(name) : Slug.From(id);
        if (taken.Any(t => SameId(t, effective))) throw new AdminException($"Something called '{effective}' already exists.", StatusCodes.Status409Conflict);
        return effective;
    }

    private static T FindManaged<T>(IEnumerable<T> items, Func<T, string> id, string wanted) =>
        items.FirstOrDefault(i => SameId(id(i), wanted)) is { } found
            ? found
            : throw new AdminException("This isn't one you can change here. Entries from a config file are edited in that file.", StatusCodes.Status404NotFound);

    private static void Replace<T>(List<T> items, Func<T, string> id, string wanted, T item)
    {
        var index = items.FindIndex(i => SameId(id(i), wanted));
        if (index >= 0) items[index] = item;
    }

    /// <summary>
    /// Turns <see cref="Mask"/> back into the saved value. If anything else changed at the same time, the secret
    /// must be typed again: otherwise someone could point a channel at their own server and have it sent there.
    /// </summary>
    private static void KeepSecrets(Dictionary<string, string> settings, Dictionary<string, string> old, string? url, string? oldUrl)
    {
        var masked = settings.Where(s => s.Value == Mask).Select(s => s.Key).ToList();
        if (masked.Count == 0) return;

        var oldLookup = new Dictionary<string, string>(old, StringComparer.OrdinalIgnoreCase);
        var changed = url != oldUrl
            || settings.Where(s => s.Value != Mask && !YamlConfig.LooksSecret(s.Key)).Any(s => !oldLookup.TryGetValue(s.Key, out var v) || v != s.Value)
            || oldLookup.Where(s => !YamlConfig.LooksSecret(s.Key)).Any(s => !settings.ContainsKey(s.Key));
        if (changed) throw new AdminException("You changed where this connects to, so type the saved secrets again.");

        foreach (var key in masked)
        {
            if (!oldLookup.TryGetValue(key, out var saved)) throw new AdminException($"Enter a value for '{key}'.");
            settings[key] = saved;
        }
    }

    private static void ValidateSource(SourceDefinition item, StatusRelayOptions current, IEnumerable<ISourceAdapter> adapters)
    {
        if (string.IsNullOrWhiteSpace(item.Name)) throw new AdminException("A name is required.");
        var type = item.Type?.Trim() ?? "";
        var known = adapters.Select(a => a.Type).Append(SourceTypes.Auto).Append(SourceTypes.Inbound);
        if (!known.Contains(type, StringComparer.OrdinalIgnoreCase)) throw new AdminException($"'{type}' is not a provider type.");
        if (MessageRenderer.SafeUrl(item.Url) is null) throw new AdminException("The address must be a full http or https address.");
        if (string.Equals(type, SourceTypes.Inbound, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(item.Settings.GetValueOrDefault("token")))
            throw new AdminException("A webhook provider needs a 'token' setting.");
        if (!string.IsNullOrWhiteSpace(item.Connection) && !current.Connections.Any(c => SameId(c.EffectiveId, item.Connection)))
            throw new AdminException($"There is no connection called '{item.Connection}'.");
    }

    private static void ValidateChannel(ChannelDefinition item, ChannelRegistry registry)
    {
        if (string.IsNullOrWhiteSpace(item.Name)) throw new AdminException("A name is required.");
        if (item.Url == Mask || item.Settings.ContainsValue(Mask)) throw new AdminException("Enter a value for every secret.");
        item.Settings = new(item.Settings, StringComparer.OrdinalIgnoreCase);
        if (registry.FindProblem(item) is { } problem) throw new AdminException(problem);
    }

    private static void ValidateConnection(ConnectionDefinition item)
    {
        if (string.IsNullOrWhiteSpace(item.Name) && string.IsNullOrWhiteSpace(item.Id)) throw new AdminException("A name is required.");
        if (!ConnectionKindList.Contains(item.Kind?.Trim() ?? "", StringComparer.OrdinalIgnoreCase))
            throw new AdminException($"'{item.Kind}' is not a connection kind. Use {string.Join(", ", ConnectionKindList)}.");
        if (item.Settings.ContainsValue(Mask)) throw new AdminException("Enter a value for every secret.");
    }

    private static void ValidateAdvisories(AdvisoryOptions item)
    {
        item.Keywords = item.Keywords.Select(k => k.Trim()).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (item.MaxAgeDays is < 1 or > 120) throw new AdminException("Keep advisories for between 1 and 120 days (the most NVD allows in one search).");
        item.VendorScores = VendorScoreModes.Normalise(item.VendorScores)
            ?? throw new AdminException("Vendor scores must be All, Keywords or Off.");
        if (item.DigestHourUtc is < 0 or > 23) throw new AdminException("The digest hour must be from 0 to 23.");
        if (item.NvdInterval < TimeSpan.FromMinutes(30) || item.KevInterval < TimeSpan.FromMinutes(30))
            throw new AdminException("Check the feeds no more often than every 30 minutes.");
        if (item.NvdApiKey is { } key && !YamlConfig.IsReference(key) && key.Any(char.IsWhiteSpace))
            throw new AdminException("The NVD API key can't contain spaces.");
    }

    private static object MaskAdvisories(AdvisoryOptions a) => new
    {
        a.Enabled, a.IncludeHigh, a.IncludeMicrosoft, a.Keywords, a.MaxAgeDays, a.VendorScores, a.DigestHourUtc,
        NvdInterval = a.NvdInterval.ToString(), KevInterval = a.KevInterval.ToString(),
        NvdApiKey = string.IsNullOrEmpty(a.NvdApiKey) || YamlConfig.IsReference(a.NvdApiKey) ? a.NvdApiKey : Mask,
    };

    private static Dictionary<string, string> MaskSettings(Dictionary<string, string> settings) =>
        settings.ToDictionary(s => s.Key, s => !YamlConfig.IsReference(s.Value) && YamlConfig.LooksSecret(s.Key) ? Mask : s.Value);

    private static object MaskSource(SourceDefinition s) => new
    {
        Id = s.EffectiveId, s.Name, s.Type, s.Url, s.Connection, PollInterval = s.PollInterval?.ToString(), s.Enabled, s.Components,
        Settings = MaskSettings(s.Settings),
    };

    private static object MaskChannel(ChannelDefinition c) => new
    {
        Id = c.EffectiveId, c.Name, c.Type, Url = string.IsNullOrEmpty(c.Url) || YamlConfig.IsReference(c.Url) ? c.Url : Mask, c.Enabled,
        c.Sources, c.Components, c.MinimumImpact, c.Events, c.QuietHours, c.Title, c.Body,
        Settings = MaskSettings(c.Settings),
    };

    private static object MaskConnection(ConnectionDefinition c) => new
    {
        Id = c.EffectiveId, c.Name, c.Kind,
        Settings = MaskSettings(c.Settings),
    };
}
