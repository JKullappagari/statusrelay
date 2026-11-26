using System.Diagnostics;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using System.Text.RegularExpressions;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Uptime check for a plain endpoint: an unreachable or wrong response is an outage, not a failure to
/// read a source. Tries twice before reporting, so one dropped request raises no alert.
/// Settings: expectedStatus (default: any 2xx), contains (text the body must include), retryDelaySeconds (default 5).
/// </summary>
public sealed class HttpProbeAdapter(IHttpClientFactory httpFactory, ConnectionAuthenticator connections) : ISourceAdapter
{
    public const string HttpClientName = "statusrelay-probe";

    public string Type => SourceTypes.HttpProbe;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var (problem, elapsed) = await CheckAsync(source, cancellationToken);
        if (problem is not null)
        {
            var delay = int.TryParse(source.Setting("retryDelaySeconds"), out var seconds) ? seconds : 5;
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, delay)), cancellationToken);
            (problem, elapsed) = await CheckAsync(source, cancellationToken);
        }
        return ToSnapshot(source, problem, elapsed);
    }

    public static SourceSnapshot ToSnapshot(SourceDefinition source, string? problem, TimeSpan elapsed)
    {
        if (problem is null)
            return new SourceSnapshot { Overall = ServiceHealth.Operational, Description = $"Responded in {elapsed.TotalMilliseconds:0} ms." };

        return new SourceSnapshot
        {
            Overall = ServiceHealth.MajorOutage,
            Description = problem,
            Incidents =
            [
                new IncidentInfo
                {
                    ExternalId = "probe",
                    Title = $"{(string.IsNullOrWhiteSpace(source.Name) ? source.Url : source.Name)} is not responding as expected",
                    State = IncidentState.Investigating,
                    Impact = ServiceHealth.MajorOutage,
                    LatestMessage = problem,
                    Url = source.Url,
                },
            ],
        };
    }

    private async Task<(string? Problem, TimeSpan Elapsed)> CheckAsync(SourceDefinition source, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            await connections.ApplyAsync(request, source.Connection, null, ct);
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return (Evaluate((int)response.StatusCode, body, source.Setting("expectedStatus"), source.Setting("contains")), clock.Elapsed);
        }
        catch (HttpRequestException ex)
        {
            return ($"Could not connect ({ex.HttpRequestError}).", clock.Elapsed);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ("The request timed out.", clock.Elapsed);
        }
    }

    /// <summary>What is wrong with a response, or null if it is as expected.</summary>
    public static string? Evaluate(int status, string body, string? expectedStatus, string? contains)
    {
        if (int.TryParse(expectedStatus, out var expected))
        {
            if (status != expected) return $"Expected status {expected} but got {status}.";
        }
        else if (status is < 200 or >= 300)
        {
            return $"Got status {status}.";
        }
        if (contains is not null && !body.Contains(contains, StringComparison.OrdinalIgnoreCase))
            return $"The response did not include \"{contains}\".";
        return null;
    }
}

/// <summary>
/// Last resort for status pages with no feed: watches the page's visible text and reports when it changes.
/// It cannot tell what a change means, so its health stays unknown rather than claiming all is well.
/// Settings: selector (a CSS selector for the part of the page to watch), startMarker and endMarker
/// (watch only the text between them), ignore (a pattern to remove, such as a clock).
/// </summary>
public sealed partial class PageChangeAdapter(IHttpClientFactory httpFactory) : ISourceAdapter
{
    /// <summary>Enough for a status page, and keeps stored state small.</summary>
    private const int MaxTextLength = 20_000;

    public string Type => SourceTypes.PageChange;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var html = await AdapterSupport.GetStringAsync(httpFactory.CreateClient(AdapterSupport.HttpClientName), source.Url, cancellationToken);
        var text = ExtractText(html, source.Setting("startMarker"), source.Setting("endMarker"), source.Setting("ignore"), source.Setting("selector"));
        return new SourceSnapshot { Overall = ServiceHealth.Unknown, Description = "Watching this page for changes.", PageText = text };
    }

    public static string ExtractText(string html, string? startMarker, string? endMarker, string? ignore, string? selector = null)
    {
        if (selector is not null) html = SelectHtml(html, selector);

        // A regular expression from settings runs on a stranger's page, so it gets a time limit.
        var withoutCode = HiddenContent().Replace(html, " ");
        var text = System.Net.WebUtility.HtmlDecode(Tags().Replace(withoutCode, " "));

        if (startMarker is not null)
        {
            var start = text.IndexOf(startMarker, StringComparison.OrdinalIgnoreCase);
            if (start < 0) throw new SourceFormatException($"The page no longer contains the start marker \"{startMarker}\".");
            text = text[start..];
        }
        if (endMarker is not null)
        {
            var end = text.IndexOf(endMarker, StringComparison.OrdinalIgnoreCase);
            if (end < 0) throw new SourceFormatException($"The page no longer contains the end marker \"{endMarker}\".");
            text = text[..end];
        }
        if (ignore is not null)
        {
            try
            {
                text = Regex.Replace(text, ignore, " ", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException)
            {
                throw new SourceFormatException($"The ignore pattern \"{ignore}\" is not valid.");
            }
            catch (RegexMatchTimeoutException)
            {
                throw new SourceFormatException($"The ignore pattern \"{ignore}\" took too long to run.");
            }
        }

        var clean = Whitespace().Replace(text, " ").Trim();
        return clean.Length <= MaxTextLength ? clean : clean[..MaxTextLength];
    }

    /// <summary>A selector that matches nothing is a failure, not an empty page: otherwise a redesign would look like a change, then silence.</summary>
    private static string SelectHtml(string html, string selector)
    {
        using var document = new HtmlParser().ParseDocument(html);
        try
        {
            var found = document.QuerySelectorAll(selector);
            if (found.Length == 0) throw new SourceFormatException($"Nothing on the page matches the selector \"{selector}\".");
            return string.Join(" ", found.Select(e => e.OuterHtml));
        }
        catch (DomException)
        {
            throw new SourceFormatException($"\"{selector}\" is not a valid CSS selector.");
        }
    }

    [GeneratedRegex(@"<(script|style|noscript|svg)\b[^>]*>.*?</\1\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex HiddenContent();

    [GeneratedRegex("<[^>]+>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
