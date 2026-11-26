using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

public sealed class SqliteStatusStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));

    private SqliteStatusStore NewStore(int maxEvents = 5000) => new(
        Options.Create(new StatusRelayOptions { MaxEvents = maxEvents }),
        new DataFolder(_folder),
        NullLogger<SqliteStatusStore>.Instance);

    private static StatusEvent Event(string source, string title, DateTimeOffset at, ServiceHealth impact = ServiceHealth.Degraded) =>
        new() { SourceId = source, SourceName = source, Title = title, At = at, Impact = impact };

    [Fact]
    public async Task State_and_events_survive_a_restart()
    {
        var store = NewStore();
        await store.InitializeAsync(CancellationToken.None);
        await store.SaveSourceAsync(new SourceState
        {
            SourceId = "gh",
            Name = "GitHub",
            Snapshot = new SourceSnapshot
            {
                Overall = ServiceHealth.Degraded,
                Incidents =
                [
                    new IncidentInfo
                    {
                        ExternalId = "a",
                        Title = "Slow",
                        State = IncidentState.Identified,
                        Updates = [new IncidentUpdate(DateTimeOffset.Parse("2026-10-30T09:00:00Z"), IncidentState.Identified, "Found it.")],
                    },
                ],
            },
        }, CancellationToken.None);
        await store.AppendEventsAsync([Event("gh", "Slow", DateTimeOffset.UtcNow)], CancellationToken.None);

        var reopened = NewStore();
        await reopened.InitializeAsync(CancellationToken.None);

        var state = Assert.Single(reopened.GetSources());
        Assert.Equal(ServiceHealth.Degraded, state.Snapshot!.Overall);
        var incident = state.Snapshot.Incidents.Single();
        Assert.Equal(IncidentState.Identified, incident.State);
        Assert.Equal("Found it.", Assert.Single(incident.Updates).Message);
        Assert.Equal("Slow", Assert.Single(reopened.GetEvents(10)).Title);
    }

    [Fact]
    public async Task Saving_a_source_again_replaces_it_and_ids_ignore_case()
    {
        var store = NewStore();
        await store.SaveSourceAsync(new SourceState { SourceId = "gh", Name = "Old" }, CancellationToken.None);
        await store.SaveSourceAsync(new SourceState { SourceId = "GH", Name = "New" }, CancellationToken.None);

        Assert.Equal("New", Assert.Single(store.GetSources()).Name);
        Assert.Equal("New", store.GetSource("gH")!.Name);
        Assert.Null(store.GetSource("missing"));
    }

    [Fact]
    public async Task Removed_sources_are_forgotten()
    {
        var store = NewStore();
        await store.SaveSourceAsync(new SourceState { SourceId = "a", Name = "A" }, CancellationToken.None);
        await store.SaveSourceAsync(new SourceState { SourceId = "b", Name = "B" }, CancellationToken.None);

        await store.RemoveSourcesExceptAsync(["b"], CancellationToken.None);

        Assert.Equal("b", Assert.Single(store.GetSources()).SourceId);
    }

    [Fact]
    public async Task Event_history_is_capped_and_newest_first()
    {
        var store = NewStore(maxEvents: 100);
        var start = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
        await store.AppendEventsAsync(Enumerable.Range(0, 150).Select(i => Event("s", $"E{i}", start.AddMinutes(i))).ToList(), CancellationToken.None);

        var kept = store.GetEvents(1000);
        Assert.Equal(100, kept.Count);
        Assert.Equal("E149", kept[0].Title);
        Assert.Equal("E50", kept[^1].Title);
    }

    [Fact]
    public async Task History_filters_by_source_date_and_severity()
    {
        var store = NewStore();
        var day = DateTimeOffset.Parse("2026-10-30T12:00:00Z");
        await store.AppendEventsAsync(
        [
            Event("a", "a-early-minor", day.AddDays(-5)),
            Event("a", "a-maintenance", day, ServiceHealth.Maintenance),
            Event("a", "a-major", day, ServiceHealth.MajorOutage),
            Event("b", "b-minor", day),
        ], CancellationToken.None);

        string[] Titles(IEnumerable<StatusEvent> events) => events.Select(e => e.Title).OrderBy(t => t).ToArray();

        Assert.Equal(["a-early-minor", "a-maintenance", "a-major"], Titles(store.GetEvents(100, "A")));
        Assert.Equal(["a-early-minor"], Titles(store.GetEvents(100, to: day.AddDays(-1))));
        Assert.Equal(["a-maintenance", "a-major", "b-minor"], Titles(store.GetEvents(100, from: day.AddDays(-1))));
        Assert.Equal(["a-early-minor", "a-major", "b-minor"], Titles(store.GetEvents(100, minimumImpact: ServiceHealth.Degraded)));
        Assert.Equal(["a-major"], Titles(store.GetEvents(100, "a", day.AddDays(-1), day.AddDays(1), ServiceHealth.Degraded)));
    }

    [Fact]
    public async Task Files_from_earlier_versions_are_imported_once_and_kept()
    {
        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(Path.Combine(_folder, "state.json"), """
            [{ "sourceId": "gh", "name": "GitHub", "consecutiveFailures": 1,
               "snapshot": { "overall": "Degraded", "incidents": [{ "externalId": "a", "title": "Slow", "state": "Identified" }] } }]
            """);
        await File.WriteAllLinesAsync(Path.Combine(_folder, "events.jsonl"),
        [
            """{ "id": "11111111-1111-1111-1111-111111111111", "at": "2026-10-30T10:00:00Z", "sourceId": "gh", "sourceName": "GitHub", "kind": "IncidentOpened", "title": "Slow", "impact": "Degraded" }""",
            "this line is damaged",
        ]);

        var store = NewStore();
        await store.InitializeAsync(CancellationToken.None);

        var state = Assert.Single(store.GetSources());
        Assert.Equal(1, state.ConsecutiveFailures);
        Assert.Equal("Slow", state.Snapshot!.Incidents.Single().Title);
        var imported = Assert.Single(store.GetEvents(10));
        Assert.Equal(StatusEventKind.IncidentOpened, imported.Kind);
        Assert.Equal(DateTimeOffset.Parse("2026-10-30T10:00:00Z"), imported.At);

        Assert.False(File.Exists(Path.Combine(_folder, "state.json")));
        Assert.True(File.Exists(Path.Combine(_folder, "state.json.imported")));
        Assert.True(File.Exists(Path.Combine(_folder, "events.jsonl.imported")));

        // A restart must not import again or lose anything.
        var reopened = NewStore();
        await reopened.InitializeAsync(CancellationToken.None);
        Assert.Single(reopened.GetEvents(10));
    }

    [Fact]
    public async Task A_damaged_state_file_does_not_stop_startup()
    {
        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(Path.Combine(_folder, "state.json"), "{ not json");

        var store = NewStore();
        await store.InitializeAsync(CancellationToken.None);

        Assert.Empty(store.GetSources());
    }

    [Fact]
    public async Task Concurrent_writes_and_reads_do_not_fail()
    {
        var store = NewStore();
        var work = Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
        {
            await store.SaveSourceAsync(new SourceState { SourceId = $"s{i % 8}", Name = "S" }, CancellationToken.None);
            await store.AppendEventsAsync([Event($"s{i % 8}", $"E{i}", DateTimeOffset.UtcNow)], CancellationToken.None);
            store.GetSources();
            store.GetEvents(10);
        }));
        await Task.WhenAll(work);

        Assert.Equal(8, store.GetSources().Count);
        Assert.Equal(40, store.GetEvents(100).Count);
    }

    public void Dispose()
    {
        // Pooled connections keep the database file open, which blocks the delete on Windows.
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
