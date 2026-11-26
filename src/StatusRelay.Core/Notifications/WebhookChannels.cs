using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Notifications;

/// <summary>Shared by every channel that sends one HTTP request.</summary>
public abstract class HttpChannel(IHttpClientFactory httpFactory) : INotificationChannel
{
    public const string HttpClientName = "statusrelay-channels";

    public abstract string Type { get; }

    public virtual string? FindProblem(ChannelDefinition channel) =>
        MessageRenderer.SafeUrl(channel.ResolvedUrl) is null ? "Url must be a full http or https address." : null;

    public abstract Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct);

    protected Task PostJsonAsync(string url, object payload, CancellationToken ct, IEnumerable<KeyValuePair<string, string>>? headers = null) =>
        PostAsync(url, JsonSerializer.Serialize(payload), "application/json", ct, headers);

    /// <summary>Errors name the status only, never the address, because a webhook address is a secret.</summary>
    protected Task PostAsync(string url, string body, string contentType, CancellationToken ct, IEnumerable<KeyValuePair<string, string>>? headers = null) =>
        SendAsync(HttpMethod.Post, url, body, contentType, ct, headers);

    protected async Task SendAsync(HttpMethod method, string url, string body, string contentType, CancellationToken ct, IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(body, Encoding.UTF8, MediaTypeHeaderValue.Parse(contentType)),
        };
        foreach (var (name, value) in headers ?? [])
            request.Headers.TryAddWithoutValidation(name, value);

        using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return;

        var code = (int)response.StatusCode;
        var permanent = code is >= 400 and < 500 and not 408 and not 429;
        throw new NotificationException($"The server replied {code} {response.ReasonPhrase}.".Replace(" .", "."), permanent, RetryAfter(response));
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests && response.StatusCode != HttpStatusCode.ServiceUnavailable) return null;
        return response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
    }

    protected static string Limit(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}

/// <summary>Microsoft Teams through a Workflows webhook, posting an Adaptive Card.</summary>
public sealed class TeamsChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Teams;

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var actions = new List<object>();
        if (message.Url is not null) actions.Add(new Dictionary<string, object> { ["type"] = "Action.OpenUrl", ["title"] = "Open status page", ["url"] = message.Url });
        if (message.DashboardUrl is not null) actions.Add(new Dictionary<string, object> { ["type"] = "Action.OpenUrl", ["title"] = "Open dashboard", ["url"] = message.DashboardUrl });

        var card = new Dictionary<string, object>
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["body"] = new object[]
            {
                new Dictionary<string, object> { ["type"] = "TextBlock", ["text"] = Plain(message.Title), ["weight"] = "Bolder", ["size"] = "Medium", ["wrap"] = true, ["color"] = Colour(message) },
                // Adaptive Cards start a new paragraph on a blank line, not on a single line break.
                new Dictionary<string, object> { ["type"] = "TextBlock", ["text"] = Plain(message.Body).Replace("\n", "\n\n"), ["wrap"] = true },
            },
            ["actions"] = actions,
        };

        var payload = new
        {
            type = "message",
            attachments = new[] { new { contentType = "application/vnd.microsoft.card.adaptive", contentUrl = (string?)null, content = card } },
        };
        return PostJsonAsync(channel.ResolvedUrl, payload, ct);
    }

    /// <summary>Text blocks render Markdown, and provider text must not be able to make links.</summary>
    private static string Plain(string text) => text.Replace("](", "] (");

    private static string Colour(NotificationMessage m) =>
        m.IsGoodNews ? "Good"
        : m.Impact is ServiceHealth.MajorOutage or ServiceHealth.PartialOutage ? "Attention"
        : m.Impact == ServiceHealth.Degraded ? "Warning"
        : "Default";
}

/// <summary>Slack incoming webhook. Mattermost and Rocket.Chat accept the same format.</summary>
public sealed class SlackChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Slack;

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var links = new List<string>();
        if (message.Url is not null) links.Add($"<{message.Url}|Open status page>");
        if (message.DashboardUrl is not null) links.Add($"<{message.DashboardUrl}|Open dashboard>");

        var text = $"*{Escape(message.Title)}*\n{Escape(message.Body)}";
        if (links.Count > 0) text += "\n" + string.Join(" · ", links);
        return PostJsonAsync(channel.ResolvedUrl, new { text }, ct);
    }

    /// <summary>Slack's own escaping. Without it provider text could write "&lt;!channel&gt;" and alert everyone.</summary>
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}

/// <summary>Discord webhook, posting an embed. Mentions are turned off so provider text can't ping anyone.</summary>
public sealed class DiscordChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Discord;

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var description = message.DashboardUrl is null ? message.Body : $"{message.Body}\n[Open dashboard]({message.DashboardUrl})";
        var payload = new
        {
            allowed_mentions = new { parse = Array.Empty<string>() },
            embeds = new[]
            {
                new { title = Limit(message.Title, 256), description = Limit(description, 4096), url = message.Url, color = Colour(message) },
            },
        };
        return PostJsonAsync(channel.ResolvedUrl, payload, ct);
    }

    private static int Colour(NotificationMessage m) =>
        m.IsGoodNews ? 0x2F8F5B
        : m.Impact == ServiceHealth.MajorOutage ? 0xB42335
        : m.Impact == ServiceHealth.PartialOutage ? 0xD9622B
        : m.Impact == ServiceHealth.Degraded ? 0xD99A2B
        : 0x4A7FB5;
}

