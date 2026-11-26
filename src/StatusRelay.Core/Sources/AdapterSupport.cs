using System.Globalization;
using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>Shared helpers for adapters: HTTP fetching, JSON reading and component filtering.</summary>
public static class AdapterSupport
{
    public const string HttpClientName = "statusrelay-sources";

    public static async Task<string> GetStringAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{url} returned {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);
        return await response.Content.ReadAsStringAsync(ct);
    }

    public static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        var body = await GetStringAsync(http, url, ct);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new SourceFormatException($"{url} did not return valid JSON.", ex);
        }
    }

    /// <summary>The scheme and host (and any path) of a status page URL, without a trailing slash.</summary>
    public static string BaseUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw new SourceFormatException($"'{url}' is not a valid absolute URL.");
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{uri.Authority}{path}";
    }

    public static string? Str(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            }
            : null;

    public static string? FirstStr(this JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var value = element.Str(name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    public static IEnumerable<JsonElement> Array(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];

    public static JsonElement? Obj(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    public static DateTimeOffset? Date(this JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var parsed = ParseDate(element.Str(name));
            if (parsed is not null) return parsed;
        }
        return null;
    }

    public static DateTimeOffset? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
            return value;
        // Unix seconds or milliseconds.
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return number > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(number) : DateTimeOffset.FromUnixTimeSeconds(number);
        return null;
    }

    /// <summary>
    /// Applies the source's component filter. Returns the kept components and the filtered incident list.
    /// Incidents that list no components are kept, since they may affect anything.
    /// </summary>
    public static (IReadOnlyList<ComponentState> Components, IReadOnlyList<IncidentInfo> Incidents) ApplyFilter(
        SourceDefinition source, IReadOnlyList<ComponentState> components, IReadOnlyList<IncidentInfo> incidents)
    {
        if (source.Components.Count == 0) return (components, incidents);

        bool Matches(string name) => source.Components.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase));

        var keptComponents = components.Where(c => Matches(c.FullName)).ToList();
        var keptIncidents = incidents
            .Where(i => i.AffectedComponents.Count == 0 || i.AffectedComponents.Any(Matches))
            .ToList();
        return (keptComponents, keptIncidents);
    }

    /// <summary>
    /// Overall health worked out from components and open incidents, used when a filter is active
    /// or when the provider gives no overall indicator.
    /// </summary>
    public static ServiceHealth DeriveOverall(IReadOnlyList<ComponentState> components, IReadOnlyList<IncidentInfo> incidents)
    {
        var fromComponents = components.Select(c => c.Health).Where(h => h != ServiceHealth.Unknown);
        var fromIncidents = incidents
            .Where(i => !i.State.IsClosed() && i.State != IncidentState.MaintenanceScheduled)
            .Select(i => i.IsMaintenance ? ServiceHealth.Maintenance
                       : i.Impact is ServiceHealth.Unknown or ServiceHealth.Operational ? ServiceHealth.Degraded
                       : i.Impact);
        return fromComponents.Concat(fromIncidents).Worst(ServiceHealth.Operational);
    }

    /// <summary>Newest first, limited so one long-running incident cannot bloat the stored state.</summary>
    public static IReadOnlyList<IncidentUpdate> NewestUpdates(IEnumerable<IncidentUpdate> updates) =>
        updates.OrderByDescending(u => u.At ?? DateTimeOffset.MinValue).Take(20).ToList();

    /// <summary>Removes HTML tags and collapses whitespace, for messages shown on the dashboard.</summary>
    public static string? PlainText(string? html, int maxLength = 600)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= maxLength ? text : text[..maxLength].TrimEnd() + "…";
    }
}
