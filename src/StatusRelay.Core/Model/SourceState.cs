namespace StatusRelay.Core.Model;

/// <summary>What StatusRelay currently knows about one configured source. Persisted between restarts.</summary>
public sealed record SourceState
{
    public required string SourceId { get; init; }
    public required string Name { get; init; }

    /// <summary>The adapter type actually used (resolved from "auto" when detection is on).</summary>
    public string? ResolvedType { get; init; }
    public string? Url { get; init; }

    public SourceSnapshot? Snapshot { get; init; }
    public DateTimeOffset? LastCheckedAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string? LastError { get; init; }
    public int ConsecutiveFailures { get; init; }

    /// <summary>When each currently open incident was first seen, keyed by external id.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> FirstSeen { get; init; } = new Dictionary<string, DateTimeOffset>();

    /// <summary>True when the last few polls failed, so the data shown may be stale.</summary>
    public bool IsFailing => ConsecutiveFailures >= 3;
}
