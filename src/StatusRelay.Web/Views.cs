using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Storage;

namespace StatusRelay.Web;

public sealed record DetectRequest(string? Url);

/// <summary>A source as the dashboard shows it: configuration plus the latest known state.</summary>
public sealed record SourceView
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Url { get; init; }
    public string? Type { get; init; }
    public ServiceHealth Health { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? LastCheckedAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string? LastError { get; init; }
    public bool IsFailing { get; init; }
    public bool Pending { get; init; }
    public int ComponentCount { get; init; }
    public IReadOnlyList<ComponentState> AffectedComponents { get; init; } = [];
    public IReadOnlyList<ComponentState>? Components { get; init; }
    public IReadOnlyList<IncidentInfo> Incidents { get; init; } = [];

    public static SourceView From(SourceDefinition def, SourceState? state, bool includeComponents = false)
    {
        var snapshot = state?.Snapshot;
        var components = snapshot?.Components ?? [];
        return new SourceView
        {
            Id = def.EffectiveId,
            Name = string.IsNullOrWhiteSpace(def.Name) ? def.EffectiveId : def.Name,
            Url = def.Url,
            Type = state?.ResolvedType ?? def.Type,
            Health = state is { IsFailing: true } || snapshot is null ? ServiceHealth.Unknown : snapshot.Overall,
            Description = snapshot?.Description,
            LastCheckedAt = state?.LastCheckedAt,
            LastSuccessAt = state?.LastSuccessAt,
            LastError = state?.ConsecutiveFailures > 0 ? state.LastError : null,
            IsFailing = state?.IsFailing ?? false,
            Pending = state is null,
            ComponentCount = components.Count,
            AffectedComponents = components.Where(c => c.Health > ServiceHealth.Operational).OrderByDescending(c => c.Health).Take(20).ToList(),
            Components = includeComponents ? components : null,
            Incidents = snapshot?.Incidents ?? [],
        };
    }
}

public sealed record IncidentView(string SourceId, string SourceName, IncidentInfo Incident);

/// <summary>A notification channel as the dashboard shows it. Never carries its address or settings, which hold secrets.</summary>
public sealed record ChannelView
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public bool Enabled { get; init; }
    public string? Problem { get; init; }
    public int Pending { get; init; }
    public int Failed { get; init; }
    public DateTimeOffset? LastSentAt { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }

    public static ChannelView From(ChannelDefinition channel, ChannelRegistry registry, INotificationLog log)
    {
        var summary = log.GetSummary(channel.EffectiveId);
        return new ChannelView
        {
            Id = channel.EffectiveId,
            Name = string.IsNullOrWhiteSpace(channel.Name) ? channel.EffectiveId : channel.Name,
            Type = channel.Type,
            Enabled = channel.Enabled,
            Problem = channel.Enabled ? registry.FindProblem(channel) : null,
            Pending = summary.Pending,
            Failed = summary.Failed,
            LastSentAt = summary.LastSentAt,
            LastError = summary.LastError,
            LastErrorAt = summary.LastErrorAt,
        };
    }
}

/// <summary>Healthy while the poller has data; degraded when every source is failing.</summary>
public sealed class PollerHealthCheck(IStatusStore store, IOptionsMonitor<StatusRelayOptions> options, StatusRelay.Core.Polling.InstanceLease? lease = null) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var configured = options.CurrentValue.Sources.Count(s => s.Enabled);
        var states = store.GetSources();
        var failing = states.Count(s => s.IsFailing);
        // A copy on standby is healthy: it serves the dashboard and is ready to take over.
        var data = new Dictionary<string, object> { ["configured"] = configured, ["checked"] = states.Count, ["failing"] = failing, ["active"] = lease?.IsActive ?? true };

        return Task.FromResult(configured > 0 && states.Count > 0 && failing == states.Count
            ? HealthCheckResult.Degraded("All sources are failing.", data: data)
            : HealthCheckResult.Healthy($"{states.Count} of {configured} sources checked, {failing} failing.", data));
    }
}
