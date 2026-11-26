using Microsoft.Extensions.Logging;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Polling;

/// <summary>
/// Receives every batch of detected events. Notification channels (email, Teams, Slack, webhooks)
/// plug in here: register an implementation in DI and it is called after each poll that found changes.
/// </summary>
public interface IStatusEventSink
{
    Task HandleAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct);
}

/// <summary>Writes each event to the application log. Always registered.</summary>
public sealed class LoggingEventSink(ILogger<LoggingEventSink> logger) : IStatusEventSink
{
    public Task HandleAsync(IReadOnlyList<StatusEvent> events, CancellationToken ct)
    {
        foreach (var e in events)
            logger.LogInformation("[{Source}] {Kind}: {Title} ({State}, {Impact})", e.SourceName, e.Kind, e.Title, e.State, e.Impact);
        return Task.CompletedTask;
    }
}
