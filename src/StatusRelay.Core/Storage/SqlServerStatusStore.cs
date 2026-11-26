using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;

namespace StatusRelay.Core.Storage;

/// <summary>
/// SQL Server store, for those who already run one. Tables are created in the connection's default
/// schema on first start. Several copies can share it: InstanceLease lets only one poll and send.
/// </summary>
public sealed class SqlServerStatusStore(IOptions<StatusRelayOptions> options) : SqlStatusStore(options)
{
    private const int SchemaVersion = 1;

    private const string Schema = """
        CREATE TABLE sources (
            source_id  NVARCHAR(200) NOT NULL PRIMARY KEY,
            state_json NVARCHAR(MAX) NOT NULL
        );
        CREATE TABLE events (
            seq        BIGINT IDENTITY(1,1) NOT NULL,
            id         NVARCHAR(64) NOT NULL PRIMARY KEY,
            at_ms      BIGINT NOT NULL,
            source_id  NVARCHAR(200) NOT NULL,
            impact     INT NOT NULL,
            event_json NVARCHAR(MAX) NOT NULL
        );
        CREATE INDEX ix_events_at ON events (at_ms);
        CREATE INDEX ix_events_source_at ON events (source_id, at_ms);
        CREATE TABLE notifications (
            event_id      NVARCHAR(64) NOT NULL,
            channel_id    NVARCHAR(200) NOT NULL,
            status        NVARCHAR(20) NOT NULL,
            is_digest     INT NOT NULL,
            queued_ms     BIGINT NOT NULL,
            not_before_ms BIGINT NOT NULL,
            attempts      INT NOT NULL DEFAULT 0,
            last_error    NVARCHAR(MAX),
            error_ms      BIGINT,
            finished_ms   BIGINT,
            PRIMARY KEY (event_id, channel_id)
        );
        CREATE INDEX ix_notifications_due ON notifications (channel_id, status, not_before_ms);
        CREATE TABLE advisories (
            cve_id        NVARCHAR(64) NOT NULL PRIMARY KEY,
            published_ms  BIGINT NOT NULL,
            severity      NVARCHAR(20),
            exploited     INT NOT NULL,
            highlighted   INT NOT NULL,
            digested      INT NOT NULL DEFAULT 0,
            advisory_json NVARCHAR(MAX) NOT NULL
        );
        CREATE INDEX ix_advisories_published ON advisories (published_ms);
        CREATE TABLE settings (
            "key"  NVARCHAR(200) NOT NULL PRIMARY KEY,
            value  NVARCHAR(MAX) NOT NULL
        );
        """;

    private readonly string _connectionString = SecretValue.Resolve(options.Value.Database.ConnectionString ?? "");

    protected override string InsertOrderColumn => "seq";

    protected override string ClockSql => "SELECT DATEDIFF_BIG(millisecond, '1970-01-01', SYSUTCDATETIME())";

    protected override string SourceLockSql => "EXEC sp_getapplock @Resource = @lock, @LockMode = 'Exclusive', @LockOwner = 'Transaction'";

    protected override string AdvisoryDescriptionSql => "JSON_VALUE(advisory_json, '$.description')";

    protected override DbConnection NewConnection() => new SqlConnection(_connectionString);

    protected override string LimitSql(string count) => $"OFFSET 0 ROWS FETCH NEXT {count} ROWS ONLY";

    protected override string SkipSql(string count) => $"OFFSET {count} ROWS";

    protected override string UpsertSql(string table, IReadOnlyList<(string Column, string Value)> keys, IReadOnlyList<(string Column, string Value)> others) =>
        MergeSql(table, keys, others, update: true);

    protected override string InsertIgnoreSql(string table, IReadOnlyList<(string Column, string Value)> keys, IReadOnlyList<(string Column, string Value)> others) =>
        MergeSql(table, keys, others, update: false);

    private static string MergeSql(string table, IReadOnlyList<(string Column, string Value)> keys, IReadOnlyList<(string Column, string Value)> others, bool update)
    {
        var all = keys.Concat(others).ToList();
        var source = string.Join(", ", all.Select(c => $"{c.Value} AS {c.Column}"));
        var on = string.Join(" AND ", keys.Select(k => $"target.{k.Column} = incoming.{k.Column}"));
        var matched = update ? $"WHEN MATCHED THEN UPDATE SET {string.Join(", ", others.Select(c => $"{c.Column} = incoming.{c.Column}"))}" : "";
        return $"""
            MERGE {table} WITH (HOLDLOCK) AS target
            USING (SELECT {source}) AS incoming ON {on}
            {matched}
            WHEN NOT MATCHED THEN INSERT ({string.Join(", ", all.Select(c => c.Column))}) VALUES ({string.Join(", ", all.Select(c => $"incoming.{c.Column}"))});
            """;
    }

    protected override void Setup(DbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        // So two copies starting together don't both create the tables.
        Execute(connection, transaction, "EXEC sp_getapplock @Resource = 'StatusRelay.Setup', @LockMode = 'Exclusive', @LockOwner = 'Transaction'");
        Execute(connection, transaction, "IF OBJECT_ID('statusrelay_schema') IS NULL CREATE TABLE statusrelay_schema (version INT NOT NULL)");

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
