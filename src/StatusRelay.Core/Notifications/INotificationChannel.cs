using StatusRelay.Core.Configuration;

namespace StatusRelay.Core.Notifications;

/// <summary>A way to deliver messages. Add a new one by implementing this and registering it in ServiceCollectionExtensions.</summary>
public interface INotificationChannel
{
    /// <summary>The value of "Type" in the channel's configuration.</summary>
    string Type { get; }

    /// <summary>What is missing from the channel's settings, in plain words, or null if it can send.</summary>
    string? FindProblem(ChannelDefinition channel);

    /// <summary>Throws when the message was not delivered: <see cref="NotificationException"/> if it is known whether a retry can help.</summary>
    Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct);
}

/// <summary>A failed delivery. The message must be safe to show on the dashboard: webhook addresses are secrets.</summary>
public sealed class NotificationException(string message, bool permanent = false, TimeSpan? retryAfter = null) : Exception(message)
{
    /// <summary>True when sending the same message again cannot work, for example a rejected address.</summary>
    public bool Permanent { get; } = permanent;

    /// <summary>How long the service asked us to wait, if it said.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
