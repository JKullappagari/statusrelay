using System.Globalization;
using System.Text.RegularExpressions;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Notifications;

/// <summary>A notification ready to send. Channels format it for their own service.</summary>
public sealed record NotificationMessage
{
    public required string Title { get; init; }
    public required string Body { get; init; }

    /// <summary>The vendor's page for this incident, and the dashboard. Only ever http or https.</summary>
    public string? Url { get; init; }
    public string? DashboardUrl { get; init; }

    public ServiceHealth Impact { get; init; }

    /// <summary>True when the news is good: resolved, completed or readable again.</summary>
    public bool IsGoodNews { get; init; }

    /// <summary>The events behind this message. More than one for a quiet-hours summary.</summary>
    public IReadOnlyList<StatusEvent> Events { get; init; } = [];

    /// <summary>The body with links spelled out, for channels that have no buttons.</summary>
    public string TextWithLinks =>
        string.Join("\n", new[] { Body, Url is null ? null : $"Status page: {Url}", DashboardUrl is null ? null : $"Dashboard: {DashboardUrl}" }.Where(p => !string.IsNullOrEmpty(p)));
}

/// <summary>
/// Turns events into messages. Templates can use {source}, {title}, {event}, {status}, {severity},
/// {components}, {message}, {url}, {dashboard} and {time}.
/// </summary>
public static partial class MessageRenderer
{
    private const int MaxComponentsShown = 10;
    private const int MaxDigestLines = 50;

    public static NotificationMessage Render(ChannelDefinition channel, StatusEvent e, string? publicUrl)
    {
        var values = Values(e, publicUrl);
        return new NotificationMessage
        {
            Title = string.IsNullOrWhiteSpace(channel.Title) ? DefaultTitle(values) : Expand(channel.Title, values),
            Body = string.IsNullOrWhiteSpace(channel.Body) ? DefaultBody(values) : Expand(channel.Body, values),
            Url = SafeUrl(e.Url),
            DashboardUrl = SafeUrl(publicUrl),
            Impact = e.Impact,
            IsGoodNews = IsGoodNews(e),
            Events = [e],
        };
    }

    /// <summary>One message for everything held back during quiet hours. Custom templates do not apply.</summary>
    public static NotificationMessage RenderDigest(IReadOnlyList<StatusEvent> events, string? publicUrl)
    {
        var lines = events.OrderBy(e => e.At).Take(MaxDigestLines).Select(e =>
            $"{e.At.ToUniversalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture)} UTC, {e.SourceName}: {KindLabel(e.Kind)}: {e.Title}").ToList();
        if (events.Count > MaxDigestLines) lines.Add($"And {events.Count - MaxDigestLines} more.");

        return new NotificationMessage
        {
            Title = events.Count == 1 ? "1 change during quiet hours" : $"{events.Count} changes during quiet hours",
            Body = string.Join("\n", lines),
            DashboardUrl = SafeUrl(publicUrl),
            Impact = events.Select(e => e.Impact).Worst(ServiceHealth.Unknown),
            Events = events,
        };
    }

    /// <summary>A made-up event for the "Send test" button, so a channel's own templates are tried too.</summary>
    public static NotificationMessage RenderTest(ChannelDefinition channel, string? publicUrl) =>
        Render(channel, new StatusEvent
        {
            At = DateTimeOffset.UtcNow,
            SourceId = "statusrelay-test",
            SourceName = "StatusRelay",
            Kind = StatusEventKind.IncidentOpened,
            Title = "Test message",
            State = IncidentState.Investigating,
            Impact = ServiceHealth.Degraded,
            Message = "This is a test. If you can read it, this channel works.",
            Components = ["Example component"],
        }, publicUrl);

    /// <summary>
    /// Replaces each placeholder once, in one pass, so provider text containing "{title}" is left as it is.
    /// Unknown placeholders are left alone, so a typing mistake is visible in the message.
    /// </summary>
    public static string Expand(string template, IReadOnlyDictionary<string, string> values, Func<string, string>? escape = null) =>
        Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var value) ? (escape is null ? value : escape(value)) : m.Value);

    public static IReadOnlyDictionary<string, string> Values(StatusEvent e, string? publicUrl) => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["source"] = e.SourceName,
        ["title"] = e.Title,
        ["event"] = KindLabel(e.Kind),
        ["status"] = e.State == IncidentState.Unknown ? "" : e.State.ToDisplay(),
        ["severity"] = e.Impact == ServiceHealth.Unknown ? "" : e.Impact.ToDisplay(),
        ["components"] = ComponentList(e.Components),
        ["message"] = e.Message ?? "",
        ["url"] = SafeUrl(e.Url) ?? "",
        ["dashboard"] = SafeUrl(publicUrl) ?? "",
        ["time"] = e.At.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
    };

    public static string KindLabel(StatusEventKind kind) => kind switch
    {
        StatusEventKind.IncidentOpened => "New incident",
        StatusEventKind.IncidentUpdated => "Update",
        StatusEventKind.IncidentResolved => "Resolved",
        StatusEventKind.MaintenanceScheduled => "Maintenance scheduled",
        StatusEventKind.MaintenanceStarted => "Maintenance started",
        StatusEventKind.MaintenanceCompleted => "Maintenance completed",
        StatusEventKind.ComponentChanged => "Component changed",
        StatusEventKind.SourceFailing => "Cannot read source",
        StatusEventKind.SourceRecovered => "Source readable again",
        StatusEventKind.PageChanged => "Page changed",
        StatusEventKind.AdvisoryAlert => "Security advisory",
        StatusEventKind.AdvisoryDigest => "Security digest",
        _ => kind.ToString(),
    };

    /// <summary>Provider links are third-party text: anything but http and https is dropped.</summary>
    public static string? SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri.AbsoluteUri : null;

    private static string DefaultTitle(IReadOnlyDictionary<string, string> v) => $"{v["source"]}: {v["title"]}";

    private static string DefaultBody(IReadOnlyDictionary<string, string> v)
    {
        var summary = string.Join(" · ", new[] { v["event"], v["status"], v["severity"] }.Where(p => p.Length > 0).Distinct());
        var lines = new[] { summary, v["components"].Length > 0 ? $"Affects: {v["components"]}" : "", v["message"] };
        return string.Join("\n", lines.Where(l => l.Length > 0));
    }

    private static string ComponentList(IReadOnlyList<string> names) =>
        names.Count <= MaxComponentsShown
            ? string.Join("; ", names)
            : $"{string.Join("; ", names.Take(MaxComponentsShown))} and {names.Count - MaxComponentsShown} more";

    private static bool IsGoodNews(StatusEvent e) =>
        e.Kind is StatusEventKind.IncidentResolved or StatusEventKind.MaintenanceCompleted or StatusEventKind.SourceRecovered;

    [GeneratedRegex(@"\{([a-zA-Z]+)\}")]
    private static partial Regex Placeholder();
}
