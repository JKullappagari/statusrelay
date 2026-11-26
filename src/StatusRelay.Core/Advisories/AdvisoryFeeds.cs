using System.Globalization;
using System.Net;
using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Sources;

namespace StatusRelay.Core.Advisories;

/// <summary>A published vulnerability. This feed stands alone: it isn't matched against sources or the products you run.</summary>
public sealed record SecurityAdvisory
{
    public required string CveId { get; init; }

    /// <summary>The feed that first reported it: NVD, KEV or MSRC.</summary>
    public required string Source { get; init; }
    public string? Description { get; init; }

    /// <summary>What it affects, such as "Oracle Java SE" or "Microsoft Windows", when the feed says.</summary>
    public string? Product { get; init; }
    public double? Score { get; init; }

    /// <summary>Critical, High, Medium or Low, when known.</summary>
    public string? Severity { get; init; }
    public string? Vector { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public DateTimeOffset? LastModifiedAt { get; init; }

    /// <summary>On CISA's list of vulnerabilities confirmed as actively exploited.</summary>
    public bool IsExploited { get; init; }
    public DateTimeOffset? ExploitedAddedAt { get; init; }
    public IReadOnlyList<string> References { get; init; } = [];

    /// <summary>The highlight keyword this matched, if any.</summary>
    public string? Keyword { get; init; }

    /// <summary>The score is the reporting vendor's, because NVD hasn't scored it yet.</summary>
    public bool ScoredByVendor { get; init; }

    public string Link => $"https://nvd.nist.gov/vuln/detail/{Uri.EscapeDataString(CveId)}";
}

/// <summary>Reads the three public feeds. The Parse methods are separate so saved samples can test them.</summary>
public sealed class AdvisoryFeeds(IHttpClientFactory httpFactory)
{
    public const string NvdUrl = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    public const string KevUrl = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json";
    public const string MsrcUrl = "https://api.msrc.microsoft.com/cvrf/v3.0/cvrf";
    /// <summary>NVD's largest page.</summary>
    private const int NvdPageSize = 2000;

    /// <summary>Enough for NVD's 120-day limit on a date range, at a busy few hundred CVEs a day.</summary>
    private const int NvdMaxPages = 30;

