using StatusRelay.Core.Model;

namespace StatusRelay.Core.Storage;

/// <summary>A delivery to record. NotBefore is later than now while quiet hours hold it back.</summary>
public sealed record QueuedNotification(Guid EventId, string ChannelId, DateTimeOffset QueuedAt, DateTimeOffset NotBefore, bool IsDigest);

public sealed record DueNotification(StatusEvent Event, int Attempts, bool IsDigest);

/// <summary>How one channel's deliveries are going.</summary>
public sealed record ChannelDeliverySummary(int Pending, int Failed, DateTimeOffset? LastSentAt, string? LastError, DateTimeOffset? LastErrorAt);

/// <summary>
/// One row per event per channel. This is what prevents duplicate alerts, and what lets
/// retries survive a restart.
/// </summary>
public interface INotificationLog
{
    /// <summary>Adding the same event and channel again changes nothing.</summary>
    Task EnqueueAsync(IReadOnlyList<QueuedNotification> items, CancellationToken ct);

    /// <summary>Oldest first.</summary>
    IReadOnlyList<DueNotification> GetDue(string channelId, DateTimeOffset now, int limit);

    Task MarkSentAsync(string channelId, IReadOnlyList<Guid> eventIds, DateTimeOffset at, CancellationToken ct);

    /// <summary>Gives up on these messages.</summary>
    Task MarkFailedAsync(string channelId, IReadOnlyList<Guid> eventIds, int attempts, string error, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Records a failed attempt and holds these messages until the given time. With holdChannel, everything else
    /// waiting for the channel is held too, which keeps messages in order while a service is down.
    /// </summary>
    Task PostponeAsync(string channelId, IReadOnlyList<Guid> eventIds, int attempts, string error, DateTimeOffset until, CancellationToken ct, bool holdChannel = true);

    /// <summary>Stops trying to send anything queued before the cutoff.</summary>
    Task ExpireAsync(DateTimeOffset cutoff, CancellationToken ct);

    /// <summary>Forgets finished deliveries from before the cutoff.</summary>
    Task PruneAsync(DateTimeOffset cutoff, CancellationToken ct);

    ChannelDeliverySummary GetSummary(string channelId);
}
