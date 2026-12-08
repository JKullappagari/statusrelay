using System.Text.Json;
using System.Text.RegularExpressions;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// AdminLabs status pages (Document360 and others). The page itself is plain HTML with no feed, but each page has a
/// public JSON reply at /status/api/id/{pageId}: components with their sub-components, incidents with every state
/// change, and maintenance. The page id is taken from the "pageId" setting, or found in the page's own links.
/// </summary>
public sealed partial class AdminLabsAdapter(IHttpClientFactory httpFactory) : ISourceAdapter
{
    private readonly Dictionary<string, string> _pageIdCache = new(StringComparer.OrdinalIgnoreCase);

    public string Type => SourceTypes.AdminLabs;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        var origin = Origin(source.Url);
        var pageId = source.Setting("pageId") ?? await FindPageIdAsync(http, source.Url, cancellationToken);

        using var doc = await AdapterSupport.GetJsonAsync(http, ApiUrl(origin, pageId), cancellationToken);
        return Parse(doc.RootElement, source, origin, pageId, DateTimeOffset.UtcNow);
    }

    public static string ApiUrl(string origin, string pageId) => $"{origin}/status/api/id/{pageId}";

    /// <summary>The scheme and host: AdminLabs serves the page and its API from the root of the page's own host.</summary>
    public static string Origin(string url)
    {
        var uri = new Uri(AdapterSupport.BaseUrl(url));
        return $"{uri.Scheme}://{uri.Authority}";
    }

    private async Task<string> FindPageIdAsync(HttpClient http, string url, CancellationToken ct)
    {
        lock (_pageIdCache)
        {
            if (_pageIdCache.TryGetValue(url, out var cached)) return cached;
        }

        var html = await AdapterSupport.GetStringAsync(http, url, ct);
        var id = FindPageIdInHtml(html)
            ?? throw new SourceFormatException("Could not find the AdminLabs page id on the page. Set it with the 'pageId' setting.");

        lock (_pageIdCache) _pageIdCache[url] = id;
        return id;
    }

    /// <summary>The page id from the page's subscribe or incident links, such as /status/subscribe/id/{pageId}.</summary>
    public static string? FindPageIdInHtml(string html)
    {
        var match = PageIdPattern().Match(html);
        return match.Success ? match.Groups["id"].Value.ToLowerInvariant() : null;
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source, string origin, string pageId, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("components", out _) || root.Str("status_page_id") is null)
            throw new SourceFormatException("Response is not an AdminLabs status document (no 'status_page_id' and 'components').");

        // Groups such as "Europe" hold the parts ("Knowledge base", "Portal"); a group without parts is a part itself.
        var components = new List<ComponentState>();
        foreach (var component in root.Array("components"))
        {
            var name = component.Str("name") ?? "Unnamed";
            var children = component.Array("children").ToList();
            if (children.Count == 0)
            {
                components.Add(new ComponentState(name, null, Health(component)));
                continue;
            }
            foreach (var child in children)
                components.Add(new ComponentState(child.Str("name") ?? "Unnamed", name, Health(child)));
        }

        // Every list of incidents is read ("resolved_incidents" and whichever list holds the open ones); closed ones
        // are dropped below, the same as for every other source.
        var incidents = new List<IncidentInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in root.EnumerateObject())
        {
            var isMaintenance = list.Name.Contains("maintenance", StringComparison.OrdinalIgnoreCase);
            if (list.Value.ValueKind != JsonValueKind.Array
                || !(isMaintenance || list.Name.Contains("incident", StringComparison.OrdinalIgnoreCase)))
                continue;

            foreach (var item in list.Value.EnumerateArray())
            {
                var incident = isMaintenance
                    ? ToMaintenance(item, origin, pageId, now)
                    : ToIncident(item, origin, pageId, components);
                if (seen.Add(incident.ExternalId)) incidents.Add(incident);
            }
        }

        var open = incidents.Where(i => !i.State.IsClosed()).ToList();
        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components, open);

        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(keptComponents, keptIncidents),
            Description = root.Str("description"),
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }

    private static IncidentInfo ToIncident(JsonElement item, string origin, string pageId, IReadOnlyList<ComponentState> components)
    {
        var changes = item.Array("state_changes").ToList();
        var latest = changes.OrderByDescending(c => c.Date("created_at") ?? DateTimeOffset.MinValue).FirstOrDefault();
        var earliest = changes.OrderBy(c => c.Date("created_at") ?? DateTimeOffset.MaxValue).FirstOrDefault();

        // The incident's own state says whether it is over; the newest change says how far along an open one is.
        var own = ToState(item.Str("state"));
        var state = own.IsClosed() ? IncidentState.Resolved
            : ToState(latest.Str("state")) is var newest and not IncidentState.Unknown && !newest.IsClosed() ? newest
            : own is IncidentState.Unknown ? IncidentState.Investigating
            : own;

        var affected = AffectedNames(item);
        var impact = components.Where(c => affected.Any(a => c.FullName.StartsWith(a, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Health).Where(h => h is not (ServiceHealth.Operational or ServiceHealth.Unknown or ServiceHealth.Maintenance))
            .Worst(ServiceHealth.Unknown);

        var id = item.Str("id") ?? item.Str("title") ?? Guid.NewGuid().ToString("N");
        return new IncidentInfo
        {
            ExternalId = id,
            Title = item.Str("title") ?? "Untitled incident",
            State = state,
            Impact = impact,
            StartedAt = earliest.Date("created_at") ?? item.Date("created_at"),
            UpdatedAt = latest.Date("created_at") ?? item.Date("updated_at"),
            LatestMessage = AdapterSupport.PlainText(latest.Str("description")),
            Url = $"{origin}/status/incident/id/{pageId}-{id}",
            AffectedComponents = affected,
            Updates = AdapterSupport.NewestUpdates(changes.Select(c => new IncidentUpdate(
                c.Date("created_at"), ToState(c.Str("state")), AdapterSupport.PlainText(c.Str("description"))))),
        };
    }

    /// <summary>
    /// No AdminLabs page with maintenance has been seen, so this reads the common field names and, when there is no
    /// clear state, judges it by the planned times.
    /// </summary>
    private static IncidentInfo ToMaintenance(JsonElement item, string origin, string pageId, DateTimeOffset now)
    {
        var changes = item.Array("state_changes").ToList();
        var latest = changes.OrderByDescending(c => c.Date("created_at") ?? DateTimeOffset.MinValue).FirstOrDefault();
        var starts = item.Date("starts_at", "start_at", "scheduled_start", "scheduled_for", "start", "begins_at");
        var ends = item.Date("ends_at", "end_at", "scheduled_end", "scheduled_until", "end");

        var text = Words(item.Str("state") ?? latest.Str("state"));
        var state = text switch
        {
            _ when text.Contains("complete") || text.Contains("closed") || text.Contains("resolved") || text.Contains("done") || text.Contains("finished")
                => IncidentState.MaintenanceCompleted,
            _ when text.Contains("progress") || text.Contains("ongoing") || text.Contains("active") || text.Contains("started")
                => IncidentState.MaintenanceInProgress,
            _ when text.Contains("scheduled") || text.Contains("planned") || text.Contains("upcoming")
                => IncidentState.MaintenanceScheduled,
            _ when ends is not null && ends <= now => IncidentState.MaintenanceCompleted,
            _ when starts is not null && starts > now => IncidentState.MaintenanceScheduled,
            _ => IncidentState.MaintenanceInProgress,
        };

        var id = item.Str("id") ?? item.Str("title") ?? Guid.NewGuid().ToString("N");
        return new IncidentInfo
        {
            ExternalId = id,
            Title = item.FirstStr("title", "name") ?? "Maintenance",
            State = state,
            Impact = ServiceHealth.Maintenance,
            StartedAt = starts,
            UpdatedAt = latest.Date("created_at"),
            ScheduledFor = starts,
            ScheduledUntil = ends,
            LatestMessage = AdapterSupport.PlainText(latest.Str("description") ?? item.Str("description")),
            Url = $"{origin}/status/maintenance/id/{pageId}-{id}",
            AffectedComponents = AffectedNames(item),
        };
    }

    /// <summary>Named like the components ("Europe / Portal"), so a component filter keeps only the incidents that touch it.</summary>
    private static IReadOnlyList<string> AffectedNames(JsonElement item)
    {
        var names = new List<string>();
        foreach (var component in item.Array("affected_components"))
        {
            var name = component.Str("name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var children = component.Array("children").Select(c => c.Str("name")).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (children.Count == 0) names.Add(name);
            else names.AddRange(children.Select(c => $"{name} / {c}"));
        }
        return names;
    }

    private static ServiceHealth Health(JsonElement component) =>
        StatusText.ToHealth(Words(component.Str("state"))) is var health and not ServiceHealth.Unknown
            ? health
            : StatusText.ToHealth(component.Str("state_label"));

    /// <summary>AdminLabs writes states in camel case ("resolutionInProgress", "partialOutage").</summary>
    private static IncidentState ToState(string? state) => StatusText.ToState(Words(state));

    private static string Words(string? text) => CamelCase().Replace(text ?? "", " ").ToLowerInvariant();

    [GeneratedRegex(@"/status/(?:subscribe|incident|api)/id/(?<id>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})", RegexOptions.IgnoreCase)]
    private static partial Regex PageIdPattern();

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelCase();
}