    /// <summary>
    /// Everything published in the window, judged here rather than with NVD's cvssV3Severity filter. That filter
    /// only matches NVD's own score, so a CVE still "Undergoing Analysis" (scored only by the vendor that reported
    /// it, as most are for their first days or weeks) and one scored only with CVSS 4.0 never came back.
    /// </summary>
    public async Task<IReadOnlyList<SecurityAdvisory>> ReadNvdAsync(AdvisoryOptions options, DateTimeOffset now, CancellationToken ct, TimeSpan? pauseOverride = null)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        var key = string.IsNullOrWhiteSpace(options.NvdApiKey) ? null : SecretValue.Resolve(options.NvdApiKey);
        var pause = pauseOverride ?? (key is null ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(1)); // 5 or 50 requests per 30 seconds
        // NVD refuses a date range longer than 120 days.
        var start = Uri.EscapeDataString((now.AddDays(-Math.Clamp(options.MaxAgeDays, 1, 120))).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture));
        var end = Uri.EscapeDataString(now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture));

        var found = new List<SecurityAdvisory>();
        for (var page = 0; page < NvdMaxPages; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{NvdUrl}?pubStartDate={start}&pubEndDate={end}&resultsPerPage={NvdPageSize}&startIndex={page * NvdPageSize}");
            if (key is not null) request.Headers.TryAddWithoutValidation("apiKey", key);

            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"NVD returned {(int)response.StatusCode}.", null, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            // Only what would be shown is kept, so a window of a few thousand CVEs isn't all stored.
            found.AddRange(ParseNvd(doc.RootElement).Where(a => AdvisoryRules.IsShown(a, options.IncludeHigh) && AdvisoryRules.TrustsScore(a, options)));

            var total = int.TryParse(doc.RootElement.Str("totalResults"), out var count) ? count : 0;
            if ((page + 1) * NvdPageSize >= total) break;
            await Task.Delay(pause, ct);
        }
        return found;
    }

    public static IReadOnlyList<SecurityAdvisory> ParseNvd(JsonElement root) =>
        root.Array("vulnerabilities").Select(v => v.Obj("cve")).OfType<JsonElement>().Where(c => c.Str("id") is not null).Select(cve =>
        {
            var (data, byVendor) = BestMetric(cve);
            return new SecurityAdvisory
            {
                ScoredByVendor = byVendor,
                CveId = cve.Str("id")!,
                Source = "NVD",
                Description = cve.Array("descriptions").Where(d => d.Str("lang") == "en").Select(d => d.Str("value")).FirstOrDefault(),
                Product = NvdProduct(cve),
                Score = double.TryParse(data?.Str("baseScore"), CultureInfo.InvariantCulture, out var score) ? score : null,
                Severity = Capitalise(data?.Str("baseSeverity")),
                Vector = data?.Str("vectorString"),
                PublishedAt = cve.Date("published"),
                LastModifiedAt = cve.Date("lastModified"),
                References = cve.Array("references").Select(r => r.Str("url")).OfType<string>().Take(10).ToList(),
            };
        }).ToList();

    /// <summary>
    /// The product from the reporting vendor's "affected" list, which new CVEs carry, or else from the first CPE
    /// name NVD added when it analysed the CVE (cpe:2.3:a:oracle:jdk:… gives "Oracle Jdk").
    /// </summary>
    private static string? NvdProduct(JsonElement cve)
    {
        var affected = cve.Array("affected").SelectMany(a => a.Array("affectedData"))
            .FirstOrDefault(d => Known(d.Str("product")) is not null);
        if (affected.ValueKind != JsonValueKind.Undefined)
            return ProductName(affected.Str("vendor"), affected.Str("product")!);

        var cpe = cve.Array("configurations").SelectMany(c => c.Array("nodes")).SelectMany(n => n.Array("cpeMatch"))
            .Select(m => m.Str("criteria")).FirstOrDefault(c => c is not null);
        if (cpe?.Split(':') is { Length: > 4 } parts && Known(parts[4]) is not null)
        {
            static string Words(string s) => string.Join(' ', s.Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
            return ProductName(Known(parts[3]) is null ? null : Words(parts[3]), Words(parts[4]));
        }
        return null;
    }

    private static string? Known(string? text) => string.IsNullOrWhiteSpace(text) || text.Trim() is "n/a" or "*" or "-" or "unspecified" ? null : text.Trim();

    /// <summary>
    /// "Oracle Java SE" from vendor "Oracle Corporation" and product "Oracle Java SE"; "Microsoft Windows" from
    /// "Microsoft" and "Windows"; "PHP" from "The PHP Group" and "PHP". The vendor's name is added only when the
    /// product doesn't already contain it, and words such as "The" or "Inc." don't count as its name.
    /// </summary>
    public static string ProductName(string? vendor, string product)
    {
        product = product.Trim();
        var words = (Known(vendor) ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.TrimEnd('.'))
            .Where(w => w.Length > 1 && !GenericVendorWords.Contains(w))
            .ToList();
        if (words.Count == 0 || words.Any(w => product.Contains(w, StringComparison.OrdinalIgnoreCase))) return product;
        return $"{words[0]} {product}";
    }

    private static readonly HashSet<string> GenericVendorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "The", "Inc", "Corp", "Corporation", "Company", "Co", "Ltd", "Limited", "LLC", "GmbH", "AG", "SA", "Group",
        "Foundation", "Project", "Software", "Systems", "Technologies", "Team",
    };

    /// <summary>
    /// NVD's own score (Primary) when it has one, otherwise the score from the vendor that reported the CVE
    /// (Secondary), which is all there is until NVD has analysed it. CVSS 3.1 first, then 3.0, then 4.0.
    /// </summary>
    private static (JsonElement? Data, bool ByVendor) BestMetric(JsonElement cve)
    {
        var metrics = cve.Obj("metrics");
        foreach (var name in new[] { "cvssMetricV31", "cvssMetricV30", "cvssMetricV40" })
        {
            var all = metrics?.Array(name).ToList() ?? [];
            var chosen = all.FirstOrDefault(m => m.Str("type") == "Primary");
            if (chosen.ValueKind == JsonValueKind.Undefined) chosen = all.FirstOrDefault();
            if (chosen.ValueKind != JsonValueKind.Undefined && chosen.Obj("cvssData") is { } data)
                return (data, chosen.Str("type") != "Primary");
        }
        return (null, false);
    }

    public async Task<IReadOnlyList<SecurityAdvisory>> ReadKevAsync(AdvisoryOptions options, DateTimeOffset now, CancellationToken ct)
    {
        using var doc = await AdapterSupport.GetJsonAsync(httpFactory.CreateClient(AdapterSupport.HttpClientName), KevUrl, ct);
        return ParseKev(doc.RootElement, now.AddDays(-options.MaxAgeDays));
    }

    /// <summary>Only recent additions: the full list holds well over a thousand old entries.</summary>
    public static IReadOnlyList<SecurityAdvisory> ParseKev(JsonElement root, DateTimeOffset since) =>
        root.Array("vulnerabilities").Where(v => v.Str("cveID") is not null && v.Date("dateAdded") >= since).Select(v => new SecurityAdvisory
        {
            CveId = v.Str("cveID")!,
            Source = "KEV",
            Description = v.Str("shortDescription") ?? v.Str("vulnerabilityName"),
            Product = Known(v.Str("product")) is { } product ? ProductName(v.Str("vendorProject"), product) : null,
            PublishedAt = v.Date("dateAdded"),
            IsExploited = true,
            ExploitedAddedAt = v.Date("dateAdded"),
        }).ToList();

    /// <summary>The current month's release, or last month's when this month's isn't out yet.</summary>
    public async Task<IReadOnlyList<SecurityAdvisory>> ReadMicrosoftAsync(AdvisoryOptions options, DateTimeOffset now, CancellationToken ct)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        var since = now.AddDays(-options.MaxAgeDays);
        var found = new List<SecurityAdvisory>();
        foreach (var month in new[] { now, now.AddMonths(-1) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{MsrcUrl}/{month.ToString("yyyy-MMM", CultureInfo.InvariantCulture)}");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Microsoft returned {(int)response.StatusCode}.", null, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            found.AddRange(ParseMicrosoft(doc.RootElement, since, options.IncludeHigh));
        }
        return found;
    }

    public static IReadOnlyList<SecurityAdvisory> ParseMicrosoft(JsonElement root, DateTimeOffset since, bool includeHigh)
    {
        var released = root.Obj("DocumentTracking")?.Date("InitialReleaseDate");
        return root.Array("Vulnerability").Where(v => v.Str("CVE") is not null).Select(v =>
        {
            var score = v.Array("CVSSScoreSets").Select(s => s.Str("BaseScore")).FirstOrDefault();
            var parsed = double.TryParse(score, CultureInfo.InvariantCulture, out var value) ? value : (double?)null;
            var exploited = v.Array("Threats").Any(t => t.Obj("Description")?.Str("Value")?.Contains("Exploited:Yes", StringComparison.OrdinalIgnoreCase) == true);
            return new SecurityAdvisory
            {
                CveId = v.Str("CVE")!,
                Source = "MSRC",
                Description = v.Obj("Title")?.Str("Value"),
                Score = parsed,
                Severity = parsed is null ? null : parsed >= 9 ? "Critical" : parsed >= 7 ? "High" : parsed >= 4 ? "Medium" : "Low",
                Vector = v.Array("CVSSScoreSets").Select(s => s.Str("Vector")).FirstOrDefault(),
                PublishedAt = v.Array("RevisionHistory").Select(r => r.Date("Date")).FirstOrDefault() ?? released,
                IsExploited = exploited,
            };
        })
        .Where(a => a.PublishedAt >= since && AdvisoryRules.IsShown(a, includeHigh))
        .ToList();
    }

    private static string? Capitalise(string? text) => string.IsNullOrEmpty(text) ? null : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant();
}

