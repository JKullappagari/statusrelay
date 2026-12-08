using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using StatusRelay.Core.Configuration;

namespace StatusRelay.Core.Sources;

public sealed record DetectionResult(string? Type, string Url, string? Name, Dictionary<string, string> Settings, string Explanation)
{
    public bool Success => Type is not null;

    /// <summary>
    /// When one page has several feeds to choose from (Microsoft's covers Microsoft 365, consumer apps, Power Platform
    /// and Azure), every one that loaded, the first being the one the result itself describes. Otherwise empty.
    /// </summary>
    public IReadOnlyList<DetectionChoice> Choices { get; init; } = [];
}

/// <summary>One of the feeds a page offers.</summary>
public sealed record DetectionChoice(string Name, string Type, string Url, Dictionary<string, string> Settings, string Explanation);

/// <summary>
/// Works out which adapter suits a status page URL, so users can simply paste the address of
/// the page they normally look at.
/// </summary>
public sealed partial class SourceTypeDetector(IHttpClientFactory httpFactory)
{
    /// <summary>The client for detection asked for through the API: it only ever connects to public addresses.</summary>
    public const string PublicHttpClientName = "StatusRelay.Detect";

    /// <param name="publicOnly">
    /// True when someone asked through the API, so every request, redirect and linked feed must stay on public
    /// addresses. False for an "auto" source in the config, which an admin may point at an internal page.
    /// </param>
    public async Task<DetectionResult> DetectAsync(string url, CancellationToken ct, bool publicOnly = false)
    {
        var baseUrl = AdapterSupport.BaseUrl(url);
        var http = httpFactory.CreateClient(publicOnly ? PublicHttpClientName : AdapterSupport.HttpClientName);

        // 0. Pages built in the browser, whose feed can't be found from the page itself.
        var host = new Uri(baseUrl).Host;
        if (await TryKnownPageAsync(http, host, ct) is { } known)
            return known;

        // 1. Atlassian Statuspage exposes a predictable JSON endpoint.
        var statuspage = await TryGetAsync(http, baseUrl + "/api/v2/summary.json", ct);
        if (statuspage is not null && LooksLikeStatuspage(statuspage, out var pageName))
            return new DetectionResult(SourceTypes.Statuspage, baseUrl, pageName, [], "Atlassian Statuspage (found /api/v2/summary.json).");

        // 2. Otherwise inspect the page itself.
        var (html, finalUrl) = await TryGetPageAsync(http, url, ct);
        if (html is null)
            return new DetectionResult(null, url, null, [], "The page could not be loaded.");

        // An old address (status.office.com) may redirect to a known page.
        if (finalUrl is not null && !string.Equals(finalUrl.Host, host, StringComparison.OrdinalIgnoreCase)
            && await TryKnownPageAsync(http, finalUrl.Host, ct) is { } redirected)
            return redirected;

        if (LooksLikeFeed(html))
            return new DetectionResult(SourceTypes.Rss, url, TitleOf(html), [], "The URL is an RSS or Atom feed.");

        if (html.Contains("status.io", StringComparison.OrdinalIgnoreCase) && StatusIoAdapter.FindPageIdInHtml(html) is { } pageId)
            return new DetectionResult(SourceTypes.StatusIo, baseUrl, TitleOf(html), new() { ["pageId"] = pageId }, "Status.io page.");

        if (html.Contains("incident.io", StringComparison.OrdinalIgnoreCase))
            return new DetectionResult(SourceTypes.IncidentIo, baseUrl, TitleOf(html), [], "incident.io page (read through its RSS feed).");

        // AdminLabs pages have no feed, but link to their own page id, whose JSON reply has everything.
        if (AdminLabsAdapter.FindPageIdInHtml(html) is { } adminLabsId)
        {
            var origin = AdminLabsAdapter.Origin((finalUrl ?? new Uri(url)).ToString());
            var api = await TryGetAsync(http, AdminLabsAdapter.ApiUrl(origin, adminLabsId), ct);
            if (api is not null && IsJson(api) && api.Contains("\"status_page_id\"", StringComparison.Ordinal))
                return new DetectionResult(SourceTypes.AdminLabs, origin, TitleOf(html), new() { ["pageId"] = adminLabsId },
                    "AdminLabs page (read through its status API).");
        }

        if (FeedLink().Match(html) is { Success: true } link)
        {
            var feedUrl = new Uri(new Uri(url), WebUtility.HtmlDecode(link.Groups["href"].Value)).ToString();
            return new DetectionResult(SourceTypes.Rss, feedUrl, TitleOf(html), [], "The page links to a feed.");
        }

        return new DetectionResult(null, url, TitleOf(html), [],
            "No known status platform or feed found. Use the json type with field mappings, or page-change monitoring when it is available.");
    }

    /// <summary>A status page that is built in the browser, so its feeds have to be known in advance.</summary>
    /// <param name="Explanation">Shown when the page has more than one feed to choose from.</param>
    private sealed record KnownPage(string[] Hosts, string Explanation, DetectionChoice[] Feeds);

    private static readonly DetectionChoice AzureFeed = new("Azure", SourceTypes.Rss,
        "https://rssfeed.azure.status.microsoft/en-us/status/feed/", [],
        "Azure's public status, read through its feed. For the health of your own subscriptions, use the Azure Service Health type with a connection.");

