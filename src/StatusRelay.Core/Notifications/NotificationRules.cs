using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Notifications;

/// <summary>Decides which channel gets which event, and whether quiet hours hold it back.</summary>
public static class NotificationRules
{
    /// <summary>
    /// What a channel relays unless it lists its own events. Scheduled maintenance and component changes
    /// are left out: on large pages such as Cloudflare they run to dozens a day.
    /// </summary>
    public static readonly IReadOnlyList<StatusEventKind> DefaultEvents =
    [
        StatusEventKind.IncidentOpened,
        StatusEventKind.IncidentUpdated,
        StatusEventKind.IncidentResolved,
        StatusEventKind.SourceFailing,
        StatusEventKind.SourceRecovered,
        StatusEventKind.PageChanged,
    ];

    public static bool Matches(ChannelDefinition channel, StatusEvent e)
    {
        var kinds = channel.Events.Count == 0
            ? DefaultEvents
            : channel.Events.Select(k => Enum.TryParse<StatusEventKind>(k, ignoreCase: true, out var kind) ? kind : (StatusEventKind?)null).OfType<StatusEventKind>().ToList();
        if (!kinds.Contains(e.Kind)) return false;

        // Advisories only come to channels that ask for them by name, and a provider list is about status pages, so it
        // doesn't apply. Listing "security-advisories" among the providers, as older configs did, still works.
        if (e.Kind is StatusEventKind.AdvisoryAlert or StatusEventKind.AdvisoryDigest) return true;

        if (channel.Sources.Count > 0 && !channel.Sources.Any(s =>
                string.Equals(s, e.SourceId, StringComparison.OrdinalIgnoreCase) || string.Equals(s, e.SourceName, StringComparison.OrdinalIgnoreCase)))
            return false;

        // "We can't read this source" has no severity or components, and must not be filtered out by them.
        if (e.Kind is StatusEventKind.SourceFailing or StatusEventKind.SourceRecovered or StatusEventKind.PageChanged
            or StatusEventKind.AdvisoryAlert or StatusEventKind.AdvisoryDigest)
            return true;

        if (ParseImpact(channel.MinimumImpact) is { } minimum && e.Impact < minimum) return false;

        // An event that names no components may affect anything, so it is kept, as source filters do.
        if (channel.Components.Count > 0 && e.Components.Count > 0 && !e.Components.Any(name =>
                channel.Components.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase))))
            return false;

        return true;
    }

    /// <summary>When a held event should go out, or null to send it now.</summary>
    public static DateTimeOffset? HoldUntil(ChannelDefinition channel, StatusEvent e, DateTimeOffset now)
    {
        if (channel.QuietHours is not { } quiet) return null;
        if (ParseImpact(quiet.BelowImpact) is { } urgent && e.Impact >= urgent) return null;
        return QuietHoursEnd(quiet, now);
    }

    /// <summary>The end of the current quiet period, or null when now is outside quiet hours.</summary>
    public static DateTimeOffset? QuietHoursEnd(QuietHoursOptions quiet, DateTimeOffset now)
    {
        if (!TimeOnly.TryParse(quiet.Start, out var start) || !TimeOnly.TryParse(quiet.End, out var end) || start == end) return null;

        var zone = FindZone(quiet.TimeZone) ?? TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var time = TimeOnly.FromDateTime(local.DateTime);
        var inside = start < end ? time >= start && time < end : time >= start || time < end;
        if (!inside) return null;

        var day = DateOnly.FromDateTime(local.DateTime);
        if (time >= end) day = day.AddDays(1);
        var endLocal = day.ToDateTime(end);
        return new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal));
    }

    /// <summary>Mistakes in a channel's rules, in plain words. A channel with problems sends nothing.</summary>
    public static string? FindProblem(ChannelDefinition channel)
    {
        if (!string.IsNullOrWhiteSpace(channel.MinimumImpact) && ParseImpact(channel.MinimumImpact) is null)
            return $"MinimumImpact '{channel.MinimumImpact}' is not a severity. Use Maintenance, Degraded, PartialOutage or MajorOutage.";

        var badEvent = channel.Events.FirstOrDefault(k => !Enum.TryParse<StatusEventKind>(k, ignoreCase: true, out _));
        if (badEvent is not null)
            return $"'{badEvent}' is not an event type. Use: {string.Join(", ", Enum.GetNames<StatusEventKind>())}.";

        if (channel.QuietHours is { } quiet)
        {
            if (!TimeOnly.TryParse(quiet.Start, out var start) || !TimeOnly.TryParse(quiet.End, out var end))
                return "QuietHours needs a Start and End time, for example 22:00 and 07:00.";
            if (start == end) return "QuietHours Start and End are the same time.";
            if (!string.IsNullOrWhiteSpace(quiet.TimeZone) && FindZone(quiet.TimeZone) is null)
                return $"QuietHours time zone '{quiet.TimeZone}' was not found on this server.";
            if (ParseImpact(quiet.BelowImpact) is null)
                return $"QuietHours BelowImpact '{quiet.BelowImpact}' is not a severity. Use Maintenance, Degraded, PartialOutage or MajorOutage.";
        }
        return null;
    }

    private static ServiceHealth? ParseImpact(string? text) =>
        Enum.TryParse<ServiceHealth>(text, ignoreCase: true, out var impact) && impact > ServiceHealth.Operational && !int.TryParse(text, out _) ? impact : null;

    private static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }
}
