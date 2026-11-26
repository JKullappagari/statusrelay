namespace StatusRelay.Core.Model;

public enum StatusEventKind
{
    IncidentOpened,
    IncidentUpdated,
    IncidentResolved,
    MaintenanceScheduled,
    MaintenanceStarted,
    MaintenanceCompleted,
    ComponentChanged,
    SourceFailing,
    SourceRecovered,
    PageChanged,
    AdvisoryAlert,
    AdvisoryDigest,
}

/// <summary>
/// A change detected between two polls. Events are what notification channels will relay,
/// and they form the dashboard's history.
/// </summary>
public sealed record StatusEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset At { get; init; }
    public required string SourceId { get; init; }
    public required string SourceName { get; init; }
    public StatusEventKind Kind { get; init; }
    public string? IncidentId { get; init; }
    public required string Title { get; init; }
    public IncidentState State { get; init; }
    public ServiceHealth Impact { get; init; }
    public string? Message { get; init; }
    public string? Url { get; init; }

    /// <summary>Components this event is about. Channels can filter on them.</summary>
    public IReadOnlyList<string> Components { get; init; } = [];
}
