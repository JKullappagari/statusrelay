using System.Text;
using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Azure DevOps public health API, per service and geography. The API has no incident list, so while
/// overall health is not "healthy" a single incident stands open, which lets channels alert on it.
/// Optional setting: "geographies", for example "APAC".
/// </summary>
public sealed class AzureDevOpsAdapter(IHttpClientFactory httpFactory) : ISourceAdapter
{
    public string Type => SourceTypes.AzureDevOps;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var url = AdapterSupport.BaseUrl(source.Url) + "/_apis/status/health?api-version=7.1-preview.1";
        if (source.Setting("geographies") is { } geographies) url += "&geographies=" + Uri.EscapeDataString(geographies);
        using var doc = await AdapterSupport.GetJsonAsync(httpFactory.CreateClient(AdapterSupport.HttpClientName), url, cancellationToken);
        return Parse(doc.RootElement, source);
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source)
    {
        if (root.Obj("status") is not { } status)
            throw new SourceFormatException("Response is not an Azure DevOps health document (no 'status').");

        var components = new List<ComponentState>();
        foreach (var service in root.Array("services"))
        {
            foreach (var geography in service.Array("geographies"))
                components.Add(new ComponentState(geography.Str("name") ?? geography.Str("id") ?? "Unnamed", service.Str("id"), ToHealth(geography.Str("health"))));
        }

        var message = status.Str("message");
        var incidents = new List<IncidentInfo>();
        var overall = ToHealth(status.Str("health"), message);
        if (overall is not (ServiceHealth.Operational or ServiceHealth.Unknown))
        {
            incidents.Add(new IncidentInfo
            {
                ExternalId = "current",
                Title = string.IsNullOrWhiteSpace(message) ? "Azure DevOps reports a problem" : message,
                State = overall == ServiceHealth.Maintenance ? IncidentState.MaintenanceInProgress : IncidentState.Investigating,
                Impact = overall,
                UpdatedAt = root.Date("lastUpdated"),
                LatestMessage = message,
                Url = "https://status.dev.azure.com",
                AffectedComponents = components.Where(c => c.Health > ServiceHealth.Operational).Select(c => c.FullName).ToList(),
            });
        }

        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components, incidents);
        return new SourceSnapshot
        {
            Overall = source.Components.Count > 0 ? AdapterSupport.DeriveOverall(keptComponents, keptIncidents) : overall,
            Description = message,
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }

    /// <summary>"advisory" is what the live API reports during maintenance.</summary>
    private static ServiceHealth ToHealth(string? health, string? message = null) => health?.ToLowerInvariant() switch
    {
        "healthy" => ServiceHealth.Operational,
        "advisory" when message is null || message.Contains("maintenance", StringComparison.OrdinalIgnoreCase) => ServiceHealth.Maintenance,
        "advisory" or "degraded" => ServiceHealth.Degraded,
        "unhealthy" => ServiceHealth.MajorOutage,
        _ => ServiceHealth.Unknown,
    };
}