/// <summary>Keeps the volume manageable, since NVD publishes many serious CVEs every day.</summary>
public static class AdvisoryRules
{
    /// <summary>Critical and everything actively exploited; High only when turned on.</summary>
    public static bool IsShown(SecurityAdvisory a, bool includeHigh) =>
        a.IsExploited || a.Severity == "Critical" || (includeHigh && a.Severity == "High");

    /// <summary>Whether a score from the reporting vendor counts, under <see cref="AdvisoryOptions.VendorScores"/>. NVD's own always does.</summary>
    public static bool TrustsScore(SecurityAdvisory a, AdvisoryOptions options) =>
        !a.ScoredByVendor || (VendorScoreModes.Normalise(options.VendorScores) ?? VendorScoreModes.All) switch
        {
            VendorScoreModes.Off => false,
            VendorScoreModes.Keywords => MatchKeyword(a.Description, options.Keywords) is not null,
            _ => true,
        };

    /// <summary>
    /// What the NVD read covers. When it changes (vendor scores or High turned on, keywords changed in Keywords mode),
    /// the next read is a new baseline, so a backlog that newly qualifies is recorded quietly instead of sent.
    /// </summary>
    public static string NvdScope(AdvisoryOptions options)
    {
        var mode = VendorScoreModes.Normalise(options.VendorScores) ?? VendorScoreModes.All;
        var scope = $"vendor-{mode}.high-{options.IncludeHigh}".ToLowerInvariant();
        if (mode != VendorScoreModes.Keywords) return scope;
        var words = string.Join("\n", options.Keywords.Select(k => k.Trim().ToLowerInvariant()).Where(k => k.Length > 0).Order(StringComparer.Ordinal));
        return scope + ".keywords-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(words)))[..12].ToLowerInvariant();
    }

