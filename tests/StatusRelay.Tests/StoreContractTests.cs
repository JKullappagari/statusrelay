using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using StatusRelay.Core.Advisories;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>
/// The same behaviour on every database. PostgreSQL and SQL Server run when STATUSRELAY_TEST_POSTGRES
/// and STATUSRELAY_TEST_SQLSERVER hold connection strings, as they do in CI. Each test gets its own schema or database.
/// </summary>
public sealed class StoreContractTests : IDisposable
{
    private static readonly string? PostgresConnection = Environment.GetEnvironmentVariable("STATUSRELAY_TEST_POSTGRES");
    private static readonly string? SqlServerConnection = Environment.GetEnvironmentVariable("STATUSRELAY_TEST_SQLSERVER");

    public static TheoryData<string> Databases()
    {
        var data = new TheoryData<string> { "sqlite" };
        if (!string.IsNullOrWhiteSpace(PostgresConnection)) data.Add("postgres");
        if (!string.IsNullOrWhiteSpace(SqlServerConnection)) data.Add("sqlserver");
        return data;
    }

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _schema = "t" + Guid.NewGuid().ToString("N");
    private bool _usedPostgres;
    private bool _usedSqlServer;

    private static readonly CancellationToken None = CancellationToken.None;

    private SqlStatusStore Store(string database, int maxEvents = 5000)
    {
        if (database == "sqlite")
        {
            return new SqliteStatusStore(Options.Create(new StatusRelayOptions { MaxEvents = maxEvents }), new DataFolder(_folder), NullLogger<SqliteStatusStore>.Instance);
        }

        if (database == "sqlserver")
        {
            if (!_usedSqlServer)
            {
                using var admin = new SqlConnection(SqlServerConnection);
                admin.Open();
                using var create = new SqlCommand($"CREATE DATABASE {_schema}", admin);
                create.ExecuteNonQuery();
                _usedSqlServer = true;
            }
            var server = new StatusRelayOptions { MaxEvents = maxEvents };
            server.Database.ConnectionString = new SqlConnectionStringBuilder(SqlServerConnection) { InitialCatalog = _schema }.ToString();
            return new SqlServerStatusStore(Options.Create(server));
        }

        if (!_usedPostgres)
        {
            using var admin = new NpgsqlConnection(PostgresConnection);
            admin.Open();
            using var create = new NpgsqlCommand($"CREATE SCHEMA {_schema}", admin);
            create.ExecuteNonQuery();
            _usedPostgres = true;
        }
        var options = new StatusRelayOptions { MaxEvents = maxEvents };
        options.Database.ConnectionString = new NpgsqlConnectionStringBuilder(PostgresConnection) { SearchPath = _schema }.ToString();
        return new PostgresStatusStore(Options.Create(options));
    }

    private static StatusEvent Event(string source, string title, DateTimeOffset at, ServiceHealth impact = ServiceHealth.Degraded) =>
        new() { SourceId = source, SourceName = source, Title = title, At = at, Impact = impact };

    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-10-30T12:00:00Z");

