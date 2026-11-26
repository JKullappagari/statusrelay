namespace StatusRelay.Core.Model;

/// <summary>Status of one component (a product, region or service) on a provider's status page.</summary>
public sealed record ComponentState(string Name, string? Group, ServiceHealth Health)
{
    public string FullName => string.IsNullOrEmpty(Group) ? Name : $"{Group} / {Name}";
}

/// <summary>One posted update on an incident. State is Unknown when the provider does not give one.</summary>
public sealed record IncidentUpdate(DateTimeOffset? At, IncidentState State, string? Message);

/// <summary>An incident or maintenance window as reported by a provider, in normalised form.</summary>
public sealed record IncidentInfo
{
    /// <summary>The provider's own identifier, stable across polls.</summary>
    public required string ExternalId { get; init; }
    public required string Title { get; init; }
    public IncidentState State { get; init; } = IncidentState.Unknown;
    public ServiceHealth Impact { get; init; } = ServiceHealth.Unknown;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? ScheduledFor { get; init; }
    public DateTimeOffset? ScheduledUntil { get; init; }
    public string? LatestMessage { get; init; }
    public string? Url { get; init; }
    public IReadOnlyList<string> AffectedComponents { get; init; } = [];

    /// <summary>Updates the provider has posted, newest first. Empty when the source only gives the latest message.</summary>
    public IReadOnlyList<IncidentUpdate> Updates { get; init; } = [];

    public bool IsMaintenance => State.IsMaintenance();
}

/// <summary>Everything one poll of a source returned, already normalised.</summary>
public sealed record SourceSnapshot
{
    public ServiceHealth Overall { get; init; } = ServiceHealth.Unknown;
    public string? Description { get; init; }
    public IReadOnlyList<ComponentState> Components { get; init; } = [];

    /// <summary>Open incidents and current or upcoming maintenance. Closed items are left out.</summary>
    public IReadOnlyList<IncidentInfo> Incidents { get; init; } = [];

    /// <summary>The visible text of a watched page. Only page-change sources have one.</summary>
    public string? PageText { get; init; }
}