/// <summary>
/// Zendesk status API: /api/incidents/active and /api/incidents/maintenance. It lists active items only,
/// so an incident counts as resolved when it disappears, which is what change detection does anyway.
/// Limited by Zendesk to 10 requests a minute.
/// </summary>
public sealed class ZendeskAdapter(IHttpClientFactory httpFactory) : ISourceAdapter
{
    public string Type => SourceTypes.Zendesk;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        var baseUrl = AdapterSupport.BaseUrl(source.Url);
        using var active = await AdapterSupport.GetJsonAsync(http, baseUrl + "/api/incidents/active", cancellationToken);
        using var maintenance = await AdapterSupport.GetJsonAsync(http, baseUrl + "/api/incidents/maintenance", cancellationToken);
        return Parse(active.RootElement, maintenance.RootElement, source, baseUrl);
    }

    public static SourceSnapshot Parse(JsonElement active, JsonElement maintenance, SourceDefinition source, string baseUrl)
    {
        if (active.ValueKind != JsonValueKind.Object || !active.TryGetProperty("data", out _))
            throw new SourceFormatException("Response is not a Zendesk status document (no 'data').");

        var incidents = active.Array("data").Select(i => ToIncident(i, active, baseUrl, isMaintenance: false))
            .Concat(maintenance.Array("data").Select(i => ToIncident(i, maintenance, baseUrl, isMaintenance: true)))
            .Where(i => !i.State.IsClosed())
            .ToList();

        var (components, kept) = AdapterSupport.ApplyFilter(source, [], incidents);
        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(components, kept),
            Components = components,
            Incidents = kept,
        };
    }

    private static IncidentInfo ToIncident(JsonElement item, JsonElement document, string baseUrl, bool isMaintenance)
    {
        var attributes = item.Obj("attributes") ?? default;
        var related = document.Array("included").ToList();

        var updates = related.Where(r => r.Str("type") == "incident_update" && IsLinked(item, "incident_updates", r.Str("id")))
            .Select(r => r.Obj("attributes") ?? default)
            .Select(a => new IncidentUpdate(a.Date("created_at", "updated_at"), StatusText.ToState(a.Str("status")), AdapterSupport.PlainText(a.FirstStr("description", "body", "message"))))
            .ToList();
        var newest = AdapterSupport.NewestUpdates(updates);

        var startsAt = attributes.Date("start_time", "started_at", "scheduled_for", "created_at");
        var state = StatusText.ToState(attributes.Str("status"));
        if (attributes.Date("resolved_at") is not null) state = isMaintenance ? IncidentState.MaintenanceCompleted : IncidentState.Resolved;
        else if (isMaintenance && !state.IsMaintenance())
            state = startsAt > DateTimeOffset.UtcNow ? IncidentState.MaintenanceScheduled : IncidentState.MaintenanceInProgress;
        else if (state == IncidentState.Unknown) state = IncidentState.Investigating;

        var id = item.Str("id") ?? Guid.NewGuid().ToString("N");
        return new IncidentInfo
        {
            ExternalId = id,
            Title = attributes.FirstStr("title", "name") ?? "Untitled incident",
            State = state,
            Impact = isMaintenance ? ServiceHealth.Maintenance : attributes.Str("impact")?.ToLowerInvariant() switch
            {
                "critical" => ServiceHealth.MajorOutage,
                "major" => ServiceHealth.PartialOutage,
                _ => ServiceHealth.Degraded,
            },
            StartedAt = startsAt,
            UpdatedAt = attributes.Date("updated_at") ?? newest.FirstOrDefault()?.At,
            ScheduledFor = isMaintenance ? startsAt : null,
            ScheduledUntil = attributes.Date("end_time", "scheduled_until"),
            LatestMessage = newest.FirstOrDefault()?.Message ?? AdapterSupport.PlainText(attributes.FirstStr("description", "body")),
            Url = attributes.Str("url") ?? $"{baseUrl}/incidents/{Uri.EscapeDataString(id)}",
            Updates = newest,
            AffectedComponents = related.Where(r => r.Str("type") == "service" && IsLinked(item, "services", r.Str("id")))
                .Select(r => r.Obj("attributes")?.Str("name") ?? "").Where(n => n.Length > 0).ToList(),
        };
    }

    private static bool IsLinked(JsonElement item, string relationship, string? id) =>
        id is not null && item.Obj("relationships")?.Obj(relationship)?.Array("data").Any(d => d.Str("id") == id) == true;
}

/// <summary>Microsoft 365 service health through Microsoft Graph. Needs an Entra connection with ServiceHealth.Read.All.</summary>
public sealed class Microsoft365Adapter(IHttpClientFactory httpFactory, ConnectionAuthenticator connections) : ISourceAdapter
{
    public const string DefaultApi = "https://graph.microsoft.com/v1.0";
    private const int MaxPages = 10;

    public string Type => SourceTypes.Microsoft365;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        var services = new List<JsonElement>();
        var next = (source.Setting("apiBase") ?? DefaultApi).TrimEnd('/') + "/admin/serviceAnnouncement/healthOverviews?$expand=issues";

        for (var page = 0; next is not null && page < MaxPages; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            await connections.ApplyAsync(request, source.Connection, "https://graph.microsoft.com/.default", cancellationToken);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Microsoft Graph returned {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            services.AddRange(doc.RootElement.Array("value").Select(v => v.Clone()));
            next = doc.RootElement.Str("@odata.nextLink");
        }
        return Parse(services, source);
    }