    [Theory, MemberData(nameof(Databases))]
    public async Task State_and_events_survive_a_restart_and_nothing_is_lost_in_the_json(string db)
    {
        var store = Store(db);
        await store.InitializeAsync(None);
        await store.SaveSourceAsync(new SourceState
        {
            SourceId = "GH",
            Name = "GitHub 🙂 'quoted' \"text\"",
            Snapshot = new SourceSnapshot
            {
                Overall = ServiceHealth.Degraded,
                Incidents = [new IncidentInfo { ExternalId = "a", Title = "Slow", State = IncidentState.Identified, Updates = [new IncidentUpdate(Noon, IncidentState.Identified, "Found it.")] }],
            },
        }, None);
        await store.AppendEventsAsync([Event("GH", "Slow", Noon) with { Components = ["API"] }], None);

        var reopened = Store(db);
        var state = Assert.Single(reopened.GetSources());
        Assert.Equal("GitHub 🙂 'quoted' \"text\"", state.Name);
        Assert.Equal("Found it.", state.Snapshot!.Incidents.Single().Updates.Single().Message);
        var e = Assert.Single(reopened.GetEvents(10));
        Assert.Equal(Noon, e.At);
        Assert.Equal(new[] { "API" }, e.Components);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Saving_again_replaces_and_ids_ignore_case(string db)
    {
        var store = Store(db);
        await store.SaveSourceAsync(new SourceState { SourceId = "gh", Name = "Old" }, None);
        await store.SaveSourceAsync(new SourceState { SourceId = "GH", Name = "New" }, None);

        Assert.Equal("New", Assert.Single(store.GetSources()).Name);
        Assert.Equal("New", store.GetSource("gH")!.Name);
        Assert.Null(store.GetSource("missing"));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Removed_sources_are_forgotten(string db)
    {
        var store = Store(db);
        await store.SaveSourceAsync(new SourceState { SourceId = "a", Name = "A" }, None);
        await store.SaveSourceAsync(new SourceState { SourceId = "b", Name = "B" }, None);

        await store.RemoveSourcesExceptAsync(["B"], None);

        Assert.Equal("b", Assert.Single(store.GetSources()).SourceId);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Event_history_is_capped_and_newest_first_even_with_equal_times(string db)
    {
        var store = Store(db, maxEvents: 100);
        await store.AppendEventsAsync(Enumerable.Range(0, 150).Select(i => Event("s", $"E{i}", Noon.AddMinutes(i))).ToList(), None);

        var kept = store.GetEvents(1000);
        Assert.Equal(100, kept.Count);
        Assert.Equal("E149", kept[0].Title);
        Assert.Equal("E50", kept[^1].Title);

        await store.AppendEventsAsync([Event("s", "First", Noon.AddDays(1)), Event("s", "Second", Noon.AddDays(1))], None);
        Assert.Equal("Second", store.GetEvents(1)[0].Title);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task The_same_event_is_stored_once(string db)
    {
        var store = Store(db);
        var e = Event("s", "Once", Noon);
        await store.AppendEventsAsync([e], None);
        await store.AppendEventsAsync([e], None);
        Assert.Single(store.GetEvents(10));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task History_filters_by_source_date_and_severity(string db)
    {
        var store = Store(db);
        await store.AppendEventsAsync(
        [
            Event("a", "a-early-minor", Noon.AddDays(-5)),
            Event("a", "a-maintenance", Noon, ServiceHealth.Maintenance),
            Event("a", "a-major", Noon, ServiceHealth.MajorOutage),
            Event("b", "b-minor", Noon),
        ], None);

        string[] Titles(IEnumerable<StatusEvent> events) => events.Select(e => e.Title).OrderBy(t => t).ToArray();

        Assert.Equal(["a-early-minor", "a-maintenance", "a-major"], Titles(store.GetEvents(100, "A")));
        Assert.Equal(["a-early-minor"], Titles(store.GetEvents(100, to: Noon.AddDays(-1))));
        Assert.Equal(["a-maintenance", "a-major", "b-minor"], Titles(store.GetEvents(100, from: Noon.AddDays(-1))));
        Assert.Equal(["a-early-minor", "a-major", "b-minor"], Titles(store.GetEvents(100, minimumImpact: ServiceHealth.Degraded)));
        Assert.Equal(["a-major"], Titles(store.GetEvents(100, "a", Noon.AddDays(-1), Noon.AddDays(1), ServiceHealth.Degraded)));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Concurrent_writes_and_reads_do_not_fail(string db)
    {
        var store = Store(db);
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
        {
            await store.SaveSourceAsync(new SourceState { SourceId = $"s{i % 8}", Name = "S" }, None);
            await store.AppendEventsAsync([Event($"s{i % 8}", $"E{i}", DateTimeOffset.UtcNow)], None);
            store.GetSources();
            store.GetEvents(10);
        })));

        Assert.Equal(8, store.GetSources().Count);
        Assert.Equal(40, store.GetEvents(100).Count);
    }

    private static QueuedNotification Queue(StatusEvent e, string channel, DateTimeOffset at, DateTimeOffset? notBefore = null, bool digest = false) =>
        new(e.Id, channel, at, notBefore ?? at, digest);

    [Theory, MemberData(nameof(Databases))]
    public async Task The_delivery_log_prevents_duplicates_and_respects_hold_times(string db)
    {
        var store = Store(db);
        var first = Event("s", "First", Noon);
        var held = Event("s", "Held", Noon);
        await store.AppendEventsAsync([first, held], None);
        await store.EnqueueAsync([Queue(first, "Ops", Noon), Queue(first, "OPS", Noon), Queue(held, "ops", Noon, Noon.AddHours(1), digest: true)], None);

        var due = store.GetDue("ops", Noon, 100);
        Assert.Equal("First", Assert.Single(due).Event.Title);
        Assert.False(due[0].IsDigest);
        Assert.Equal(0, due[0].Attempts);

        var later = store.GetDue("OPS", Noon.AddHours(1), 100);
        Assert.Equal(2, later.Count);
        Assert.True(later.Single(d => d.Event.Title == "Held").IsDigest);
        Assert.Equal(2, store.GetSummary("ops").Pending);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Delivery_outcomes_are_recorded(string db)
    {
        var store = Store(db);
        var sent = Event("s", "Sent", Noon);
        var failed = Event("s", "Failed", Noon);
        var retry = Event("s", "Retry", Noon);
        await store.AppendEventsAsync([sent, failed, retry], None);
        await store.EnqueueAsync([Queue(sent, "c", Noon), Queue(failed, "c", Noon), Queue(retry, "c", Noon)], None);

        await store.MarkSentAsync("c", [sent.Id], Noon, None);
        await store.MarkFailedAsync("c", [failed.Id], 1, "Gone.", Noon.AddMinutes(1), None);
        await store.PostponeAsync("c", [retry.Id], 2, "Down.", Noon.AddHours(1), None);

        var summary = store.GetSummary("c");
        Assert.Equal(1, summary.Pending);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(Noon, summary.LastSentAt);
        Assert.Equal("Down.", summary.LastError);

        Assert.Empty(store.GetDue("c", Noon.AddMinutes(30), 10));
        var due = Assert.Single(store.GetDue("c", Noon.AddHours(1), 10));
        Assert.Equal(2, due.Attempts);

        var empty = store.GetSummary("nothing");
        Assert.Equal(0, empty.Pending);
        Assert.Null(empty.LastSentAt);
        Assert.Null(empty.LastError);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Old_deliveries_expire_and_are_pruned(string db)
    {
        var store = Store(db);
        var e = Event("s", "Old", Noon);
        await store.AppendEventsAsync([e], None);
        await store.EnqueueAsync([Queue(e, "c", Noon)], None);

        await store.ExpireAsync(Noon.AddDays(-1), None);
        Assert.Equal(1, store.GetSummary("c").Pending);

        await store.ExpireAsync(Noon.AddDays(1), None);
        Assert.Equal(0, store.GetSummary("c").Pending);

        await store.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(1), None);
        await store.EnqueueAsync([Queue(e, "c", Noon)], None);
        Assert.Equal(1, store.GetSummary("c").Pending); // the old row is gone, so this counts as new
    }

    private static SecurityAdvisory Cve(string id, string severity = "Critical", string description = "Some flaw", bool exploited = false, string source = "NVD", double? score = 9.8, string? keyword = null) => new()
    {
        CveId = id,
        Source = source,
        Severity = severity,
        Description = description,
        Score = score,
        IsExploited = exploited,
        Keyword = keyword,
        PublishedAt = Noon,
    };

    [Theory, MemberData(nameof(Databases))]
    public async Task Advisories_merge_across_feeds_and_report_what_is_news(string db)
    {
        var store = Store(db);
        var first = await store.SaveAdvisoriesAsync([Cve("CVE-1", description: "From NVD")], None);
        Assert.True(first.Single().IsNew);

        var repeat = await store.SaveAdvisoriesAsync([Cve("CVE-1", description: "From NVD")], None);
        Assert.False(repeat.Single().IsNew);
        Assert.False(repeat.Single().BecameExploited);

        var kev = await store.SaveAdvisoriesAsync([new SecurityAdvisory { CveId = "CVE-1", Source = "KEV", Description = "From KEV", IsExploited = true }], None);
        Assert.True(kev.Single().BecameExploited);

        var merged = Assert.Single(store.GetAdvisories(10));
        Assert.True(merged.IsExploited);
        Assert.Equal(9.8, merged.Score);
        Assert.Equal("From NVD", merged.Description);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Advisories_filter_and_pin_keyword_matches(string db)
    {
        var store = Store(db);
        await store.SaveAdvisoriesAsync(
        [
            Cve("CVE-1", description: "Ruby thing"),
            Cve("CVE-2", severity: "High", description: "PHP 100% thing", keyword: "PHP"),
            Cve("CVE-3", description: "Other", exploited: true),
        ], None);

        Assert.Equal("CVE-2", store.GetAdvisories(10)[0].CveId);
        Assert.Equal(new[] { "CVE-2" }, store.GetAdvisories(10, severity: "high").Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-1" }, store.GetAdvisories(10, keyword: "RUBY").Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-3" }, store.GetAdvisories(10, exploitedOnly: true).Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-2" }, store.GetAdvisories(10, keyword: "100%").Select(a => a.CveId));
        Assert.Equal(new[] { "CVE-3" }, store.GetAdvisories(10, keyword: "cve-3").Select(a => a.CveId));
        Assert.Empty(store.GetAdvisories(10, keyword: "1%0"));
        Assert.Empty(store.GetAdvisories(10, keyword: "RUB_"));
        Assert.Empty(store.GetAdvisories(10, keyword: "[R]uby"));
        Assert.Empty(store.GetAdvisories(10, from: Noon.AddDays(1)));
        Assert.Equal(3, store.GetAdvisories(10, to: Noon.AddDays(1)).Count);

        Assert.Equal(3, store.GetUndigested().Count);
        await store.MarkDigestedAsync(["CVE-1"], None);
        Assert.Equal(2, store.GetUndigested().Count);

        await store.PruneAdvisoriesAsync(Noon.AddDays(1), None);
        Assert.Empty(store.GetAdvisories(10));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Only_one_copy_holds_the_lease_until_it_runs_out(string db)
    {
        var store = Store(db);
        var duration = TimeSpan.FromSeconds(30);

        Assert.True(await store.TryHoldLeaseAsync("a", duration, None, Noon));
        Assert.False(await store.TryHoldLeaseAsync("b", duration, None, Noon.AddSeconds(10)));

        // Renewing moves the expiry on, to 50 s.
        Assert.True(await store.TryHoldLeaseAsync("a", duration, None, Noon.AddSeconds(20)));
        Assert.False(await Store(db).TryHoldLeaseAsync("b", duration, None, Noon.AddSeconds(45)));

        // Once it runs out, the other copy takes over, and the first can't take it back.
        Assert.True(await store.TryHoldLeaseAsync("b", duration, None, Noon.AddSeconds(51)));
        Assert.False(await store.TryHoldLeaseAsync("a", duration, None, Noon.AddSeconds(60)));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task The_lease_is_timed_by_the_database_clock(string db)
    {
        var store = Store(db);
        var duration = TimeSpan.FromSeconds(30);

        // A copy whose clock is an hour behind took the lease; by the database's clock it ran out long ago.
        Assert.True(await store.TryHoldLeaseAsync("behind", duration, None, DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.True(await store.TryHoldLeaseAsync("b", duration, None));

        // The expiry written is the database's now plus the duration, in milliseconds (not seconds or ticks).
        var expiry = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(store.GetSetting("active-instance")!.Split('|')[0]));
        Assert.InRange(expiry - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(35));

        // A copy whose clock is an hour ahead took it; by the database's clock it is still current.
        Assert.True(await Store(db).TryHoldLeaseAsync("ahead", duration, None, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.False(await store.TryHoldLeaseAsync("b", duration, None));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Two_copies_updating_one_source_at_once_lose_nothing(string db)
    {
        // Two stores on one database stand in for two copies. Each adds one to the count many times, all at once;
        // without the per-source lock both would read the same old count and one addition would be lost.
        var copies = new[] { Store(db), Store(db) };
        const int each = 20;

        await Task.WhenAll(copies.Select(copy => Task.Run(async () =>
        {
            for (var i = 0; i < each; i++)
                await copy.UpdateSourceAsync("hook", previous =>
                {
                    var count = previous?.ConsecutiveFailures ?? 0;
                    Thread.Sleep(1); // widen the gap between reading and saving
                    return new SourceState { SourceId = "hook", Name = "Hook", ConsecutiveFailures = count + 1 };
                }, None);
        })));

        Assert.Equal(2 * each, Store(db).GetSource("hook")!.ConsecutiveFailures);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Settings_are_kept_and_replaced(string db)
    {
        var store = Store(db);
        Assert.Null(store.GetSetting("k"));
        await store.SetSettingAsync("k", "one", None);
        await store.SetSettingAsync("k", "two", None);
        Assert.Equal("two", Store(db).GetSetting("k"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
        if (_usedSqlServer)
        {
            SqlConnection.ClearAllPools();
            using var admin = new SqlConnection(SqlServerConnection);
            admin.Open();
            using var drop = new SqlCommand($"ALTER DATABASE {_schema} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {_schema}", admin);
            drop.ExecuteNonQuery();
        }
        if (_usedPostgres)
        {
            NpgsqlConnection.ClearAllPools();
            using var admin = new NpgsqlConnection(PostgresConnection);
            admin.Open();
            using var drop = new NpgsqlCommand($"DROP SCHEMA {_schema} CASCADE", admin);
            drop.ExecuteNonQuery();
        }
    }
}
