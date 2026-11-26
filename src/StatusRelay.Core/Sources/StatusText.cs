using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Maps the many ways providers spell a status ("partial_outage", "Degraded Performance",
/// "maintenance_in_progress") onto StatusRelay's normalised values.
/// </summary>
public static class StatusText
{
    public static string Normalise(string? text) =>
        (text ?? "").Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');

    public static ServiceHealth ToHealth(string? text)
    {
        var t = Normalise(text);
        if (t.Length == 0) return ServiceHealth.Unknown;

        if (t is "none" or "operational" or "ok" or "up" or "healthy" or "good" or "available" or "all systems operational")
            return ServiceHealth.Operational;
        if (t.Contains("maintenance")) return ServiceHealth.Maintenance;
        if (t.Contains("major") || t.Contains("full outage") || t is "critical" or "down" or "outage" or "service disruption" or "unavailable")
            return ServiceHealth.MajorOutage;
        if (t.Contains("partial") || t is "major disruption")
            return ServiceHealth.PartialOutage;
        if (t.Contains("degraded") || t is "minor" or "warning" or "disruption" or "performance issues" or "elevated errors")
            return ServiceHealth.Degraded;
        if (t.Contains("operational")) return ServiceHealth.Operational;
        return ServiceHealth.Unknown;
    }

    public static IncidentState ToState(string? text)
    {
        var t = Normalise(text);
        if (t.Length == 0) return IncidentState.Unknown;

        // Maintenance states first: "maintenance_in_progress" also contains "in progress".
        if (t.Contains("scheduled")) return IncidentState.MaintenanceScheduled;
        if (t.Contains("maintenance in progress") || t is "in progress" or "verifying" or "under maintenance")
            return IncidentState.MaintenanceInProgress;
        if (t.Contains("completed") || t is "maintenance complete" or "complete")
            return IncidentState.MaintenanceCompleted;

        if (t.Contains("resolved") || t is "closed" or "postmortem" or "fixed" or "restored") return IncidentState.Resolved;
        if (t.Contains("monitoring")) return IncidentState.Monitoring;
        if (t.Contains("identified") || t is "fixing" or "mitigated" or "resolution in progress") return IncidentState.Identified;
        if (t.Contains("investigating") || t is "open" or "update" or "active" or "ongoing") return IncidentState.Investigating;
        return IncidentState.Unknown;
    }

    /// <summary>
    /// Finds the first status keyword in free text, such as an RSS item body that starts
    /// "&lt;strong&gt;Resolved&lt;/strong&gt; - This incident has been resolved."
    /// Feeds list the newest update first, so the first keyword is the current state.
    /// </summary>
    public static IncidentState FirstStateIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return IncidentState.Unknown;
        var lower = text.ToLowerInvariant();

        (string Word, IncidentState State)[] keywords =
        [
            ("resolved", IncidentState.Resolved),
            ("postmortem", IncidentState.Resolved),
            ("completed", IncidentState.MaintenanceCompleted),
            ("in progress", IncidentState.MaintenanceInProgress),
            ("verifying", IncidentState.MaintenanceInProgress),
            ("scheduled", IncidentState.MaintenanceScheduled),
            ("monitoring", IncidentState.Monitoring),
            ("identified", IncidentState.Identified),
            ("investigating", IncidentState.Investigating),
            ("update", IncidentState.Investigating),
        ];

        var best = IncidentState.Unknown;
        var bestIndex = int.MaxValue;
        foreach (var (word, state) in keywords)
        {
            var index = lower.IndexOf(word, StringComparison.Ordinal);
            if (index >= 0 && index < bestIndex)
            {
                best = state;
                bestIndex = index;
            }
        }
        return best;
    }
}
