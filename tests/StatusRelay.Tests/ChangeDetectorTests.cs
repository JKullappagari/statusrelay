using StatusRelay.Core.Model;
using StatusRelay.Core.Polling;
using Xunit;

namespace StatusRelay.Tests;

public class ChangeDetectorTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-10-30T09:00:00Z");
    private static readonly DateTimeOffset T1 = T0.AddMinutes(5);

    private static IncidentInfo Incident(string id, IncidentState state, DateTimeOffset? updated = null, string? message = null) => new()
    {
        ExternalId = id,
        Title = "Incident " + id,
        State = state,
        Impact = state.IsMaintenance() ? ServiceHealth.Maintenance : ServiceHealth.Degraded,
        UpdatedAt = updated,
        LatestMessage = message,
    };

    private static SourceSnapshot Snapshot(params IncidentInfo[] incidents) => new() { Overall = ServiceHealth.Operational, Incidents = incidents };

    private static IReadOnlyList<StatusEvent> Compare(SourceSnapshot? before, SourceSnapshot after) =>
        ChangeDetector.Compare("gh", "GitHub", before, null, after, T1).Events;

    [Fact]
    public void First_poll_records_a_baseline_without_events()
    {
        var result = ChangeDetector.Compare("gh", "GitHub", null, null, Snapshot(Incident("a", IncidentState.Investigating)), T0);
        Assert.Empty(result.Events);
        Assert.Equal(T0, result.FirstSeen["a"]);
    }

    [Fact]
    public void New_incident_raises_opened()
    {
        var events = Compare(Snapshot(), Snapshot(Incident("a", IncidentState.Investigating)));
        var e = Assert.Single(events);
        Assert.Equal(StatusEventKind.IncidentOpened, e.Kind);
        Assert.Equal("gh", e.SourceId);
        Assert.Equal("a", e.IncidentId);
    }

    [Fact]
    public void State_change_raises_updated()
    {
        var events = Compare(Snapshot(Incident("a", IncidentState.Investigating)), Snapshot(Incident("a", IncidentState.Identified)));
        Assert.Equal(StatusEventKind.IncidentUpdated, Assert.Single(events).Kind);
    }

    [Fact]
    public void New_message_with_same_state_raises_updated()
    {
        var events = Compare(
            Snapshot(Incident("a", IncidentState.Investigating, T0, "first")),
            Snapshot(Incident("a", IncidentState.Investigating, T1, "second")));
        Assert.Equal("second", Assert.Single(events).Message);
    }

    [Fact]
    public void Unchanged_incident_raises_nothing()
    {
        var incident = Incident("a", IncidentState.Monitoring, T0, "same");
        Assert.Empty(Compare(Snapshot(incident), Snapshot(incident)));
    }

    [Fact]
    public void Disappearing_incident_raises_resolved()
    {
        var e = Assert.Single(Compare(Snapshot(Incident("a", IncidentState.Monitoring)), Snapshot()));
        Assert.Equal(StatusEventKind.IncidentResolved, e.Kind);
        Assert.Equal(IncidentState.Resolved, e.State);
    }

    [Fact]
    public void Maintenance_lifecycle_is_reported()
    {
        var scheduled = Compare(Snapshot(), Snapshot(Incident("m", IncidentState.MaintenanceScheduled)));
        Assert.Equal(StatusEventKind.MaintenanceScheduled, Assert.Single(scheduled).Kind);

        var started = Compare(Snapshot(Incident("m", IncidentState.MaintenanceScheduled)), Snapshot(Incident("m", IncidentState.MaintenanceInProgress)));
        Assert.Equal(StatusEventKind.MaintenanceStarted, Assert.Single(started).Kind);

        var completed = Compare(Snapshot(Incident("m", IncidentState.MaintenanceInProgress)), Snapshot());
        Assert.Equal(StatusEventKind.MaintenanceCompleted, Assert.Single(completed).Kind);
    }

    [Fact]
    public void First_seen_time_is_kept_across_polls()
    {
        var first = ChangeDetector.Compare("gh", "GitHub", Snapshot(), null, Snapshot(Incident("a", IncidentState.Investigating)), T0);
        var second = ChangeDetector.Compare("gh", "GitHub", Snapshot(Incident("a", IncidentState.Investigating)), first.FirstSeen, Snapshot(Incident("a", IncidentState.Identified)), T1);
        Assert.Equal(T0, second.FirstSeen["a"]);
    }

    [Fact]
    public void Component_changes_are_reported_and_summarised_when_many()
    {
        static SourceSnapshot WithComponents(ServiceHealth health, int count) => new()
        {
            Components = Enumerable.Range(1, count).Select(i => new ComponentState($"C{i}", null, health)).ToList(),
        };

        var few = Compare(WithComponents(ServiceHealth.Operational, 2), WithComponents(ServiceHealth.Degraded, 2));
        Assert.Equal(2, few.Count);
        Assert.All(few, e => Assert.Equal(StatusEventKind.ComponentChanged, e.Kind));

        var many = Compare(WithComponents(ServiceHealth.Operational, 12), WithComponents(ServiceHealth.MajorOutage, 12));
        var summary = Assert.Single(many);
        Assert.Equal("12 components changed status", summary.Title);
        Assert.Equal(ServiceHealth.MajorOutage, summary.Impact);
    }
}
