using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Notifications;

/// <summary>Google Chat incoming webhook.</summary>
public sealed class GoogleChatChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.GoogleChat;

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var links = new[] { Link(message.Url, "Open status page"), Link(message.DashboardUrl, "Open dashboard") }.OfType<string>().ToList();
        var text = $"*{Escape(message.Title)}*\n{Escape(message.Body)}";
        if (links.Count > 0) text += "\n" + string.Join(" · ", links);
        return PostJsonAsync(channel.ResolvedUrl, new { text = Limit(text, 4000) }, ct);
    }

    private static string? Link(string? url, string label) => url is null ? null : $"<{url}|{label}>";

    /// <summary>Without this, provider text could write "&lt;users/all&gt;" and alert the whole space.</summary>
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}

/// <summary>Telegram bot. Settings: botToken, chatId. Sent as plain text, so provider text can't format or link anything.</summary>
public sealed class TelegramChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public const string DefaultApi = "https://api.telegram.org";

    public override string Type => ChannelTypes.Telegram;

    public override string? FindProblem(ChannelDefinition channel)
    {
        if (channel.Setting("botToken") is null) return "Telegram needs a 'botToken' setting.";
        if (channel.Setting("chatId") is null) return "Telegram needs a 'chatId' setting.";
        return !string.IsNullOrWhiteSpace(channel.Url) ? base.FindProblem(channel) : null;
    }

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var api = string.IsNullOrWhiteSpace(channel.Url) ? DefaultApi : channel.ResolvedUrl.TrimEnd('/');
        var payload = new
        {
            chat_id = channel.Setting("chatId"),
            text = Limit($"{message.Title}\n{message.TextWithLinks}", 4096),
            disable_web_page_preview = true,
        };
        return PostJsonAsync($"{api}/bot{channel.Setting("botToken")}/sendMessage", payload, ct);
    }
}

/// <summary>Gotify, a self-hosted push server. Url is the server. Setting: token, an application token.</summary>
public sealed class GotifyChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Gotify;

    public override string? FindProblem(ChannelDefinition channel) =>
        base.FindProblem(channel) ?? (channel.Setting("token") is null ? "Gotify needs a 'token' setting." : null);

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var payload = new
        {
            title = message.Title,
            message = message.TextWithLinks,
            priority = message.IsGoodNews ? 3 : message.Impact switch { ServiceHealth.MajorOutage => 9, ServiceHealth.PartialOutage => 7, ServiceHealth.Degraded => 5, _ => 3 },
        };
        return PostJsonAsync($"{channel.ResolvedUrl.TrimEnd('/')}/message", payload, ct, [new("X-Gotify-Key", channel.Setting("token")!)]);
    }
}

/// <summary>Matrix room. Url is the homeserver. Settings: accessToken, roomId. Mentions are turned off, so provider text can't ping the room.</summary>
public sealed class MatrixChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public override string Type => ChannelTypes.Matrix;

    public override string? FindProblem(ChannelDefinition channel) =>
        base.FindProblem(channel)
        ?? (channel.Setting("accessToken") is null ? "Matrix needs an 'accessToken' setting." : null)
        ?? (channel.Setting("roomId") is null ? "Matrix needs a 'roomId' setting." : null);

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        // The transaction id comes from the event, so Matrix ignores a retry of a message that did arrive.
        var transaction = message.Events.FirstOrDefault()?.Id.ToString("N") ?? Guid.NewGuid().ToString("N");
        var room = Uri.EscapeDataString(channel.Setting("roomId")!);
        var url = $"{channel.ResolvedUrl.TrimEnd('/')}/_matrix/client/v3/rooms/{room}/send/m.room.message/{transaction}";
        var payload = new Dictionary<string, object>
        {
            ["msgtype"] = "m.notice",
            ["body"] = $"{message.Title}\n{message.TextWithLinks}",
            ["m.mentions"] = new { },
        };
        return SendAsync(HttpMethod.Put, url, JsonSerializer.Serialize(payload), "application/json", ct, [new("Authorization", $"Bearer {channel.Setting("accessToken")}")]);
    }
}

/// <summary>
/// PagerDuty Events API, for on-call paging. Setting: routingKey. An incident's updates share one PagerDuty
/// alert, and its resolution closes that alert. Url is optional and only for testing.
/// </summary>
public sealed class PagerDutyChannel(IHttpClientFactory httpFactory) : HttpChannel(httpFactory)
{
    public const string DefaultUrl = "https://events.pagerduty.com/v2/enqueue";

    public override string Type => ChannelTypes.PagerDuty;

    public override string? FindProblem(ChannelDefinition channel)
    {
        if (channel.Setting("routingKey") is null) return "PagerDuty needs a 'routingKey' setting.";
        return !string.IsNullOrWhiteSpace(channel.Url) ? base.FindProblem(channel) : null;
    }

    public override Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var first = message.Events.FirstOrDefault();
        var dedupKey = first is null ? null : $"{first.SourceId}/{first.IncidentId ?? first.Id.ToString("N")}";
        var resolve = message.IsGoodNews && first?.IncidentId is not null;

        var payload = new Dictionary<string, object?>
        {
            ["routing_key"] = channel.Setting("routingKey"),
            ["event_action"] = resolve ? "resolve" : "trigger",
            ["dedup_key"] = dedupKey,
            ["client"] = "StatusRelay",
            ["client_url"] = message.DashboardUrl,
        };
        if (!resolve)
        {
            payload["payload"] = new
            {
                summary = Limit(message.Title, 1024),
                source = first?.SourceName ?? "StatusRelay",
                severity = message.Impact switch
                {
                    ServiceHealth.MajorOutage => "critical",
                    ServiceHealth.PartialOutage => "error",
                    ServiceHealth.Degraded => "warning",
                    _ => "info",
                },
                custom_details = new { details = message.Body },
            };
            if (message.Url is not null) payload["links"] = new[] { new { href = message.Url, text = "Status page" } };
        }
        return PostJsonAsync(string.IsNullOrWhiteSpace(channel.Url) ? DefaultUrl : channel.ResolvedUrl, payload, ct);
    }
}
