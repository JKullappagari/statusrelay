using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Any JSON feed or REST API, mapped with field paths in the source's settings.
///
/// Settings (paths use <see cref="JsonPath"/> syntax):
///   itemsPath     – array of incidents, for example "data.incidents" (required)
///   idPath        – incident id, relative to each item (default "id")
///   titlePath     – incident title (default "title")
///   statusPath    – status text such as "investigating" or "resolved" (default "status")
///   impactPath    – impact text such as "major_outage" (optional)
///   updatedPath   – last update time (default "updated_at")
///   startedPath   – start time (default "created_at")
///   messagePath   – latest message (optional)
///   urlPath       – link to the incident (optional)
///   overallPath   – overall status text for the whole service (optional)
///   header:NAME   – any extra request header, for example "header:Authorization"
/// Items whose status maps to resolved or completed are treated as closed.
/// </summary>
public sealed class JsonFeedAdapter(IHttpClientFactory httpFactory, ConnectionAuthenticator connections) : ISourceAdapter
{
    public string Type => SourceTypes.Json;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var http = httpFactory.CreateClient(AdapterSupport.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
        foreach (var (key, value) in source.Settings)
        {
            if (key.StartsWith("header:", StringComparison.OrdinalIgnoreCase) && key.Length > 7)
                request.Headers.TryAddWithoutValidation(key[7..], SecretValue.Resolve(value));
        }
        await connections.ApplyAsync(request, source.Connection, null, cancellationToken);

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{source.Url} returned {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new SourceFormatException($"{source.Url} did not return valid JSON.", ex);
        }

        using (doc)
            return Parse(doc.RootElement, source);
    }

    public static SourceSnapshot Parse(JsonElement root, SourceDefinition source)
    {
        var itemsPath = source.Setting("itemsPath")
            ?? throw new SourceFormatException("The json source type needs an 'itemsPath' setting.");

        var items = JsonPath.Select(root, itemsPath);
        if (items is not { ValueKind: JsonValueKind.Array } array)
            throw new SourceFormatException($"'{itemsPath}' did not point to an array.");

        // Feeds that list every service, working or not, name the statuses that mean "nothing wrong" here.
        var closedStatuses = (source.Setting("closedStatuses") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var incidents = new List<IncidentInfo>();
        foreach (var item in array.EnumerateArray())
        {
            var statusText = JsonPath.SelectString(item, source.Setting("statusPath") ?? "status");
            if (statusText is not null && closedStatuses.Contains(statusText.Trim())) continue;
            var state = StatusText.ToState(statusText);
            if (state == IncidentState.Unknown) state = IncidentState.Investigating;
            if (state.IsClosed()) continue;

            var title = JsonPath.SelectString(item, source.Setting("titlePath") ?? "title") ?? "Untitled incident";
            var impactText = JsonPath.SelectString(item, source.Setting("impactPath"));
            incidents.Add(new IncidentInfo
            {
                ExternalId = JsonPath.SelectString(item, source.Setting("idPath") ?? "id") ?? title,
                Title = title,
                State = state,
                Impact = state.IsMaintenance() ? ServiceHealth.Maintenance : StatusText.ToHealth(impactText),
                StartedAt = AdapterSupport.ParseDate(JsonPath.SelectString(item, source.Setting("startedPath") ?? "created_at")),
                UpdatedAt = AdapterSupport.ParseDate(JsonPath.SelectString(item, source.Setting("updatedPath") ?? "updated_at")),
                LatestMessage = AdapterSupport.PlainText(JsonPath.SelectString(item, source.Setting("messagePath"))),
                Url = JsonPath.SelectString(item, source.Setting("urlPath")),
            });
        }

        var (_, kept) = AdapterSupport.ApplyFilter(source, [], incidents);
        var overallText = JsonPath.SelectString(root, source.Setting("overallPath"));
        var overall = overallText is null ? ServiceHealth.Unknown : StatusText.ToHealth(overallText);
        if (overall == ServiceHealth.Unknown) overall = AdapterSupport.DeriveOverall([], kept);

        return new SourceSnapshot { Overall = overall, Description = overallText, Incidents = kept };
    }
}
