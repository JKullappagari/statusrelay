using System.Data.Common;
using Microsoft.Extensions.Options;
using Npgsql;
using StatusRelay.Core.Configuration;

namespace StatusRelay.Core.Storage;

/// <summary>
/// PostgreSQL store, for those who already run a database and back it up. Tables are created in the
/// connection's default schema on first start. Several copies can share it: InstanceLease lets only one poll and send.
/// </summary>
public sealed class PostgresStatusStore(IOptions<StatusRelayOptions> options) : SqlStatusStore(options)
{
    private const int SchemaVersion = 1;

    /// <summary>An arbitrary number, so two copies starting together don't both create the tables.</summary>
    private const long SetupLock = 727_001;

    private const string Schema = """
        CREATE TABLE sources (
            source_id  TEXT PRIMARY KEY,
            state_json TEXT NOT NULL
        );
        CREATE TABLE events (
            seq        BIGSERIAL,
            id         TEXT PRIMARY KEY,
            at_ms      BIGINT NOT NULL,
            source_id  TEXT NOT NULL,
            impact     INTEGER NOT NULL,
            event_json TEXT NOT NULL
        );
        CREATE INDEX ix_events_at ON events (at_ms);
        CREATE INDEX ix_events_source_at ON events (source_id, at_ms);
        CREATE TABLE notifications (
            event_id      TEXT NOT NULL,
            channel_id    TEXT NOT NULL,
            status        TEXT NOT NULL,
            is_digest     INTEGER NOT NULL,
            queued_ms     BIGINT NOT NULL,
            not_before_ms BIGINT NOT NULL,
            attempts      INTEGER NOT NULL DEFAULT 0,
            last_error    TEXT,
            error_ms      BIGINT,
            finished_ms   BIGINT,
            PRIMARY KEY (event_id, channel_id)
        );
        CREATE INDEX ix_notifications_due ON notifications (channel_id, status, not_before_ms);
        CREATE TABLE advisories (
            cve_id        TEXT PRIMARY KEY,
            published_ms  BIGINT NOT NULL,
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

    private readonly string _connectionString = SecretValue.Resolve(options.Value.Database.ConnectionString ?? "");

    protected override string InsertOrderColumn => "seq";

    protected override string ClockSql => "SELECT CAST(FLOOR(EXTRACT(EPOCH FROM clock_timestamp()) * 1000) AS BIGINT)";

    protected override string SourceLockSql => "SELECT pg_advisory_xact_lock(hashtext(@lock))";

    protected override string AdvisoryDescriptionSql => "(advisory_json::json ->> 'description')";

    protected override DbConnection NewConnection() => new NpgsqlConnection(_connectionString);

    protected override void Setup(DbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, $"SELECT pg_advisory_xact_lock({SetupLock})");
        Execute(connection, transaction, "CREATE TABLE IF NOT EXISTS statusrelay_schema (version INTEGER NOT NULL)");

        using var version = connection.CreateCommand();
        version.Transaction = transaction;
        version.CommandText = "SELECT coalesce(max(version), 0) FROM statusrelay_schema";
        var current = Convert.ToInt32(version.ExecuteScalar());
        if (current > SchemaVersion)
            throw new InvalidOperationException($"The database was created by a newer version of StatusRelay (schema {current}, this version supports {SchemaVersion}).");

        if (current < 1) Execute(connection, transaction, Schema);
        if (current < SchemaVersion) Execute(connection, transaction, $"DELETE FROM statusrelay_schema; INSERT INTO statusrelay_schema VALUES ({SchemaVersion})");
        transaction.Commit();
    }
}
