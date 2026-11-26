using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Storage;

/// <summary>
/// Default store: one SQLite file (statusrelay.db) in the data folder, with nothing to set up.
/// On first start, state.json and events.jsonl from earlier versions are imported and renamed.
/// </summary>
public sealed class SqliteStatusStore : SqlStatusStore
{
    private const int SchemaVersion = 3;

    private const string Schema = """
        CREATE TABLE sources (
            source_id  TEXT PRIMARY KEY COLLATE NOCASE,
            state_json TEXT NOT NULL
        );
        CREATE TABLE events (
            id         TEXT PRIMARY KEY,
            at_ms      INTEGER NOT NULL,
            source_id  TEXT NOT NULL COLLATE NOCASE,
            impact     INTEGER NOT NULL,
            event_json TEXT NOT NULL
        );
        CREATE INDEX ix_events_at ON events (at_ms);
        CREATE INDEX ix_events_source_at ON events (source_id, at_ms);
        """;

    private const string NotificationsSchema = """
        CREATE TABLE notifications (
            event_id      TEXT NOT NULL,
            channel_id    TEXT NOT NULL COLLATE NOCASE,
            status        TEXT NOT NULL,
            is_digest     INTEGER NOT NULL,
            queued_ms     INTEGER NOT NULL,
            not_before_ms INTEGER NOT NULL,
            attempts      INTEGER NOT NULL DEFAULT 0,
            last_error    TEXT,
            error_ms      INTEGER,
            finished_ms   INTEGER,
            PRIMARY KEY (event_id, channel_id)
        );
        CREATE INDEX ix_notifications_due ON notifications (channel_id, status, not_before_ms);
        """;

    private const string AdvisoriesSchema = """
        CREATE TABLE advisories (
            cve_id        TEXT PRIMARY KEY,
            published_ms  INTEGER NOT NULL,
            severity      TEXT,
            exploited     INTEGER NOT NULL,
            highlighted   INTEGER NOT NULL,
            digested      INTEGER NOT NULL DEFAULT 0,
            advisory_json TEXT NOT NULL
        );
        CREATE INDEX ix_advisories_published ON advisories (published_ms);
        CREATE TABLE settings (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """;

    private readonly string _folder;
    private readonly ILogger<SqliteStatusStore> _logger;
    private readonly string _connectionString;

    public SqliteStatusStore(IOptions<StatusRelayOptions> options, IDataFolder dataFolder, ILogger<SqliteStatusStore> logger)
        : base(options)
    {
        _folder = dataFolder.Path;
        _logger = logger;
        Directory.CreateDirectory(_folder);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_folder, "statusrelay.db") }.ToString();
    }

    protected override string InsertOrderColumn => "rowid";

    protected override string ClockSql => "SELECT CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)";

    protected override string AdvisoryDescriptionSql => "json_extract(advisory_json, '$.description')";

    protected override DbConnection NewConnection() => new SqliteConnection(_connectionString);

    private string StatePath => Path.Combine(_folder, "state.json");
    private string EventsPath => Path.Combine(_folder, "events.jsonl");

    protected override void Setup(DbConnection connection)
    {
        Execute(connection, null, "PRAGMA journal_mode = WAL");

        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        var current = Convert.ToInt32(version.ExecuteScalar());
        if (current > SchemaVersion)
            throw new InvalidOperationException($"The database was created by a newer version of StatusRelay (schema {current}, this version supports {SchemaVersion}).");
        if (current == SchemaVersion) return;

        var imported = false;
        using (var transaction = connection.BeginTransaction())
        {
            if (current < 1)
            {
                Execute(connection, transaction, Schema);
                imported = ImportOldFiles(connection, transaction);
            }
            if (current < 2) Execute(connection, transaction, NotificationsSchema);
            if (current < 3) Execute(connection, transaction, AdvisoriesSchema);
            Execute(connection, transaction, $"PRAGMA user_version = {SchemaVersion}");
            transaction.Commit();
        }
        if (!imported) return;

        // Kept rather than deleted, so a bad import can still be recovered by hand.
        foreach (var path in new[] { StatePath, EventsPath })
        {
            if (File.Exists(path)) File.Move(path, path + ".imported", overwrite: true);
        }
    }

    /// <summary>Copies state.json and events.jsonl into the new database. Damaged data is skipped, not fatal.</summary>
    private bool ImportOldFiles(DbConnection connection, DbTransaction transaction)
    {
        var imported = false;
        if (File.Exists(StatePath))
        {
            try
            {
                var states = JsonSerializer.Deserialize<List<SourceState>>(File.ReadAllText(StatePath), Json) ?? [];
                foreach (var state in states) WriteSource(connection, transaction, state);
                _logger.LogInformation("Imported {Count} sources from {Path}.", states.Count, StatePath);
                imported = true;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Could not read {Path}; starting with empty state.", StatePath);
            }
        }

        if (File.Exists(EventsPath))
        {
            var events = new List<StatusEvent>();
            foreach (var line in File.ReadLines(EventsPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<StatusEvent>(line, Json) is { } e) events.Add(e);
                }
                catch (JsonException)
                {
                    // Skip a damaged line rather than losing the whole history.
                }
            }
            WriteEvents(connection, transaction, events);
            TrimEvents(connection, transaction);
            _logger.LogInformation("Imported {Count} events from {Path}.", events.Count, EventsPath);
            imported = true;
        }
        return imported;
    }
}