    public static SourceSnapshot Parse(IReadOnlyList<JsonElement> services, SourceDefinition source)
    {
        var components = services.Select(s => new ComponentState(s.Str("service") ?? "Unnamed", null, ToHealth(s.Str("status")))).ToList();
        var incidents = services.SelectMany(s => s.Array("issues"))
            .Where(i => i.Str("isResolved") != "true" && i.Date("endDateTime") is null)
            .Select(ToIncident)
            .ToList();

        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components, incidents);
        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(keptComponents, keptIncidents),
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }

    private static IncidentInfo ToIncident(JsonElement issue)
    {
        var updates = AdapterSupport.NewestUpdates(issue.Array("posts").Select(p =>
            new IncidentUpdate(p.Date("createdDateTime"), IncidentState.Unknown, AdapterSupport.PlainText(p.Obj("description")?.Str("content")))));
        var id = issue.Str("id") ?? Guid.NewGuid().ToString("N");

        return new IncidentInfo
        {
            ExternalId = id,
            Title = issue.Str("title") ?? "Untitled issue",
            State = issue.Str("status")?.ToLowerInvariant() switch
            {
                "servicerestored" or "verifyingservice" or "extendedrecovery" or "restoringservice" => IncidentState.Monitoring,
                "confirmed" or "mitigated" => IncidentState.Identified,
                _ => IncidentState.Investigating,
            },
            Impact = issue.Str("classification") == "advisory" ? ServiceHealth.Degraded : ServiceHealth.PartialOutage,
            StartedAt = issue.Date("startDateTime"),
            UpdatedAt = issue.Date("lastModifiedDateTime"),
            LatestMessage = updates.FirstOrDefault()?.Message ?? AdapterSupport.PlainText(issue.Str("impactDescription")),
            Url = $"https://admin.microsoft.com/#/servicehealth/:/alerts/{Uri.EscapeDataString(id)}",
            Updates = updates,
            AffectedComponents = issue.Str("service") is { } service ? [service] : [],
        };
    }

    private static ServiceHealth ToHealth(string? status) => status?.ToLowerInvariant() switch
    {
        null => ServiceHealth.Unknown,
        "serviceoperational" or "servicerestored" or "resolved" or "resolvedexternal" or "falsepositive" or "postincidentreviewpublished" => ServiceHealth.Operational,
        "serviceinterruption" => ServiceHealth.MajorOutage,
        _ => ServiceHealth.Degraded,
    };
}

/// <summary>
/// Azure Service Health for your own subscriptions, through Azure Resource Graph. Needs an Entra connection
/// with Reader access. Optional setting: "subscriptions", comma-separated; otherwise everything it can see.
/// </summary>
public sealed class AzureServiceHealthAdapter(IHttpClientFactory httpFactory, ConnectionAuthenticator connections) : ISourceAdapter
{
    public const string DefaultApi = "https://management.azure.com";

    private const string Query = """
        ServiceHealthResources
        | where type =~ 'Microsoft.ResourceHealth/events'
        | where properties.Status =~ 'Active' and properties.EventType in~ ('ServiceIssue', 'PlannedMaintenance')
        | project name, title = properties.Title, summary = properties.Summary, level = properties.Level,
                  eventType = properties.EventType, impactStart = properties.ImpactStartTime,
                  lastUpdate = properties.LastUpdateTime, impact = properties.Impact
        | take 200
        """;

    public string Type => SourceTypes.AzureServiceHealth;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object> { ["query"] = Query };
        if (source.Setting("subscriptions") is { } subscriptions)
            body["subscriptions"] = subscriptions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var api = (source.Setting("apiBase") ?? DefaultApi).TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{api}/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        await connections.ApplyAsync(request, source.Connection, "https://management.azure.com/.default", cancellationToken);

        using var response = await httpFactory.CreateClient(AdapterSupport.HttpClientName).SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Azure Resource Graph returned {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return Parse(doc.RootElement, source, DateTimeOffset.UtcNow);
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out _))
            throw new SourceFormatException("Response is not an Azure Resource Graph result (no 'data').");

        var incidents = root.Array("data").Select(row => ToIncident(row, now)).ToList();
        var (components, kept) = AdapterSupport.ApplyFilter(source, [], incidents);
        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(components, kept),
            Components = components,
            Incidents = kept,
        };
    }

    private static IncidentInfo ToIncident(JsonElement row, DateTimeOffset now)
    {
        var isMaintenance = string.Equals(row.Str("eventType"), "PlannedMaintenance", StringComparison.OrdinalIgnoreCase);
        var start = row.Date("impactStart");
        var trackingId = row.Str("name") ?? Guid.NewGuid().ToString("N");

        return new IncidentInfo
        {
            ExternalId = trackingId,
            Title = row.Str("title") ?? "Untitled event",
            State = !isMaintenance ? IncidentState.Investigating
                : start > now ? IncidentState.MaintenanceScheduled
                : IncidentState.MaintenanceInProgress,
            Impact = isMaintenance ? ServiceHealth.Maintenance
                : string.Equals(row.Str("level"), "Error", StringComparison.OrdinalIgnoreCase) ? ServiceHealth.PartialOutage
                : ServiceHealth.Degraded,
            StartedAt = start,
            UpdatedAt = row.Date("lastUpdate"),
            ScheduledFor = isMaintenance ? start : null,
            LatestMessage = AdapterSupport.PlainText(row.Str("summary")),
            Url = "https://portal.azure.com/#view/Microsoft_Azure_Health/AzureHealthBrowseBlade",
            AffectedComponents = row.Array("impact").Select(i => i.Str("ImpactedService") ?? "").Where(n => n.Length > 0).Distinct().ToList(),
        };
    }
}
