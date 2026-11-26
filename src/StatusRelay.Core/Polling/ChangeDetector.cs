using StatusRelay.Core.Model;

namespace StatusRelay.Core.Polling;

/// <summary>
/// Compares a new snapshot with the previous one and produces the events worth relaying:
/// new incidents, status changes, new updates, resolutions and component changes.
/// The first successful poll of a source only records a baseline and raises no events,
/// so adding a source does not flood channels with incidents that were already open.
/// </summary>
public static class ChangeDetector
{
    /// <summary>Above this many component changes in one poll, a single summary event is raised instead.</summary>
    public const int MaxComponentEvents = 5;

    public sealed record Result(IReadOnlyList<StatusEvent> Events, IReadOnlyDictionary<string, DateTimeOffset> FirstSeen);

    public static Result Compare(string sourceId, string sourceName, SourceSnapshot? previous, IReadOnlyDictionary<string, DateTimeOffset>? previousFirstSeen, SourceSnapshot current, DateTimeOffset now)
    {
        var firstSeen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var incident in current.Incidents)
        {
            firstSeen[incident.ExternalId] = previousFirstSeen is not null && previousFirstSeen.TryGetValue(incident.ExternalId, out var seen)
                ? seen
                : now;
        }

        if (previous is null) return new Result([], firstSeen);

        var events = new List<StatusEvent>();
        StatusEvent Event(StatusEventKind kind, IncidentInfo incident, string? message = null) => new()
        {
            At = now,
            SourceId = sourceId,
            SourceName = sourceName,
            Kind = kind,
            IncidentId = incident.ExternalId,
            Title = incident.Title,
            State = incident.State,
            Impact = incident.Impact,
            Message = message ?? incident.LatestMessage,
            Url = incident.Url,
            Components = incident.AffectedComponents,
        };

        var before = previous.Incidents.GroupBy(i => i.ExternalId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var after = current.Incidents.GroupBy(i => i.ExternalId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var (id, incident) in after)
        {
            if (!before.TryGetValue(id, out var old))
            {
                events.Add(Event(incident.State switch
                {
                    IncidentState.MaintenanceScheduled => StatusEventKind.MaintenanceScheduled,
                    IncidentState.MaintenanceInProgress => StatusEventKind.MaintenanceStarted,
                    _ => StatusEventKind.IncidentOpened,
                }, incident));
                continue;
            }

            if (old.State != incident.State)
            {
                var kind = incident.State == IncidentState.MaintenanceInProgress && old.State == IncidentState.MaintenanceScheduled
                    ? StatusEventKind.MaintenanceStarted
                    : StatusEventKind.IncidentUpdated;
                events.Add(Event(kind, incident));
            }
            else if (IsNewer(incident.UpdatedAt, old.UpdatedAt) || (incident.LatestMessage is not null && incident.LatestMessage != old.LatestMessage))
            {
                events.Add(Event(StatusEventKind.IncidentUpdated, incident));
            }
        }

        foreach (var (id, old) in before)
        {
            if (after.ContainsKey(id)) continue;
            var closed = old with
            {
                State = old.IsMaintenance ? IncidentState.MaintenanceCompleted : IncidentState.Resolved,
            };
            events.Add(Event(old.IsMaintenance ? StatusEventKind.MaintenanceCompleted : StatusEventKind.IncidentResolved, closed,
                old.IsMaintenance ? "Maintenance is no longer listed as active." : "The incident is no longer listed as open."));
        }

        events.AddRange(ComponentChanges(sourceId, sourceName, previous, current, now));

        if (previous.PageText is { } oldText && current.PageText is { } newText && oldText != newText)
        {
            events.Add(new StatusEvent
            {
                At = now,
                SourceId = sourceId,
                SourceName = sourceName,
                Kind = StatusEventKind.PageChanged,
                Title = "The page has changed",
                Message = DescribeChange(oldText, newText),
            });
        }
        return new Result(events, firstSeen);
    }

    /// <summary>The new text around where it first differs from the old.</summary>
    internal static string DescribeChange(string oldText, string newText)
    {
        var at = 0;
        while (at < oldText.Length && at < newText.Length && oldText[at] == newText[at]) at++;
        if (at >= newText.Length) return "Text was removed from the page.";

        var start = Math.Max(0, at - 60);
        var length = Math.Min(300, newText.Length - start);
        return $"Now reads: {(start > 0 ? "…" : "")}{newText.Substring(start, length)}{(start + length < newText.Length ? "…" : "")}";
    }

    private static IEnumerable<StatusEvent> ComponentChanges(string sourceId, string sourceName, SourceSnapshot previous, SourceSnapshot current, DateTimeOffset now)
    {
        var before = previous.Components.GroupBy(c => c.FullName).ToDictionary(g => g.Key, g => g.First().Health, StringComparer.OrdinalIgnoreCase);
        var changes = current.Components
            .Where(c => before.TryGetValue(c.FullName, out var old) && old != c.Health && c.Health != ServiceHealth.Unknown && old != ServiceHealth.Unknown)
            .Select(c => (c.FullName, Old: before[c.FullName], New: c.Health))
            .ToList();

        if (changes.Count == 0) yield break;

        if (changes.Count > MaxComponentEvents)
        {
            var worst = changes.Select(c => c.New).Worst();
            yield return new StatusEvent
            {
                At = now,
                SourceId = sourceId,
                SourceName = sourceName,
                Kind = StatusEventKind.ComponentChanged,
                Title = $"{changes.Count} components changed status",
                Impact = worst,
                Message = string.Join("; ", changes.Take(10).Select(c => $"{c.FullName}: {c.Old.ToDisplay()} → {c.New.ToDisplay()}"))
                          + (changes.Count > 10 ? $"; and {changes.Count - 10} more" : ""),
                Components = changes.Select(c => c.FullName).ToList(),
            };
            yield break;
        }

        foreach (var change in changes)
        {
            yield return new StatusEvent
            {
                At = now,
                SourceId = sourceId,
                SourceName = sourceName,
                Kind = StatusEventKind.ComponentChanged,
                Title = change.FullName,
                Impact = change.New,
                Message = $"{change.Old.ToDisplay()} → {change.New.ToDisplay()}",
                Components = [change.FullName],
            };
        }
    }

    private static bool IsNewer(DateTimeOffset? candidate, DateTimeOffset? baseline) =>
        candidate is { } c && (baseline is null || c > baseline.Value);
}
