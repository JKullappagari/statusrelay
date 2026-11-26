using StatusRelay.Core.Model;

namespace StatusRelay.Core.Storage;

/// <summary>
/// Persists source state and event history. The default implementation uses SQLite;
/// other databases (PostgreSQL, SQL Server) can implement the same interface.
/// </summary>
public interface IStatusStore
{
    Task InitializeAsync(CancellationToken ct);

    IReadOnlyList<SourceState> GetSources();

    SourceState? GetSource(string sourceId);

    Task SaveSourceAsync(SourceState state, CancellationToken ct);

    /// <summary>
    /// Reads a source's state, lets <paramref name="update"/> decide the new one, and saves it, with no other update of
    /// that source in between, even from another copy sharing the database. <paramref name="update"/> must not use the store.
    /// </summary>
    async Task<SourceState> UpdateSourceAsync(string sourceId, Func<SourceState?, SourceState> update, CancellationToken ct)
    {
        var state = update(GetSource(sourceId));
        await SaveSourceAsync(state, ct);
        return state;
    }

    /// <summary>Removes state for sources that are no longer configured.</summary>
    Task RemoveSourcesExceptAsync(IReadOnlyCollection<string> keepIds, CancellationToken ct);

    Task AppendEventsAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct);

    /// <summary>Newest first. All filters are optional; <paramref name="minimumImpact"/> keeps that severity and worse.</summary>
    IReadOnlyList<StatusEvent> GetEvents(int limit, string? sourceId = null, DateTimeOffset? from = null, DateTimeOffset? to = null, ServiceHealth? minimumImpact = null);

    /// <summary>
    /// Goes up whenever this copy writes, so a cache of what was read can tell it is out of date. Writes by another
    /// copy sharing the database don't move it. Stores that can't tell return -1, which means "always reread".
    /// </summary>
    long WriteCount => -1;
}