    /// <summary>How far back the dashboard's "top advisories" strip looks.</summary>
    public static readonly TimeSpan TopWindow = TimeSpan.FromDays(2);

    /// <summary>
    /// The few advisories most worth a look, for the strip under the provider list. StatusRelay can't measure what
    /// is in the news, so CISA confirming attacks is taken as the strongest sign, then a Critical keyword match, then
    /// the score; ties go to the newest. Only advisories published, or added to CISA's list, since <paramref name="since"/>.
    /// </summary>
    public static IReadOnlyList<SecurityAdvisory> Top(IEnumerable<SecurityAdvisory> candidates, DateTimeOffset since, bool includeHigh, int count = 3)
    {
        bool NewlyExploited(SecurityAdvisory a) => a.IsExploited && a.ExploitedAddedAt >= since;
        DateTimeOffset Latest(SecurityAdvisory a) => new[] { a.PublishedAt, NewlyExploited(a) ? a.ExploitedAddedAt : null }.Max() ?? DateTimeOffset.MinValue;

        return candidates
            .DistinctBy(a => a.CveId)
            .Where(a => IsShown(a, includeHigh) && (a.PublishedAt >= since || NewlyExploited(a)))
            .OrderByDescending(NewlyExploited)
            .ThenByDescending(a => a.Severity == "Critical" && a.Keyword is not null)
            .ThenByDescending(a => a.Score ?? 0)
            .ThenByDescending(Latest)
            .Take(count)
            .ToList();
    }

    /// <summary>The first keyword found in the text. Plain text matching, not product matching.</summary>
    public static string? MatchKeyword(string? description, IEnumerable<string> keywords) =>
        description is null ? null : keywords.FirstOrDefault(k => !string.IsNullOrWhiteSpace(k) && description.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>Worth interrupting someone for. Everything else waits for the daily digest.</summary>
    public static bool IsInstant(SecurityAdvisory a) => a.IsExploited || (a.Severity == "Critical" && a.Keyword is not null);
}
