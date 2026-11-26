using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Turns a pushed webhook message into a new snapshot, starting from what is already known.
/// Understands Atlassian Statuspage, Azure Monitor's common alert schema (including Service Health)
/// and a plain format for in-house systems: id, title, status, severity, message, url and components.
/// </summary>
public static class InboundWebhook
{
    public static SourceSnapshot Apply(SourceSnapshot? previous, JsonElement payload, SourceDefinition source)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            throw new SourceFormatException("The message is not a JSON object.");

        var incidents = (previous?.Incidents ?? []).ToDictionary(i => i.ExternalId, StringComparer.Ordinal);
        var components = (previous?.Components ?? []).ToDictionary(c => c.FullName, StringComparer.OrdinalIgnoreCase);

        if (payload.Obj("component") is { } component && payload.Obj("component_update") is { } change)
        {
            var name = component.Str("name") ?? "Unnamed";
            components[name] = new ComponentState(name, null, StatusText.ToHealth(change.Str("new_status") ?? component.Str("status")));
        }
        else
        {
            var incident = payload.Obj("incident") is { } statuspage ? FromStatuspage(statuspage)
                : payload.Obj("data")?.Obj("essentials") is { } essentials ? FromAzure(essentials, payload.Obj("data")!.Value)
                : FromPlain(payload);

            if (incident.State.IsClosed()) incidents.Remove(incident.ExternalId);
            else incidents[incident.ExternalId] = incident;
        }

        var (keptComponents, keptIncidents) = AdapterSupport.ApplyFilter(source, components.Values.ToList(), incidents.Values.ToList());
        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(keptComponents, keptIncidents),
            Description = "Updated by the provider's webhook.",
            Components = keptComponents,
            Incidents = keptIncidents,
        };
    }

    private static IncidentInfo FromStatuspage(JsonElement incident)
    {
        var impact = incident.Str("impact");
        var isMaintenance = impact == "maintenance" || incident.Str("scheduled_for") is not null;
        return StatuspageAdapter.ToIncident(incident, isMaintenance, new Dictionary<string, string>(), new HashSet<string>());
    }

    private static IncidentInfo FromAzure(JsonElement essentials, JsonElement data)
    {
        var properties = data.Obj("alertContext")?.Obj("properties");
        var resolved = string.Equals(essentials.Str("monitorCondition"), "Resolved", StringComparison.OrdinalIgnoreCase)
            || string.Equals(properties?.Str("stage"), "Resolved", StringComparison.OrdinalIgnoreCase);

        return new IncidentInfo
        {
            ExternalId = properties?.Str("trackingId") ?? essentials.Str("alertId") ?? Guid.NewGuid().ToString("N"),
            Title = properties?.Str("title") ?? essentials.Str("alertRule") ?? "Azure alert",
            State = resolved ? IncidentState.Resolved : IncidentState.Investigating,
            Impact = essentials.Str("severity") switch
            {
                "Sev0" => ServiceHealth.MajorOutage,
                "Sev1" => ServiceHealth.PartialOutage,
                _ => ServiceHealth.Degraded,
            },
            StartedAt = essentials.Date("firedDateTime"),
            UpdatedAt = essentials.Date("resolvedDateTime", "firedDateTime"),
            LatestMessage = AdapterSupport.PlainText(properties?.Str("communication") ?? essentials.Str("description")),
        };
    }

    private static IncidentInfo FromPlain(JsonElement payload)
    {
        var id = payload.Str("id") ?? throw new SourceFormatException("The message has no 'id', and is not a format StatusRelay recognises.");
        var state = StatusText.ToState(payload.Str("status"));
        return new IncidentInfo
        {
            ExternalId = id,
            Title = payload.Str("title") ?? "Untitled incident",
            State = state == IncidentState.Unknown ? IncidentState.Investigating : state,
            Impact = StatusText.ToHealth(payload.Str("severity")) is var health and not ServiceHealth.Unknown ? health : ServiceHealth.Degraded,
            UpdatedAt = payload.Date("updated_at"),
            LatestMessage = AdapterSupport.PlainText(payload.Str("message")),
            Url = payload.Str("url"),
            AffectedComponents = payload.Array("components").Select(c => c.GetString() ?? "").Where(n => n.Length > 0).ToList(),
        };
    }
}
