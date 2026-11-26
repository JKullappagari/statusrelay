namespace StatusRelay.Core.Model;

/// <summary>
/// Normalised health of a service or component. Values are ordered from best to worst,
/// so the worst of several states is simply the maximum.
/// </summary>
public enum ServiceHealth
{
    Unknown = 0,
    Operational = 1,
    Maintenance = 2,
    Degraded = 3,
    PartialOutage = 4,
    MajorOutage = 5,
}

/// <summary>Lifecycle state of an incident or maintenance window.</summary>
public enum IncidentState
{
    Unknown = 0,
    Investigating,
    Identified,
    Monitoring,
    Resolved,
    MaintenanceScheduled,
    MaintenanceInProgress,
    MaintenanceCompleted,
}

public static class HealthExtensions
{
    public static ServiceHealth Worst(this IEnumerable<ServiceHealth> values, ServiceHealth fallback = ServiceHealth.Operational)
    {
        var any = false;
        var worst = ServiceHealth.Unknown;
        foreach (var value in values)
        {
            any = true;
            if (value > worst) worst = value;
        }
        return any ? worst : fallback;
    }

    public static bool IsClosed(this IncidentState state) =>
        state is IncidentState.Resolved or IncidentState.MaintenanceCompleted;

    public static bool IsMaintenance(this IncidentState state) =>
        state is IncidentState.MaintenanceScheduled or IncidentState.MaintenanceInProgress or IncidentState.MaintenanceCompleted;

    public static string ToDisplay(this ServiceHealth health) => health switch
    {
        ServiceHealth.Operational => "Operational",
        ServiceHealth.Maintenance => "Maintenance",
        ServiceHealth.Degraded => "Degraded performance",
        ServiceHealth.PartialOutage => "Partial outage",
        ServiceHealth.MajorOutage => "Major outage",
        _ => "Unknown",
    };

    public static string ToDisplay(this IncidentState state) => state switch
    {
        IncidentState.Investigating => "Investigating",
        IncidentState.Identified => "Identified",
        IncidentState.Monitoring => "Monitoring",
        IncidentState.Resolved => "Resolved",
        IncidentState.MaintenanceScheduled => "Scheduled",
        IncidentState.MaintenanceInProgress => "In progress",
        IncidentState.MaintenanceCompleted => "Completed",
        _ => "Unknown",
    };
}