    private static readonly KnownPage[] KnownPages =
    [
        new(["status.cloud.microsoft", "status.office.com", "status.office365.com"],
            "Microsoft's status page is built in the browser, so it is read through its feeds. It has one for each of these; choose which to add.",
            [
                new("Microsoft 365", SourceTypes.Rss, "https://status.cloud.microsoft/api/feed/mac", [],
                    "Microsoft's public status for Microsoft 365 business services. For the health of your own tenant, use the Microsoft 365 type with a connection."),
                new("Microsoft 365 consumer apps", SourceTypes.Json, "https://status.cloud.microsoft/api/posts/m365Consumer",
                    new()
                    {
                        ["itemsPath"] = "$",
                        ["statusPath"] = "Status",
                        ["closedStatuses"] = "Operational,Available,Service restored,Resolved",
                        ["titlePath"] = "Title",
                        ["messagePath"] = "Message",
                        ["idPath"] = "ServiceWorkloadName",
                        ["updatedPath"] = "LastUpdatedTime",
                        ["impactPath"] = "Status",
                    },
                    "Consumer apps such as Teams Free, Copilot, To Do and Office for the web. Only apps with a problem show as incidents."),
                new("Power Platform", SourceTypes.Rss, "https://status.cloud.microsoft/api/feed/ppac", [],
                    "Problems reaching the Power Platform admin center. The health of Power Platform and Dynamics 365 themselves is in the Microsoft 365 admin center: use the Microsoft 365 type with a connection."),
                AzureFeed,
            ]),
        new(["azure.status.microsoft", "status.azure.com"], AzureFeed.Explanation, [AzureFeed]),
        new(["status.zendesk.com"], "",
            [
                new("Zendesk", SourceTypes.Zendesk, "https://status.zendesk.com", [],
                    "Zendesk status page, read through its status API (the page itself is built in the browser). It lists open incidents and "
                    + "maintenance, not components."),
            ]),
    ];

    /// <summary>
    /// The feeds of a known page that load, if the host is one. If Microsoft moves a feed it is left out, and if
    /// none load, detection carries on as for any other page rather than suggesting addresses that don't work.
    /// </summary>
    private static async Task<DetectionResult?> TryKnownPageAsync(HttpClient http, string host, CancellationToken ct)
    {
        var page = KnownPages.FirstOrDefault(p => p.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase));
        if (page is null) return null;

        var loaded = await Task.WhenAll(page.Feeds.Select(async feed =>
        {
            // The zendesk type takes the page address and adds its API paths itself, so check one of those.
            var checkUrl = feed.Type == SourceTypes.Zendesk ? feed.Url + "/api/incidents/active" : feed.Url;
            var body = await TryGetAsync(http, checkUrl, ct);
            var works = body is not null && feed.Type switch
            {
                SourceTypes.Rss => LooksLikeFeed(body),
                SourceTypes.Zendesk => IsJson(body) && body.Contains("\"data\"", StringComparison.Ordinal),
                _ => IsJson(body),
            };
            return works ? feed : null;
        }));
        var choices = loaded.OfType<DetectionChoice>().ToList();
        if (choices.Count == 0) return null;

        var first = choices[0];
        return new DetectionResult(first.Type, first.Url, first.Name, new(first.Settings),
            choices.Count > 1 ? page.Explanation : first.Explanation)
        {
            Choices = choices.Count > 1 ? choices : [],
        };
    }

    private static bool IsJson(string body)
    {
        try
        {
            using var _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Adds https:// to an address typed without a scheme, such as "status.example.com".</summary>
    public static string NormaliseUrl(string? url)
    {
        var text = (url ?? "").Trim();
        return text.Length > 0 && !text.Contains("://", StringComparison.Ordinal) ? "https://" + text : text;
    }

    private static async Task<string?> TryGetAsync(HttpClient http, string url, CancellationToken ct) =>
        (await TryGetPageAsync(http, url, ct)).Body;

    /// <summary>The body and the address it finally came from, after redirects.</summary>
    private static async Task<(string? Body, Uri? FinalUrl)> TryGetPageAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, ct);
            return response.IsSuccessStatusCode
                ? (await response.Content.ReadAsStringAsync(ct), response.RequestMessage?.RequestUri)
                : (null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private static bool LooksLikeStatuspage(string body, out string? name)
    {
        name = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.Obj("page") is { } page && root.Obj("status") is not null)
            {
                name = page.Str("name");
                return true;
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }

    private static bool LooksLikeFeed(string body)
    {
        var start = body.TrimStart()[..Math.Min(400, body.TrimStart().Length)];
        return start.Contains("<rss", StringComparison.OrdinalIgnoreCase) || start.Contains("<feed", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TitleOf(string html) =>
        TitleTag().Match(html) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;

    /// <summary>
    /// Rejects URLs that are not plain http(s) or that point at loopback, private or link-local addresses, with a
    /// clear message up front. The real guard is <see cref="PublicAddresses.ConnectAsync"/> on every connection.
    /// </summary>
    public static async Task<string?> ValidatePublicUrlAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "Enter a full http:// or https:// address.";

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(uri.Host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(uri.Host, ct);
        }
        catch (SocketException)
        {
            return $"The host '{uri.Host}' could not be found.";
        }

        return addresses.Any(PublicAddresses.IsPrivate) ? PublicAddresses.Refused : null;
    }

    [GeneratedRegex(@"<link[^>]+type=[""']application/(?:rss|atom)\+xml[""'][^>]*href=[""'](?<href>[^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex FeedLink();

    [GeneratedRegex(@"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex TitleTag();
}
