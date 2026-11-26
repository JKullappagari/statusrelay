using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Atlassian Statuspage, used by GitHub, Grafana, Cloudflare, Twilio, Atlassian and many others.
/// Reads the public, unauthenticated /api/v2/summary.json endpoint.
/// </summary>
public sealed class StatuspageAdapter(IHttpClientFactory httpFactory) : ISourceAdapter
{
    public string Type => SourceTypes.Statuspage;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var url = source.Setting("summaryUrl") ?? AdapterSupport.BaseUrl(source.Url) + "/api/v2/summary.json";
        using var doc = await AdapterSupport.GetJsonAsync(httpFactory.CreateClient(AdapterSupport.HttpClientName), url, cancellationToken);
        return Parse(doc.RootElement, source);
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source)
    {
        if (root.Obj("status") is not { } status && root.Obj("page") is null)
            throw new SourceFormatException("Response is not a Statuspage summary (no 'status' or 'page').");

        // Group components are headers; their children point at them through group_id.
        var groupNames = root.Array("components")
            .Where(c => c.Str("group") == "true")
            .ToDictionary(c => c.Str("id") ?? "", c => c.Str("name") ?? "");

        var components = root.Array("components")
            .Where(c => c.Str("group") != "true")
            .Select(c => new ComponentState(
                c.Str("name") ?? "Unnamed",
                c.Str("group_id") is { } gid && groupNames.TryGetValue(gid, out var g) ? g : null,
                StatusText.ToHealth(c.Str("status"))))
            .ToList();

        // Some pages reuse a name in several groups (Twilio has "SMS Long Code, North America" twice);
        // those are named "Group / Name" on incidents so they can be told apart.
        var ambiguous = components
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var incidents = new List<IncidentInfo>();
        foreach (var item in root.Array("incidents"))
            incidents.Add(ToIncident(item, isMaintenance: false, groupNames, ambiguous));
        foreach (var item in root.Array("scheduled_maintenances"))
            incidents.Add(ToIncident(item, isMaintenance: true, groupNames, ambiguous));

        var open = incidents.Where(i => !i.State.IsClosed()).ToList();
        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components, open);

        var overall = source.Components.Count > 0
            ? AdapterSupport.DeriveOverall(keptComponents, keptIncidents)
            : IndicatorToHealth(root.Obj("status")?.Str("indicator"), keptComponents, keptIncidents);

        return new SourceSnapshot
        {
            Overall = overall,
            Description = root.Obj("status")?.Str("description"),
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }

    internal static IncidentInfo ToIncident(JsonElement item, bool isMaintenance, IReadOnlyDictionary<string, string> groupNames, IReadOnlySet<string> ambiguous)
    {
        string AffectedName(JsonElement c)
        {
            var name = c.Str("name") ?? "";
            return ambiguous.Contains(name) && c.Str("group_id") is { } gid && groupNames.TryGetValue(gid, out var group)
                ? $"{group} / {name}"
                : name;
        }

        var latest = item.Array("incident_updates").FirstOrDefault();
        var state = StatusText.ToState(item.Str("status"));
        if (isMaintenance && !state.IsMaintenance())
            state = state.IsClosed() ? IncidentState.MaintenanceCompleted : IncidentState.MaintenanceInProgress;

        return new IncidentInfo
        {
            ExternalId = item.Str("id") ?? item.Str("name") ?? Guid.NewGuid().ToString("N"),
            Title = item.Str("name") ?? "Untitled incident",
            State = state,
            Impact = isMaintenance ? ServiceHealth.Maintenance : ImpactToHealth(item.Str("impact")),
            // For maintenance, started_at is often just when the notice was posted; the window start is scheduled_for.
            StartedAt = isMaintenance ? item.Date("scheduled_for", "started_at", "created_at") : item.Date("started_at", "created_at"),
            UpdatedAt = item.Date("updated_at") ?? latest.Date("created_at"),
            ScheduledFor = item.Date("scheduled_for"),
            ScheduledUntil = item.Date("scheduled_until"),
            LatestMessage = AdapterSupport.PlainText(latest.Str("body")),
            Url = item.Str("shortlink"),
            Updates = AdapterSupport.NewestUpdates(item.Array("incident_updates").Select(u =>
                new IncidentUpdate(u.Date("display_at", "created_at"), StatusText.ToState(u.Str("status")), AdapterSupport.PlainText(u.Str("body"))))),
            AffectedComponents = item.Array("components").Select(AffectedName).Where(n => n.Length > 0).Distinct().ToList(),
        };
    }

    private static ServiceHealth ImpactToHealth(string? impact) => impact switch
    {
        "critical" => ServiceHealth.MajorOutage,
        "major" => ServiceHealth.PartialOutage,
        "minor" => ServiceHealth.Degraded,
        "maintenance" => ServiceHealth.Maintenance,
        "none" => ServiceHealth.Degraded, // an open incident with no stated impact still needs attention
        _ => ServiceHealth.Unknown,
    };

    private static ServiceHealth IndicatorToHealth(string? indicator, IReadOnlyList<ComponentState> components, IReadOnlyList<IncidentInfo> incidents) =>
        indicator switch
        {
            "none" => AdapterSupport.DeriveOverall(components, incidents),
            "minor" => ServiceHealth.Degraded,
            "major" => ServiceHealth.PartialOutage,
            "critical" => ServiceHealth.MajorOutage,
            "maintenance" => ServiceHealth.Maintenance,
            _ => AdapterSupport.DeriveOverall(components, incidents),
        };
}
