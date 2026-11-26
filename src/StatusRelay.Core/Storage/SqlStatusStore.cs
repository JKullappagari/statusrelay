using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Advisories;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Storage;

/// <summary>
/// The store's logic, shared by every database. Source state is a JSON document per source; events and
/// advisories get real columns for the fields that are filtered on. SQL here must run on all of them;
/// what truly differs is in the subclasses. Ids are stored in lower case, so they match whatever the case.
/// </summary>
public abstract class SqlStatusStore : IStatusStore, INotificationLog, IAdvisoryStore, StatusRelay.Core.Polling.ILeaseStore
{
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly int _maxEvents;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _setupLock = new();
    private bool _ready;

    protected SqlStatusStore(IOptions<StatusRelayOptions> options)
    {
        _maxEvents = Math.Max(100, options.Value.MaxEvents);
    }

    protected abstract DbConnection NewConnection();

    /// <summary>Creates or upgrades the tables.</summary>
    protected abstract void Setup(DbConnection connection);

    /// <summary>The column giving the order rows were added in, to break ties between equal timestamps.</summary>
    protected abstract string InsertOrderColumn { get; }

    /// <summary>SQL for an advisory's description text, read from its JSON.</summary>
    protected abstract string AdvisoryDescriptionSql { get; }

    /// <summary>A query returning the database server's current time as Unix milliseconds, for the instance lease.</summary>
    protected abstract string ClockSql { get; }

    /// <summary>Goes after ORDER BY: return at most this many rows.</summary>
    protected virtual string LimitSql(string count) => $"LIMIT {count}";

    /// <summary>Goes after ORDER BY: leave out this many rows.</summary>
    protected virtual string SkipSql(string count) => $"LIMIT 9223372036854775807 OFFSET {count}";

    /// <summary>Adds a row, or changes the other columns if the key already exists.</summary>
    protected virtual string UpsertSql(string table, IReadOnlyList<(string Column, string Value)> keys, IReadOnlyList<(string Column, string Value)> others) =>
        $"""
        INSERT INTO {table} ({string.Join(", ", keys.Concat(others).Select(c => c.Column))}) VALUES ({string.Join(", ", keys.Concat(others).Select(c => c.Value))})
        ON CONFLICT ({string.Join(", ", keys.Select(k => k.Column))}) DO UPDATE SET {string.Join(", ", others.Select(c => $"{c.Column} = excluded.{c.Column}"))}
        """;

    /// <summary>Adds a row unless the key already exists.</summary>
    protected virtual string InsertIgnoreSql(string table, IReadOnlyList<(string Column, string Value)> keys, IReadOnlyList<(string Column, string Value)> others) =>
        $"""
        INSERT INTO {table} ({string.Join(", ", keys.Concat(others).Select(c => c.Column))}) VALUES ({string.Join(", ", keys.Concat(others).Select(c => c.Value))})
        ON CONFLICT DO NOTHING
        """;

    public Task InitializeAsync(CancellationToken ct)
    {
        using var connection = Open();
        return Task.CompletedTask;
    }

