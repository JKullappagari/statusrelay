using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Any RSS 2.0 or Atom feed. Status feeds list both open and resolved incidents, so each item's
/// current state is read from the first status keyword in its body (feeds put the newest update first).
///
/// Settings:
///   lookbackDays       – ignore items older than this (default 7).
///   activeWindowHours  – an item with no recognisable status keyword counts as open if it is newer
///                        than this (default 24). Suits feeds such as Azure status that only list current issues.
///   unknownIsActive    – set to "false" to ignore items with no status keyword.
/// </summary>
public sealed class RssAdapter(IHttpClientFactory httpFactory, TimeProvider clock) : ISourceAdapter
{
    public string Type => SourceTypes.Rss;

    public Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken) =>
        FetchFeedAsync(source, source.Url, cancellationToken);

    public async Task<SourceSnapshot> FetchFeedAsync(SourceDefinition source, string feedUrl, CancellationToken cancellationToken)
    {
        var xml = await AdapterSupport.GetStringAsync(httpFactory.CreateClient(AdapterSupport.HttpClientName), feedUrl, cancellationToken);
        return Parse(xml, source, clock.GetUtcNow());
    }

    public static SourceSnapshot Parse(string xml, SourceDefinition source, DateTimeOffset now)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new SourceFormatException("Feed is not valid XML.", ex);
        }

        var lookback = TimeSpan.FromDays(ReadDouble(source.Setting("lookbackDays"), 7));
        var activeWindow = TimeSpan.FromHours(ReadDouble(source.Setting("activeWindowHours"), 24));
        var unknownIsActive = !string.Equals(source.Setting("unknownIsActive"), "false", StringComparison.OrdinalIgnoreCase);

        var incidents = new List<IncidentInfo>();
        foreach (var entry in ReadEntries(doc))
        {
            var published = entry.Updated ?? entry.Published;
            if (StatusSaysAllIsWell(entry.Status)) continue;
            // An item whose status element says something is wrong is open however old it is, so the age limits don't apply.
            var statusSaysOpen = !string.IsNullOrWhiteSpace(entry.Status);
            if (!statusSaysOpen && published is { } p && now - p > lookback) continue;

            var state = StatusText.FirstStateIn(entry.Body);
            if (state == IncidentState.Unknown)
            {
                if (!statusSaysOpen && !unknownIsActive) continue;
                if (!statusSaysOpen && published is { } q && now - q > activeWindow) continue;
                state = IncidentState.Investigating;
            }
            if (state.IsClosed()) continue;

            incidents.Add(new IncidentInfo
            {
                ExternalId = entry.Id ?? entry.Link ?? entry.Title,
                Title = entry.Title,
                State = state,
                Impact = state.IsMaintenance() ? ServiceHealth.Maintenance : ServiceHealth.Degraded,
                StartedAt = entry.Published,
                UpdatedAt = entry.Updated ?? entry.Published,
                LatestMessage = FirstUpdateText(entry.Body),
                Url = entry.Link,
            });
        }

        // The same incident can appear more than once in some feeds; keep the newest.
        var unique = incidents
            .GroupBy(i => i.ExternalId)
            .Select(g => g.OrderByDescending(i => i.UpdatedAt ?? DateTimeOffset.MinValue).First())
            .ToList();

        var (_, kept) = AdapterSupport.ApplyFilter(source, [], unique);
        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall([], kept),
            Description = doc.Root?.Element("channel")?.Element("title")?.Value ?? doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value,
            Incidents = kept,
        };
    }

    /// <param name="Status">A per-item status element, which some feeds (Microsoft's) carry instead of status words in the text.</param>
    private sealed record FeedEntry(string Title, string? Id, string? Link, string? Body, DateTimeOffset? Published, DateTimeOffset? Updated, string? Status = null);

    /// <summary>
    /// Status element values that mean nothing is wrong. Microsoft's feeds always hold one item per service and
    /// rebuild it every few minutes, with &lt;status&gt;Available&lt;/status&gt; when all is well.
    /// </summary>
    private static bool StatusSaysAllIsWell(string? status) =>
        status?.Replace(" ", "").Trim().ToLowerInvariant() is "available" or "operational" or "normal" or "serviceoperational"
            or "resolved" or "restored" or "servicerestored" or "falsepositive";

    private static IEnumerable<FeedEntry> ReadEntries(XDocument doc)
    {
        var root = doc.Root;
        if (root is null) yield break;

        if (root.Name.LocalName == "rss" || root.Name.LocalName == "RDF")
        {
            foreach (var item in root.Descendants().Where(e => e.Name.LocalName == "item"))
            {
                string? Child(string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
                yield return new FeedEntry(
                    Title: (Child("title") ?? "Untitled").Trim(),
                    Id: Child("guid")?.Trim(),
                    Link: Child("link")?.Trim(),
                    Body: Child("description") ?? Child("encoded"),
                    Published: ParseFeedDate(Child("pubDate") ?? Child("date")),
                    Updated: null,
                    Status: Child("status")?.Trim());
            }
            yield break;
        }

        if (root.Name.LocalName == "feed")
        {
            foreach (var entry in root.Elements().Where(e => e.Name.LocalName == "entry"))
            {
                string? Child(string name) => entry.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
                var link = entry.Elements().Where(e => e.Name.LocalName == "link")
                    .OrderBy(e => (string?)e.Attribute("rel") is null or "alternate" ? 0 : 1)
                    .Select(e => (string?)e.Attribute("href"))
                    .FirstOrDefault();
                yield return new FeedEntry(
                    Title: (Child("title") ?? "Untitled").Trim(),
                    Id: Child("id")?.Trim(),
                    Link: link,
                    Body: Child("content") ?? Child("summary"),
                    Published: ParseFeedDate(Child("published")),
                    Updated: ParseFeedDate(Child("updated")));
            }
            yield break;
        }

        throw new SourceFormatException($"Unrecognised feed format: <{root.Name.LocalName}>.");
    }

    /// <summary>Feeds often contain the full update history; show only the newest paragraph.</summary>
    private static string? FirstUpdateText(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        // Statuspage feeds start each update with a small date line; it adds nothing here.
        var cleaned = System.Text.RegularExpressions.Regex.Replace(body, "<small>.*?</small>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        var firstParagraph = cleaned
            .Split(["</p>", "\n\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => AdapterSupport.PlainText(p, 400))
            .FirstOrDefault(p => !string.IsNullOrEmpty(p));
        return firstParagraph ?? AdapterSupport.PlainText(body, 400);
    }

    private static DateTimeOffset? ParseFeedDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        // RFC 822 dates ("Tue, 27 Oct 2026 19:47:00 +0000") sometimes use zone names.
        foreach (var zone in new[] { " GMT", " UTC", " UT", " Z" })
            if (text.EndsWith(zone, StringComparison.Ordinal)) text = text[..^zone.Length] + " +0000";
        // The weekday is redundant and sometimes wrong in real feeds, so it is ignored.
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^[A-Za-z]{3},\s*", "");
        string[] formats = ["d MMM yyyy HH:mm:ss zzz", "d MMM yyyy HH:mm zzz"];
        foreach (var format in formats)
        {
            var normalised = System.Text.RegularExpressions.Regex.Replace(text, @"([+-]\d{2})(\d{2})$", "$1:$2");
            if (DateTimeOffset.TryParseExact(normalised, format, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var exact))
                return exact.ToUniversalTime();
        }
        return AdapterSupport.ParseDate(text);
    }

    private static double ReadDouble(string? text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;
}
