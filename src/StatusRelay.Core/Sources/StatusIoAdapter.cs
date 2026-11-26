using System.Text.Json;
using System.Text.RegularExpressions;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Status.io pages (HaloITSM, Discourse, Let's Encrypt and others).
/// Reads the public status API at https://api.status.io/1.0/status/{pageId}.
/// The page id is taken from the "pageId" setting, or found in the status page's own HTML.
/// </summary>
public sealed partial class StatusIoAdapter(IHttpClientFactory httpFactory) : ISourceAdapter
{
    public const string DefaultApiBase = "https://api.status.io/1.0/status/";

    private readonly Dictionary<string, string> _pageIdCache = new(StringComparer.OrdinalIgnoreCase);

    public string Type => SourceTypes.StatusIo;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        var pageId = source.Setting("pageId") ?? await FindPageIdAsync(http, source.Url, cancellationToken);
        var apiBase = source.Setting("apiBase") ?? DefaultApiBase;

        using var doc = await AdapterSupport.GetJsonAsync(http, apiBase.TrimEnd('/') + "/" + pageId, cancellationToken);
        return Parse(doc.RootElement, source, AdapterSupport.BaseUrl(source.Url), pageId);
    }

    private async Task<string> FindPageIdAsync(HttpClient http, string url, CancellationToken ct)
    {
        lock (_pageIdCache)
        {
            if (_pageIdCache.TryGetValue(url, out var cached)) return cached;
        }

        var fromUrl = PageIdPattern().Match(url);
        string? id = fromUrl.Success ? fromUrl.Groups[1].Value : null;
        if (id is null)
        {
            var html = await AdapterSupport.GetStringAsync(http, url, ct);
            id = FindPageIdInHtml(html)
                ?? throw new SourceFormatException("Could not find the Status.io page id. Set it with the 'pageId' setting.");
        }

        lock (_pageIdCache) _pageIdCache[url] = id;
        return id;
    }

    public static string? FindPageIdInHtml(string html)
    {
        var match = PageIdPattern().Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source, string pageUrl, string pageId)
    {
        var result = root.Obj("result") ?? throw new SourceFormatException("Response is not a Status.io status document (no 'result').");

        // Each component can have several containers (usually locations or regions).
        var components = new List<ComponentState>();
        foreach (var component in result.Array("status"))
        {
            var name = component.Str("name") ?? "Unnamed";
            var containers = component.Array("containers").ToList();
            if (containers.Count == 0)
            {
                components.Add(new ComponentState(name, null, CodeToHealth(component.Str("status_code"), component.Str("status"))));
                continue;
            }
            foreach (var container in containers)
                components.Add(new ComponentState(container.Str("name") ?? "Default", name, CodeToHealth(container.Str("status_code"), container.Str("status"))));
        }

        var incidents = new List<IncidentInfo>();
        foreach (var item in result.Array("incidents"))
            incidents.Add(ToIncident(item, pageUrl, pageId, isMaintenance: false, upcoming: false));

        if (result.Obj("maintenance") is { } maintenance)
        {
            foreach (var item in maintenance.Array("active"))
                incidents.Add(ToIncident(item, pageUrl, pageId, isMaintenance: true, upcoming: false));
            foreach (var item in maintenance.Array("upcoming"))
                incidents.Add(ToIncident(item, pageUrl, pageId, isMaintenance: true, upcoming: true));
        }

        var open = incidents.Where(i => !i.State.IsClosed()).ToList();
        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components, open);

        var overallElement = result.Obj("status_overall");
        var overall = source.Components.Count > 0 || overallElement is null
            ? AdapterSupport.DeriveOverall(keptComponents, keptIncidents)
            : CodeToHealth(overallElement.Value.Str("status_code"), overallElement.Value.Str("status"));

        return new SourceSnapshot
        {
            Overall = overall,
            Description = overallElement?.Str("status"),
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }

    private static IncidentInfo ToIncident(JsonElement item, string pageUrl, string pageId, bool isMaintenance, bool upcoming)
    {
        // Messages are usually oldest first; take the most recent by date when dates are present.
        var messages = item.Array("messages").ToList();
        var latest = messages
            .OrderByDescending(m => m.Date("datetime", "date") ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

        var id = item.FirstStr("_id", "id") ?? item.Str("name") ?? Guid.NewGuid().ToString("N");
        var state = isMaintenance
            ? (upcoming ? IncidentState.MaintenanceScheduled : IncidentState.MaintenanceInProgress)
            : StateFromMessage(latest);

        return new IncidentInfo
        {
            ExternalId = id,
            Title = item.FirstStr("name", "title") ?? "Untitled incident",
            State = state,
            Impact = isMaintenance ? ServiceHealth.Maintenance : CodeToHealth(latest.Str("status_code") ?? latest.Str("status"), null),
            // datetime_open on maintenance is when the notice was posted, not when the work starts.
            StartedAt = isMaintenance
                ? item.Date("datetime_planned_start", "datetime_open", "datetime")
                : item.Date("datetime_open", "datetime_planned_start", "datetime"),
            UpdatedAt = latest.Date("datetime", "date") ?? item.Date("datetime_open"),
            ScheduledFor = item.Date("datetime_planned_start"),
            ScheduledUntil = item.Date("datetime_planned_end"),
            LatestMessage = AdapterSupport.PlainText(latest.FirstStr("details", "message", "body")),
            Url = $"{pageUrl}/pages/{(isMaintenance ? "maintenance" : "incident")}/{pageId}/{id}",
            // Maintenance messages use their own state numbers, so only incident messages carry a state.
            Updates = AdapterSupport.NewestUpdates(messages.Select(m => new IncidentUpdate(
                m.Date("datetime", "date"),
                isMaintenance ? IncidentState.Unknown : StateFromMessage(m),
                AdapterSupport.PlainText(m.FirstStr("details", "message", "body"))))),
            AffectedComponents = AffectedNames(item),
        };
    }

    /// <summary>
    /// Names affected parts the same way components are named ("Product / Region"), so a region filter
    /// keeps an incident only when it touches that region.
    /// </summary>
    private static IReadOnlyList<string> AffectedNames(JsonElement item)
    {
        static string? NameOf(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : e.Str("name");

        var components = item.Array("components_affected").Select(NameOf).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();
        var containers = item.Array("containers_affected").Select(NameOf).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();

        if (components.Count == 0) return containers;
        if (containers.Count == 0) return components;
        return components.SelectMany(c => containers.Select(r => $"{c} / {r}")).ToList();
    }

    private static IncidentState StateFromMessage(JsonElement latest)
    {
        // Status.io incident states: 100 Investigating, 200 Identified, 300 Monitoring, 400 Resolved.
        return latest.Str("state") switch
        {
            "100" => IncidentState.Investigating,
            "200" => IncidentState.Identified,
            "300" => IncidentState.Monitoring,
            "400" => IncidentState.Resolved,
            var text when StatusText.ToState(text) is var s and not IncidentState.Unknown => s,
            _ => IncidentState.Investigating,
        };
    }

    /// <summary>Status.io codes: 100 operational, 200 maintenance, 300 degraded, 400 partial disruption, 500 disruption, 600 security event.</summary>
    public static ServiceHealth CodeToHealth(string? code, string? text) => code switch
    {
        "100" => ServiceHealth.Operational,
        "200" => ServiceHealth.Maintenance,
        "300" => ServiceHealth.Degraded,
        "400" => ServiceHealth.PartialOutage,
        "500" => ServiceHealth.MajorOutage,
        "600" => ServiceHealth.Degraded,
        _ => StatusText.ToHealth(text ?? code),
    };

    [GeneratedRegex(@"/pages/(?:history/|incident/|maintenance/)?([0-9a-f]{24})", RegexOptions.IgnoreCase)]
    private static partial Regex PageIdPattern();
}