    public IReadOnlyList<SourceState> GetSources()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state_json FROM sources";
        return ReadJson<SourceState>(command);
    }

    public SourceState? GetSource(string sourceId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state_json FROM sources WHERE source_id = @id";
        Param(command, "@id", Key(sourceId));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SourceState>(json, Json) : null;
    }

    public Task SaveSourceAsync(SourceState state, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) => WriteSource(connection, transaction, state));

    /// <summary>
    /// SQL that takes a lock named by the @lock parameter until the transaction ends, so copies sharing the database
    /// update one source at a time. Null where the write transaction already excludes other writers (SQLite).
    /// </summary>
    protected virtual string? SourceLockSql => null;

    public async Task<SourceState> UpdateSourceAsync(string sourceId, Func<SourceState?, SourceState> update, CancellationToken ct)
    {
        SourceState? saved = null;
        await WriteAsync(ct, (connection, transaction) =>
        {
            if (SourceLockSql is { } lockSql)
            {
                using var take = New(connection, transaction, lockSql);
                Param(take, "@lock", "StatusRelay.Source." + Key(sourceId));
                take.ExecuteNonQuery();
            }

            using var read = New(connection, transaction, "SELECT state_json FROM sources WHERE source_id = @id");
            Param(read, "@id", Key(sourceId));
            var current = read.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SourceState>(json, Json) : null;
            saved = update(current);
            WriteSource(connection, transaction, saved);
        });
        return saved!;
    }

    public async Task RemoveSourcesExceptAsync(IReadOnlyCollection<string> keepIds, CancellationToken ct)
    {
        var keep = new HashSet<string>(keepIds, StringComparer.OrdinalIgnoreCase);
        var remove = GetSources().Select(s => s.SourceId).Where(id => !keep.Contains(id)).ToList();
        if (remove.Count == 0) return;

        await WriteAsync(ct, (connection, transaction) =>
        {
            foreach (var id in remove)
            {
                using var command = New(connection, transaction, "DELETE FROM sources WHERE source_id = @id");
                Param(command, "@id", Key(id));
                command.ExecuteNonQuery();
            }
        });
    }

    public async Task AppendEventsAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct)
    {
        if (events.Count == 0) return;
        await WriteAsync(ct, (connection, transaction) =>
        {
            WriteEvents(connection, transaction, events);
            TrimEvents(connection, transaction);
        });
    }

    public IReadOnlyList<StatusEvent> GetEvents(int limit, string? sourceId = null, DateTimeOffset? from = null, DateTimeOffset? to = null, ServiceHealth? minimumImpact = null)
    {
        var filters = new List<string>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        void Filter(string sql, string name, object value)
        {
            filters.Add(sql);
            Param(command, name, value);
        }

        if (!string.IsNullOrEmpty(sourceId)) Filter("source_id = @source", "@source", Key(sourceId));
        if (from is { } start) Filter("at_ms >= @from", "@from", start.ToUnixTimeMilliseconds());
        if (to is { } end) Filter("at_ms <= @to", "@to", end.ToUnixTimeMilliseconds());
        if (minimumImpact is { } impact) Filter("impact >= @impact", "@impact", (int)impact);

        var where = filters.Count > 0 ? "WHERE " + string.Join(" AND ", filters) : "";
        command.CommandText = $"SELECT event_json FROM events {where} ORDER BY at_ms DESC, {InsertOrderColumn} DESC {LimitSql("@limit")}";
        Param(command, "@limit", Math.Clamp(limit, 1, 1000));
        return ReadJson<StatusEvent>(command);
    }

    public async Task EnqueueAsync(IReadOnlyList<QueuedNotification> items, CancellationToken ct)
    {
        if (items.Count == 0) return;
        await WriteAsync(ct, (connection, transaction) =>
        {
            foreach (var item in items)
            {
                using var command = New(connection, transaction, InsertIgnoreSql("notifications",
                    [("event_id", "@event"), ("channel_id", "@channel")],
                    [("status", "'pending'"), ("is_digest", "@digest"), ("queued_ms", "@queued"), ("not_before_ms", "@notBefore")]));
                Param(command, "@event", item.EventId.ToString("N"));
                Param(command, "@channel", Key(item.ChannelId));
                Param(command, "@digest", item.IsDigest ? 1 : 0);
                Param(command, "@queued", item.QueuedAt.ToUnixTimeMilliseconds());
                Param(command, "@notBefore", item.NotBefore.ToUnixTimeMilliseconds());
                command.ExecuteNonQuery();
            }
        });
    }

    public IReadOnlyList<DueNotification> GetDue(string channelId, DateTimeOffset now, int limit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        // An event trimmed from history has nothing left to send, so the join drops it.
        command.CommandText = $"""
            SELECT e.event_json, n.attempts, n.is_digest
            FROM notifications n JOIN events e ON e.id = n.event_id
            WHERE n.channel_id = @channel AND n.status = 'pending' AND n.not_before_ms <= @now
            ORDER BY n.queued_ms, e.at_ms, e.{InsertOrderColumn}
            {LimitSql("@limit")}
            """;
        Param(command, "@channel", Key(channelId));
        Param(command, "@now", now.ToUnixTimeMilliseconds());
        Param(command, "@limit", limit);

        using var reader = command.ExecuteReader();
        var due = new List<DueNotification>();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize<StatusEvent>(reader.GetString(0), Json) is { } e)
                due.Add(new DueNotification(e, Convert.ToInt32(reader.GetValue(1)), Convert.ToInt32(reader.GetValue(2)) == 1));
        }
        return due;
    }

    public Task MarkSentAsync(string channelId, IReadOnlyList<Guid> eventIds, DateTimeOffset at, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            foreach (var id in eventIds)
            {
                using var command = New(connection, transaction, """
                    UPDATE notifications SET status = 'sent', finished_ms = @at, attempts = attempts + 1, last_error = NULL
                    WHERE event_id = @event AND channel_id = @channel
                    """);
                Param(command, "@at", at.ToUnixTimeMilliseconds());
                Param(command, "@event", id.ToString("N"));
                Param(command, "@channel", Key(channelId));
                command.ExecuteNonQuery();
            }
        });

    public Task MarkFailedAsync(string channelId, IReadOnlyList<Guid> eventIds, int attempts, string error, DateTimeOffset at, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            foreach (var id in eventIds) RecordFailure(connection, transaction, channelId, id, "failed", attempts, error, at, at);
        });

    public Task PostponeAsync(string channelId, IReadOnlyList<Guid> eventIds, int attempts, string error, DateTimeOffset until, CancellationToken ct, bool holdChannel = true) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var id in eventIds) RecordFailure(connection, transaction, channelId, id, "pending", attempts, error, now, null);

            if (holdChannel)
            {
                using var command = New(connection, transaction, """
                    UPDATE notifications SET not_before_ms = @until
                    WHERE channel_id = @channel AND status = 'pending' AND not_before_ms < @until
                    """);
                Param(command, "@until", until.ToUnixTimeMilliseconds());
                Param(command, "@channel", Key(channelId));
                command.ExecuteNonQuery();
                return;
            }

            foreach (var id in eventIds)
            {
                using var command = New(connection, transaction, """
                    UPDATE notifications SET not_before_ms = @until
                    WHERE event_id = @event AND channel_id = @channel AND status = 'pending'
                    """);
                Param(command, "@until", until.ToUnixTimeMilliseconds());
                Param(command, "@event", id.ToString("N"));
                Param(command, "@channel", Key(channelId));
                command.ExecuteNonQuery();
            }
        });

    public Task ExpireAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            using var command = New(connection, transaction, "UPDATE notifications SET status = 'expired', finished_ms = @now WHERE status = 'pending' AND queued_ms < @cutoff");
            Param(command, "@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Param(command, "@cutoff", cutoff.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        });

    public Task PruneAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            using var command = New(connection, transaction, "DELETE FROM notifications WHERE status <> 'pending' AND finished_ms < @cutoff");
            Param(command, "@cutoff", cutoff.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        });

    public ChannelDeliverySummary GetSummary(string channelId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
                (SELECT count(*) FROM notifications WHERE channel_id = @channel AND status = 'pending'),
                (SELECT count(*) FROM notifications WHERE channel_id = @channel AND status = 'failed'),
                (SELECT max(finished_ms) FROM notifications WHERE channel_id = @channel AND status = 'sent'),
                (SELECT last_error FROM notifications WHERE channel_id = @channel AND last_error IS NOT NULL ORDER BY error_ms DESC {LimitSql("1")}),
                (SELECT max(error_ms) FROM notifications WHERE channel_id = @channel AND last_error IS NOT NULL)
            """;
        Param(command, "@channel", Key(channelId));
        using var reader = command.ExecuteReader();
        reader.Read();
        DateTimeOffset? Date(int i) => reader.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(reader.GetValue(i)));
        return new ChannelDeliverySummary(Convert.ToInt32(reader.GetValue(0)), Convert.ToInt32(reader.GetValue(1)), Date(2), reader.IsDBNull(3) ? null : reader.GetString(3), Date(4));
    }

    public async Task<IReadOnlyList<AdvisoryChange>> SaveAdvisoriesAsync(IReadOnlyList<SecurityAdvisory> advisories, CancellationToken ct)
    {
        var changes = new List<AdvisoryChange>();
        if (advisories.Count == 0) return changes;

        await WriteAsync(ct, (connection, transaction) =>
        {
            foreach (var incoming in advisories.GroupBy(a => a.CveId).Select(g => g.Aggregate(Merge)))
            {
                using var read = New(connection, transaction, "SELECT advisory_json FROM advisories WHERE cve_id = @id");
                Param(read, "@id", incoming.CveId);
                var existing = read.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SecurityAdvisory>(json, Json) : null;
                var merged = existing is null ? incoming : Merge(existing, incoming);

                using var write = New(connection, transaction, UpsertSql("advisories",
                    [("cve_id", "@id")],
                    [("published_ms", "@published"), ("severity", "@severity"), ("exploited", "@exploited"), ("highlighted", "@highlighted"), ("advisory_json", "@json")]));
                Param(write, "@id", merged.CveId);
                Param(write, "@published", (merged.PublishedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
                Param(write, "@severity", merged.Severity);
                Param(write, "@exploited", merged.IsExploited ? 1 : 0);
                Param(write, "@highlighted", merged.Keyword is null ? 0 : 1);
                Param(write, "@json", JsonSerializer.Serialize(merged, Json));
                write.ExecuteNonQuery();

                changes.Add(new AdvisoryChange(merged, existing is null, existing is not null && !existing.IsExploited && merged.IsExploited));
            }
        });
        return changes;
    }

    /// <summary>Each feed knows different things: NVD has the score, KEV knows it is being exploited.</summary>
    private static SecurityAdvisory Merge(SecurityAdvisory old, SecurityAdvisory fresh) => old with
    {
        Description = fresh.Source == "NVD" ? fresh.Description ?? old.Description : old.Description ?? fresh.Description,
        Product = fresh.Product ?? old.Product,
        Score = fresh.Score ?? old.Score,
        Severity = fresh.Severity ?? old.Severity,
        Vector = fresh.Vector ?? old.Vector,
        PublishedAt = old.PublishedAt ?? fresh.PublishedAt,
        LastModifiedAt = fresh.LastModifiedAt ?? old.LastModifiedAt,
        IsExploited = old.IsExploited || fresh.IsExploited,
        ExploitedAddedAt = old.ExploitedAddedAt ?? fresh.ExploitedAddedAt,
        References = fresh.References.Count > 0 ? fresh.References : old.References,
        Keyword = fresh.Keyword ?? old.Keyword,
    };

    public IReadOnlyList<SecurityAdvisory> GetAdvisories(int limit, string? severity = null, string? keyword = null, DateTimeOffset? from = null, DateTimeOffset? to = null, bool exploitedOnly = false)
    {
        var filters = new List<string>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        void Filter(string sql, string name, object value)
        {
            filters.Add(sql);
            Param(command, name, value);
        }

        if (!string.IsNullOrEmpty(severity)) Filter("lower(severity) = lower(@severity)", "@severity", severity);
        if (from is { } start) Filter("published_ms >= @from", "@from", start.ToUnixTimeMilliseconds());
        if (to is { } end) Filter("published_ms <= @to", "@to", end.ToUnixTimeMilliseconds());
        if (exploitedOnly) filters.Add("exploited = 1");
        // Wildcards in the search are taken literally.
        if (!string.IsNullOrWhiteSpace(keyword))
            Filter($"(lower({AdvisoryDescriptionSql}) LIKE @keyword ESCAPE '\\' OR lower(cve_id) LIKE @keyword ESCAPE '\\')", "@keyword",
                "%" + keyword.ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%");

        var where = filters.Count > 0 ? "WHERE " + string.Join(" AND ", filters) : "";
        command.CommandText = $"SELECT advisory_json FROM advisories {where} ORDER BY highlighted DESC, exploited DESC, published_ms DESC {LimitSql("@limit")}";
        Param(command, "@limit", Math.Clamp(limit, 1, 500));
        return ReadJson<SecurityAdvisory>(command);
    }

    public IReadOnlyList<SecurityAdvisory> GetUndigested()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT advisory_json FROM advisories WHERE digested = 0 ORDER BY published_ms DESC";
        return ReadJson<SecurityAdvisory>(command);
    }

    public Task MarkDigestedAsync(IReadOnlyList<string> cveIds, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            foreach (var id in cveIds)
            {
                using var command = New(connection, transaction, "UPDATE advisories SET digested = 1 WHERE cve_id = @id");
                Param(command, "@id", id);
                command.ExecuteNonQuery();
            }
        });

    public Task PruneAdvisoriesAsync(DateTimeOffset before, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            using var command = New(connection, transaction, "DELETE FROM advisories WHERE published_ms < @before");
            Param(command, "@before", before.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        });

    public string? GetSetting(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE \"key\" = @key";
        Param(command, "@key", key);
        return command.ExecuteScalar() as string;
    }

    public Task SetSettingAsync(string key, string value, CancellationToken ct) =>
        WriteAsync(ct, (connection, transaction) =>
        {
            using var command = New(connection, transaction, UpsertSql("settings", [("\"key\"", "@key")], [("value", "@value")]));
            Param(command, "@key", key);
            Param(command, "@value", value);
            command.ExecuteNonQuery();
        });

    private const string LeaseKey = "active-instance";

    /// <summary>
    /// The lease is one settings row: the expiry as 15 zero-padded digits of Unix milliseconds, then "|" and the
    /// holder. Padding makes text order match time order, so one UPDATE, the same on every database, takes the lease
    /// only if it has run out or is already ours.
    /// Times come from the database server's clock, which every copy shares, so copies on machines whose clocks
    /// disagree still agree on when a lease runs out. <paramref name="at"/> replaces it in tests.
    /// </summary>
    public async Task<bool> TryHoldLeaseAsync(string holder, TimeSpan duration, CancellationToken ct, DateTimeOffset? at = null)
    {
        if (holder.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new ArgumentException("The holder must be letters and digits.", nameof(holder));
        static string Stamp(DateTimeOffset at) => at.ToUnixTimeMilliseconds().ToString("D15", System.Globalization.CultureInfo.InvariantCulture);

        var held = false;
        await WriteAsync(ct, (connection, transaction) =>
        {
            DateTimeOffset now;
            if (at is { } given)
            {
                now = given;
            }
            else
            {
                using var clock = New(connection, transaction, ClockSql);
                now = DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(clock.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
            }

            using (var create = New(connection, transaction, InsertIgnoreSql("settings", [("\"key\"", "@key")], [("value", "@value")])))
            {
                Param(create, "@key", LeaseKey);
                Param(create, "@value", Stamp(DateTimeOffset.UnixEpoch) + "|");
                create.ExecuteNonQuery();
            }

            using var take = New(connection, transaction, """
                UPDATE settings SET value = @value
                WHERE "key" = @key AND (value < @now OR value LIKE @mine)
                """);
            Param(take, "@value", Stamp(now + duration) + "|" + holder);
            Param(take, "@key", LeaseKey);
            Param(take, "@now", Stamp(now));
            Param(take, "@mine", "%|" + holder);
            held = take.ExecuteNonQuery() == 1;
        });
        return held;
    }

    private static void RecordFailure(DbConnection connection, DbTransaction transaction, string channelId, Guid eventId, string status, int attempts, string error, DateTimeOffset at, DateTimeOffset? finished)
    {
        using var command = New(connection, transaction, """
            UPDATE notifications SET status = @status, attempts = @attempts, last_error = @error, error_ms = @at, finished_ms = @finished
            WHERE event_id = @event AND channel_id = @channel
            """);
        Param(command, "@status", status);
        Param(command, "@attempts", attempts);
        Param(command, "@error", error);
        Param(command, "@at", at.ToUnixTimeMilliseconds());
        Param(command, "@finished", finished?.ToUnixTimeMilliseconds());
        Param(command, "@event", eventId.ToString("N"));
        Param(command, "@channel", Key(channelId));
        command.ExecuteNonQuery();
    }

    private async Task WriteAsync(CancellationToken ct, Action<DbConnection, DbTransaction> write)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            write(connection, transaction);
            transaction.Commit();
        }
        finally
        {
            Interlocked.Increment(ref _writeCount);
            _writeGate.Release();
        }
    }

    private long _writeCount;

    public long WriteCount => Interlocked.Read(ref _writeCount);

    /// <summary>Opens a connection, creating the tables the first time. Requests can arrive before the poller has started.</summary>
    private DbConnection Open()
    {
        var connection = NewConnection();
        try
        {
            connection.Open();
            lock (_setupLock)
            {
                if (!_ready)
                {
                    Setup(connection);
                    _ready = true;
                }
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    protected void WriteSource(DbConnection connection, DbTransaction? transaction, SourceState state)
    {
        using var command = New(connection, transaction, UpsertSql("sources", [("source_id", "@id")], [("state_json", "@json")]));
        Param(command, "@id", Key(state.SourceId));
        Param(command, "@json", JsonSerializer.Serialize(state, Json));
        command.ExecuteNonQuery();
    }

    protected void WriteEvents(DbConnection connection, DbTransaction transaction, IEnumerable<StatusEvent> events)
    {
        foreach (var e in events)
        {
            using var command = New(connection, transaction, InsertIgnoreSql("events",
                [("id", "@id")],
                [("at_ms", "@at"), ("source_id", "@source"), ("impact", "@impact"), ("event_json", "@json")]));
            Param(command, "@id", e.Id.ToString("N"));
            Param(command, "@at", e.At.ToUnixTimeMilliseconds());
            Param(command, "@source", Key(e.SourceId));
            Param(command, "@impact", (int)e.Impact);
            Param(command, "@json", JsonSerializer.Serialize(e, Json));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Keeps the newest events up to the configured maximum.</summary>
    protected void TrimEvents(DbConnection connection, DbTransaction transaction)
    {
        using var command = New(connection, transaction, $"DELETE FROM events WHERE id IN (SELECT id FROM events ORDER BY at_ms DESC, {InsertOrderColumn} DESC {SkipSql("@max")})");
        Param(command, "@max", _maxEvents);
        command.ExecuteNonQuery();
    }

    protected static void Execute(DbConnection connection, DbTransaction? transaction, string sql)
    {
        using var command = New(connection, transaction, sql);
        command.ExecuteNonQuery();
    }

    private static string Key(string id) => id.ToLowerInvariant();

    private static DbCommand New(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static void Param(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static List<T> ReadJson<T>(DbCommand command)
    {
        using var reader = command.ExecuteReader();
        var found = new List<T>();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize<T>(reader.GetString(0), Json) is { } item) found.Add(item);
        }
        return found;
    }
}

/// <summary>Resolves where StatusRelay keeps its files.</summary>
public interface IDataFolder
{
    string Path { get; }
}

public sealed class DataFolder(string path) : IDataFolder
{
    public string Path { get; } = path;
}
