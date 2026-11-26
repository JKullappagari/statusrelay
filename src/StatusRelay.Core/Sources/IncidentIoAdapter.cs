using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// incident.io status pages (for example OpenAI).
/// If a "widgetUrl" setting is given, reads the read-only Widget API JSON, which carries ongoing
/// incidents, in-progress and scheduled maintenance. Otherwise falls back to the page's
/// /history.rss feed, which every incident.io public page publishes.
/// </summary>
public sealed class IncidentIoAdapter(IHttpClientFactory httpFactory, RssAdapter rss) : ISourceAdapter
{
    public string Type => SourceTypes.IncidentIo;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var widgetUrl = source.Setting("widgetUrl");
        if (widgetUrl is null)
        {
            var feedUrl = source.Setting("feedUrl") ?? AdapterSupport.BaseUrl(source.Url) + "/history.rss";
            return await rss.FetchFeedAsync(source, feedUrl, cancellationToken);
        }

        using var doc = await AdapterSupport.GetJsonAsync(httpFactory.CreateClient(AdapterSupport.HttpClientName), widgetUrl, cancellationToken);
        return Parse(doc.RootElement, source);
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ongoing_incidents", out _))
            throw new SourceFormatException("Response is not an incident.io widget document (no 'ongoing_incidents').");

        var incidents = new List<IncidentInfo>();
        var components = new Dictionary<string, ComponentState>(StringComparer.OrdinalIgnoreCase);

        void Add(JsonElement item, IncidentState? forcedState)
        {
            var affected = item.Array("affected_components").ToList();
            foreach (var c in affected)
            {
                var component = new ComponentState(c.Str("name") ?? "Unnamed", c.Str("group_name"), StatusText.ToHealth(c.Str("current_status")));
                if (!components.TryGetValue(component.FullName, out var existing) || component.Health > existing.Health)
                    components[component.FullName] = component;
            }

            var state = forcedState ?? StatusText.ToState(item.Str("status"));
            incidents.Add(new IncidentInfo
            {
                ExternalId = item.Str("id") ?? item.Str("name") ?? Guid.NewGuid().ToString("N"),
                Title = item.Str("name") ?? "Untitled incident",
                State = state,
                Impact = state.IsMaintenance() ? ServiceHealth.Maintenance : StatusText.ToHealth(item.Str("current_worst_impact")),
                StartedAt = item.Date("started_at", "starts_at", "created_at"),
                UpdatedAt = item.Date("last_update_at"),
                ScheduledFor = item.Date("starts_at"),
                ScheduledUntil = item.Date("ends_at", "scheduled_end_at"),
                LatestMessage = AdapterSupport.PlainText(item.Str("last_update_message")),
                Url = item.Str("url"),
                AffectedComponents = affected.Select(c => c.Str("name") ?? "").Where(n => n.Length > 0).ToList(),
            });
        }

        foreach (var item in root.Array("ongoing_incidents")) Add(item, null);
        foreach (var item in root.Array("in_progress_maintenances")) Add(item, IncidentState.MaintenanceInProgress);
        foreach (var item in root.Array("scheduled_maintenances")) Add(item, IncidentState.MaintenanceScheduled);

        var open = incidents.Where(i => !i.State.IsClosed()).ToList();
        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components.Values.ToList(), open);

        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(keptComponents, keptIncidents),
            Description = root.Str("page_title"),
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }
}