/// <summary>ntfy push notifications. Url is the topic address, for example https://ntfy.sh/my-topic. Optional setting: token.</summary>
public sealed class NtfyChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Ntfy;

    public override string? FindProblem(ChannelDefinition channel) =>
        base.FindProblem(channel) ?? (Split(channel.ResolvedUrl).Topic.Length == 0 ? "Url must include the topic, for example https://ntfy.sh/my-topic." : null);

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        // Posting JSON to the server's root rather than the topic: ntfy's plain-text form puts the title in a header, which is ASCII only.
        var (server, topic) = Split(channel.ResolvedUrl);
        var payload = new
        {
            topic,
            title = message.Title,
            message = message.TextWithLinks,
            priority = message.IsGoodNews ? 3 : message.Impact switch { ServiceHealth.MajorOutage => 5, ServiceHealth.PartialOutage => 4, _ => 3 },
            tags = new[] { message.IsGoodNews ? "white_check_mark" : "warning" },
            click = message.Url ?? message.DashboardUrl,
        };
        var token = channel.Setting("token");
        return PostJsonAsync(server, payload, ct, token is null ? null : [new("Authorization", $"Bearer {token}")]);
    }

    private static (string Server, string Topic) Split(string url)
    {
        var trimmed = url.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= "https://".Length - 1 ? (trimmed, "") : (trimmed[..slash], trimmed[(slash + 1)..]);
    }
}

/// <summary>
/// Any URL, for ITSM tools and in-house systems. Body is a template; settings named "header:NAME" add request headers.
/// With a "signingSecret", each request carries <see cref="SignatureHeader"/> so the receiver can check it came from
/// here and wasn't replayed.
/// </summary>
public sealed class GenericWebhookChannel(IHttpClientFactory httpFactory, Microsoft.Extensions.Options.IOptionsMonitor<StatusRelayOptions> options, TimeProvider? clock = null) : HttpChannel(httpFactory)
{
    public const string SignatureHeader = "X-StatusRelay-Signature";

    public override string Type => ChannelTypes.Webhook;

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var headers = channel.Settings
            .Where(s => s.Key.StartsWith("header:", StringComparison.OrdinalIgnoreCase) && s.Key.Length > 7)
            .Select(s => new KeyValuePair<string, string>(s.Key[7..], SecretValue.Resolve(s.Value)))
            .ToList();
        var contentType = channel.Setting("contentType") ?? "application/json";
        string body;

        // A custom body is the user's own JSON (or other text), so values are escaped for where they land.
        if (!string.IsNullOrWhiteSpace(channel.Body) && message.Events.Count == 1)
        {
            var escape = contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ? JsonEscape : (Func<string, string>?)null;
            body = MessageRenderer.Expand(channel.Body, MessageRenderer.Values(message.Events[0], options.CurrentValue.PublicUrl), escape);
        }
        else
        {
            body = JsonSerializer.Serialize(DefaultPayload(message));
            contentType = "application/json";
        }

        if (channel.Setting("signingSecret") is { Length: > 0 } secret)
            headers.Add(new(SignatureHeader, Sign(secret,(clock ?? TimeProvider.System).GetUtcNow(), body)));
        return PostAsync(channel.ResolvedUrl, body, contentType, ct, headers);
    }

    /// <summary>
    /// "t=UNIX_SECONDS,v1=HEX": HMAC-SHA256 of "UNIX_SECONDS.BODY" with the shared secret. The time is signed too,
    /// so a receiver that rejects old times also rejects a captured message sent again.
    /// </summary>
    public static string Sign(string secret, DateTimeOffset at, string body)
    {
        var seconds = at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hash = System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(seconds + "." + body));
        return $"t={seconds},v1={Convert.ToHexStringLower(hash)}";
    }

    private static object DefaultPayload(NotificationMessage message) => new
        {
            title = message.Title,
            text = message.Body,
            url = message.Url,
            dashboardUrl = message.DashboardUrl,
            events = message.Events.Select(e => new
            {
                id = e.Id,
                at = e.At,
                source = e.SourceId,
                sourceName = e.SourceName,
                kind = e.Kind.ToString(),
                incidentId = e.IncidentId,
                title = e.Title,
                status = e.State.ToString(),
                severity = e.Impact.ToString(),
                components = e.Components,
                message = e.Message,
                url = MessageRenderer.SafeUrl(e.Url),
            }),
        };

    private static string JsonEscape(string value)
    {
        var quoted = JsonSerializer.Serialize(value);
        return quoted[1..^1];
    }
}

/// <summary>
/// An Apprise API server, which reaches 100+ more services. Url is the server, for example http://apprise:8000.
/// Settings: "key" for a saved configuration, or "urls" for Apprise service addresses.
/// </summary>
public sealed class AppriseChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Apprise;

    public override string? FindProblem(ChannelDefinition channel) =>
        base.FindProblem(channel) ?? (channel.Setting("key") is null && channel.Setting("urls") is null ? "Apprise needs a 'key' or 'urls' setting." : null);

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var type = message.IsGoodNews ? "success"
            : message.Impact is ServiceHealth.MajorOutage or ServiceHealth.PartialOutage ? "failure"
            : message.Impact == ServiceHealth.Degraded ? "warning"
            : "info";
        var server = channel.ResolvedUrl.TrimEnd('/');
        var key = channel.Setting("key");
        var urls = channel.Setting("urls");

        return key is not null
            ? PostJsonAsync($"{server}/notify/{Uri.EscapeDataString(key)}", new { title = message.Title, body = message.TextWithLinks, type, format = "text" }, ct)
            : PostJsonAsync($"{server}/notify", new { urls, title = message.Title, body = message.TextWithLinks, type, format = "text" }, ct);
    }
}
