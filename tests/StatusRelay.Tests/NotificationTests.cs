using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

internal static class Samples
{
    public static StatusEvent Event(
        StatusEventKind kind = StatusEventKind.IncidentOpened,
        ServiceHealth impact = ServiceHealth.Degraded,
        string source = "github",
        string title = "Slow pushes",
        DateTimeOffset? at = null,
        params string[] components) => new()
    {
        At = at ?? DateTimeOffset.Parse("2026-10-30T10:00:00Z"),
        SourceId = source,
        SourceName = source == "github" ? "GitHub" : source,
        Kind = kind,
        Title = title,
        State = IncidentState.Investigating,
        Impact = impact,
        Message = "We are looking into it.",
        Url = "https://status.example.com/incidents/1",
        Components = components,
    };
}

public class NotificationRulesTests
{
    private static ChannelDefinition Channel() => new() { Name = "Ops", Type = "slack", Url = "https://x/y" };

    [Theory]
    [InlineData(StatusEventKind.IncidentOpened, true)]
    [InlineData(StatusEventKind.IncidentUpdated, true)]
    [InlineData(StatusEventKind.IncidentResolved, true)]
    [InlineData(StatusEventKind.SourceFailing, true)]
    [InlineData(StatusEventKind.SourceRecovered, true)]
    [InlineData(StatusEventKind.ComponentChanged, false)]
    [InlineData(StatusEventKind.MaintenanceScheduled, false)]
    [InlineData(StatusEventKind.MaintenanceStarted, false)]
    public void Defaults_leave_out_the_noisy_event_types(StatusEventKind kind, bool expected) =>
        Assert.Equal(expected, NotificationRules.Matches(Channel(), Samples.Event(kind)));

    [Fact]
    public void A_channel_can_choose_its_own_event_types()
    {
        var channel = Channel();
        channel.Events = ["maintenancestarted"];
        Assert.True(NotificationRules.Matches(channel, Samples.Event(StatusEventKind.MaintenanceStarted)));
        Assert.False(NotificationRules.Matches(channel, Samples.Event(StatusEventKind.IncidentOpened)));
    }

    [Fact]
    public void Sources_match_by_id_or_name()
    {
        var channel = Channel();
        channel.Sources = ["GITHUB"];
        Assert.True(NotificationRules.Matches(channel, Samples.Event()));
        channel.Sources = ["GitHub"];
        Assert.True(NotificationRules.Matches(channel, Samples.Event()));
        channel.Sources = ["cloudflare"];
        Assert.False(NotificationRules.Matches(channel, Samples.Event()));
    }

    [Fact]
    public void Minimum_severity_keeps_that_and_worse()
    {
        var channel = Channel();
        channel.MinimumImpact = "PartialOutage";
        Assert.False(NotificationRules.Matches(channel, Samples.Event(impact: ServiceHealth.Degraded)));
        Assert.True(NotificationRules.Matches(channel, Samples.Event(impact: ServiceHealth.PartialOutage)));
        Assert.True(NotificationRules.Matches(channel, Samples.Event(impact: ServiceHealth.MajorOutage)));
    }

    [Fact]
    public void Being_unable_to_read_a_source_ignores_severity_and_component_filters()
    {
        var channel = Channel();
        channel.MinimumImpact = "MajorOutage";
        channel.Components = ["Singapore"];
        Assert.True(NotificationRules.Matches(channel, Samples.Event(StatusEventKind.SourceFailing, ServiceHealth.Unknown)));
    }

    [Fact]
    public void Source_filter_still_applies_to_unreadable_sources()
    {
        var channel = Channel();
        channel.Sources = ["cloudflare"];
        Assert.False(NotificationRules.Matches(channel, Samples.Event(StatusEventKind.SourceFailing, ServiceHealth.Unknown)));
    }

    [Fact]
    public void Component_filter_matches_part_of_a_name_and_keeps_events_naming_none()
    {
        var channel = Channel();
        channel.Components = ["singapore"];
        Assert.True(NotificationRules.Matches(channel, Samples.Event(components: "Asia / Singapore")));
        Assert.False(NotificationRules.Matches(channel, Samples.Event(components: "Europe / Paris")));
        Assert.True(NotificationRules.Matches(channel, Samples.Event()));
    }

    [Theory]
    [InlineData("2026-10-30T23:00:00Z", "2026-10-31T07:00:00Z")] // after the start, ends tomorrow
    [InlineData("2026-10-31T03:00:00Z", "2026-10-31T07:00:00Z")] // after midnight, ends today
    [InlineData("2026-10-30T22:00:00Z", "2026-10-31T07:00:00Z")] // the start itself is inside
    [InlineData("2026-10-31T07:00:00Z", null)]                   // the end itself is outside
    [InlineData("2026-10-31T12:00:00Z", null)]
    public void Quiet_hours_can_cross_midnight(string now, string? end)
    {
        var quiet = new QuietHoursOptions { Start = "22:00", End = "07:00" };
        Assert.Equal(end is null ? null : DateTimeOffset.Parse(end), NotificationRules.QuietHoursEnd(quiet, DateTimeOffset.Parse(now)));
    }

    [Theory]
    [InlineData("2026-10-30T12:00:00Z", "2026-10-30T17:00:00Z")]
    [InlineData("2026-10-30T17:00:00Z", null)]
    [InlineData("2026-10-30T08:59:00Z", null)]
    public void Quiet_hours_can_sit_within_one_day(string now, string? end)
    {
        var quiet = new QuietHoursOptions { Start = "09:00", End = "17:00" };
        Assert.Equal(end is null ? null : DateTimeOffset.Parse(end), NotificationRules.QuietHoursEnd(quiet, DateTimeOffset.Parse(now)));
    }

    [Fact]
    public void Serious_events_are_not_held_by_quiet_hours()
    {
        var channel = Channel();
        channel.QuietHours = new QuietHoursOptions { Start = "22:00", End = "07:00", BelowImpact = "PartialOutage" };
        var night = DateTimeOffset.Parse("2026-10-30T23:00:00Z");

        Assert.Null(NotificationRules.HoldUntil(channel, Samples.Event(impact: ServiceHealth.MajorOutage), night));
        Assert.Null(NotificationRules.HoldUntil(channel, Samples.Event(impact: ServiceHealth.PartialOutage), night));
        Assert.Equal(DateTimeOffset.Parse("2026-10-31T07:00:00Z"), NotificationRules.HoldUntil(channel, Samples.Event(impact: ServiceHealth.Degraded), night));
    }

    [Theory]
    [InlineData("MinimumImpact")]
    [InlineData("Events")]
    [InlineData("QuietStart")]
    [InlineData("QuietSame")]
    [InlineData("QuietZone")]
    [InlineData("QuietImpact")]
    public void Mistakes_in_the_rules_are_explained(string mistake)
    {
        var channel = Channel();
        var quiet = new QuietHoursOptions { Start = "22:00", End = "07:00" };
        switch (mistake)
        {
            case "MinimumImpact": channel.MinimumImpact = "Bad"; break;
            case "Events": channel.Events = ["NotAnEvent"]; break;
            case "QuietStart": quiet.Start = "late"; channel.QuietHours = quiet; break;
            case "QuietSame": quiet.End = "22:00"; channel.QuietHours = quiet; break;
            case "QuietZone": quiet.TimeZone = "Mars/Olympus"; channel.QuietHours = quiet; break;
            case "QuietImpact": quiet.BelowImpact = "Operational"; channel.QuietHours = quiet; break;
        }
        Assert.NotNull(NotificationRules.FindProblem(channel));
    }

    [Fact]
    public void A_correct_channel_has_no_problem()
    {
        var channel = Channel();
        channel.MinimumImpact = "degraded";
        channel.Events = ["IncidentOpened"];
        channel.QuietHours = new QuietHoursOptions { Start = "22:00", End = "07:00", TimeZone = "UTC" };
        Assert.Null(NotificationRules.FindProblem(channel));
    }
}

public class MessageRendererTests
{
    private static readonly ChannelDefinition Plain = new() { Name = "Ops", Type = "slack" };

    [Fact]
    public void Default_message_says_what_happened()
    {
        var message = MessageRenderer.Render(Plain, Samples.Event(components: ["Actions", "Pages"]), "https://status.mycompany.example/");

        Assert.Equal("GitHub: Slow pushes", message.Title);
        Assert.Equal("New incident · Investigating · Degraded performance\nAffects: Actions; Pages\nWe are looking into it.", message.Body);
        Assert.Equal("https://status.example.com/incidents/1", message.Url);
        Assert.Contains("Dashboard: https://status.mycompany.example/", message.TextWithLinks);
        Assert.False(message.IsGoodNews);
    }

    [Fact]
    public void Templates_use_placeholders_and_keep_unknown_ones_visible()
    {
        var channel = new ChannelDefinition { Name = "Ops", Type = "slack", Title = "[{severity}] {source}", Body = "{title} {nonsense}" };
        var message = MessageRenderer.Render(channel, Samples.Event(), null);
        Assert.Equal("[Degraded performance] GitHub", message.Title);
        Assert.Equal("Slow pushes {nonsense}", message.Body);
    }

    [Fact]
    public void Provider_text_cannot_inject_placeholders()
    {
        var channel = new ChannelDefinition { Name = "Ops", Type = "slack", Body = "{title}" };
        var message = MessageRenderer.Render(channel, Samples.Event(title: "{dashboard} {source}"), "https://secret.example/");
        Assert.Equal("{dashboard} {source}", message.Body);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a url")]
    public void Only_web_links_are_passed_on(string url)
    {
        var message = MessageRenderer.Render(Plain, Samples.Event() with { Url = url }, null);
        Assert.Null(message.Url);
    }

    [Fact]
    public void Long_component_lists_are_cut_short()
    {
        var names = Enumerable.Range(1, 15).Select(i => $"C{i}").ToArray();
        var message = MessageRenderer.Render(Plain, Samples.Event(components: names), null);
        Assert.Contains("C10 and 5 more", message.Body);
        Assert.DoesNotContain("C11", message.Body);
    }

    [Fact]
    public void Resolved_is_good_news()
    {
        Assert.True(MessageRenderer.Render(Plain, Samples.Event(StatusEventKind.IncidentResolved), null).IsGoodNews);
        Assert.True(MessageRenderer.Render(Plain, Samples.Event(StatusEventKind.SourceRecovered), null).IsGoodNews);
    }

    [Fact]
    public void Quiet_hours_summary_lists_events_oldest_first()
    {
        var start = DateTimeOffset.Parse("2026-10-30T23:00:00Z");
        var message = MessageRenderer.RenderDigest([Samples.Event(title: "Later", at: start.AddHours(1)), Samples.Event(title: "Earlier", at: start)], null);

        Assert.Equal("2 changes during quiet hours", message.Title);
        Assert.Equal(new[] { "30 Oct 23:00 UTC, GitHub: New incident: Earlier", "31 Oct 00:00 UTC, GitHub: New incident: Later" }, message.Body.Split('\n'));
    }
}

internal sealed class RecordingHandler(params HttpResponseMessage[] replies) : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _replies = new(replies);
    public List<(HttpRequestMessage Request, string Body)> Sent { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent.Add((request, await request.Content!.ReadAsStringAsync(cancellationToken)));
        return _replies.Count > 0 ? _replies.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK);
    }
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

internal sealed class StaticOptions(StatusRelayOptions value) : IOptionsMonitor<StatusRelayOptions>
{
    public StatusRelayOptions CurrentValue => value;
    public StatusRelayOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<StatusRelayOptions, string?> listener) => null;
}

public class ChannelFormatTests
{
    private const string Hook = "https://hooks.example.com/services/SECRET";

    private static readonly NotificationMessage Message = MessageRenderer.Render(
        new ChannelDefinition { Name = "Ops", Type = "x" },
        Samples.Event(impact: ServiceHealth.MajorOutage, title: "Outage <!channel> @everyone [click](https://evil.example)", components: ["Actions"]),
        "https://dash.example/");

    private static ChannelDefinition Channel(string type, string url = Hook) => new() { Name = "Ops", Type = type, Url = url };

    private static async Task<(JsonElement Json, RecordingHandler Handler)> SendAsync(Func<IHttpClientFactory, INotificationChannel> make, ChannelDefinition channel, NotificationMessage? message = null)
    {
        var handler = new RecordingHandler();
        await make(new HandlerFactory(handler)).SendAsync(channel, message ?? Message, CancellationToken.None);
        return (JsonDocument.Parse(handler.Sent.Single().Body).RootElement, handler);
    }

    [Fact]
    public async Task Teams_posts_an_adaptive_card()
    {
        var (json, _) = await SendAsync(f => new TeamsChannel(f), Channel("teams"));

        var attachment = json.GetProperty("attachments")[0];
        Assert.Equal("message", json.GetProperty("type").GetString());
        Assert.Equal("application/vnd.microsoft.card.adaptive", attachment.GetProperty("contentType").GetString());
        var card = attachment.GetProperty("content");
        Assert.Equal("AdaptiveCard", card.GetProperty("type").GetString());
        Assert.Equal("Attention", card.GetProperty("body")[0].GetProperty("color").GetString());
        Assert.Equal("https://status.example.com/incidents/1", card.GetProperty("actions")[0].GetProperty("url").GetString());
        // Provider text can't make a Markdown link.
        Assert.DoesNotContain("](", card.GetProperty("body")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Slack_escapes_provider_text_so_it_cannot_alert_everyone()
    {
        var (json, _) = await SendAsync(f => new SlackChannel(f), Channel("slack"));

        var text = json.GetProperty("text").GetString()!;
        Assert.Contains("&lt;!channel&gt;", text);
        Assert.DoesNotContain("<!channel>", text);
        Assert.Contains("<https://status.example.com/incidents/1|Open status page>", text);
    }

    [Fact]
    public async Task Discord_turns_off_mentions_and_respects_length_limits()
    {
        var long_ = Message with { Title = new string('t', 400), Body = new string('b', 5000) };
        var (json, _) = await SendAsync(f => new DiscordChannel(f), Channel("discord"), long_);

        Assert.Equal(0, json.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        var embed = json.GetProperty("embeds")[0];
        Assert.Equal(256, embed.GetProperty("title").GetString()!.Length);
        Assert.Equal(4096, embed.GetProperty("description").GetString()!.Length);
    }

    [Fact]
    public async Task Ntfy_posts_json_to_the_server_root_with_the_topic_inside()
    {
        var channel = Channel("ntfy", "https://ntfy.example.com/ops-alerts");
        channel.Settings["token"] = "tk_abc";
        var (json, handler) = await SendAsync(f => new NtfyChannel(f), channel);

        Assert.Equal("https://ntfy.example.com/", handler.Sent[0].Request.RequestUri!.AbsoluteUri);
        Assert.Equal("ops-alerts", json.GetProperty("topic").GetString());
        Assert.Equal(5, json.GetProperty("priority").GetInt32());
        Assert.Equal("Bearer tk_abc", handler.Sent[0].Request.Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("https://ntfy.sh", true)]
    [InlineData("https://ntfy.sh/", true)]
    [InlineData("https://ntfy.sh/topic", false)]
    public void Ntfy_needs_a_topic(string url, bool problem) =>
        Assert.Equal(problem, new NtfyChannel(new HandlerFactory(new RecordingHandler())).FindProblem(Channel("ntfy", url)) is not null);

    [Fact]
    public async Task Webhook_default_payload_carries_the_event()
    {
        var channel = Channel("webhook");
        channel.Settings["header:X-Api-Key"] = "abc";
        var (json, handler) = await SendAsync(f => new GenericWebhookChannel(f, new StaticOptions(new StatusRelayOptions())), channel);

        var e = json.GetProperty("events")[0];
        Assert.Equal("github", e.GetProperty("source").GetString());
        Assert.Equal("IncidentOpened", e.GetProperty("kind").GetString());
        Assert.Equal("MajorOutage", e.GetProperty("severity").GetString());
        Assert.Equal("Actions", e.GetProperty("components")[0].GetString());
        Assert.Equal("abc", handler.Sent[0].Request.Headers.GetValues("X-Api-Key").Single());
    }

    [Fact]
    public async Task A_webhook_with_a_signing_secret_signs_the_exact_body_with_the_time()
    {
        var channel = Channel("webhook");
        channel.Settings["signingSecret"] = "shared-secret";
        var at = new DateTimeOffset(2026, 11, 14, 9, 0, 0, TimeSpan.Zero);
        var (_, handler) = await SendAsync(f => new GenericWebhookChannel(f, new StaticOptions(new StatusRelayOptions()), new FixedClock(at)), channel);

        var (request, body) = handler.Sent[0];
        var header = request.Headers.GetValues(GenericWebhookChannel.SignatureHeader).Single();
        var seconds = at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

        // What a receiver does: recompute the HMAC over "time.body" and compare.
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("shared-secret"), System.Text.Encoding.UTF8.GetBytes(seconds + "." + body)));
        Assert.Equal($"t={seconds},v1={expected}", header);
        Assert.NotEqual(header, GenericWebhookChannel.Sign("shared-secret", at.AddSeconds(1), body));
        Assert.NotEqual(header, GenericWebhookChannel.Sign("other", at, body));
    }

    [Fact]
    public async Task A_webhook_without_a_signing_secret_sends_no_signature()
    {
        var (_, handler) = await SendAsync(f => new GenericWebhookChannel(f, new StaticOptions(new StatusRelayOptions())), Channel("webhook"));
        Assert.False(handler.Sent[0].Request.Headers.Contains(GenericWebhookChannel.SignatureHeader));
    }

    [Fact]
    public async Task Webhook_template_escapes_values_so_the_json_stays_valid()
    {
        var channel = Channel("webhook");
        channel.Body = """{ "summary": "{title}" }""";
        var e = Samples.Event(title: "Quote \" and\nnewline");
        var (json, _) = await SendAsync(
            f => new GenericWebhookChannel(f, new StaticOptions(new StatusRelayOptions())),
            channel,
            MessageRenderer.Render(new ChannelDefinition { Name = "x", Type = "webhook" }, e, null));

        Assert.Equal("Quote \" and\nnewline", json.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task Apprise_uses_a_saved_key_or_service_addresses()
    {
        var withKey = Channel("apprise", "http://apprise:8000/");
        withKey.Settings["key"] = "ops team";
        var (json, handler) = await SendAsync(f => new AppriseChannel(f), withKey);
        Assert.Equal("http://apprise:8000/notify/ops%20team", handler.Sent[0].Request.RequestUri!.AbsoluteUri);
        Assert.Equal("failure", json.GetProperty("type").GetString());

        var withUrls = Channel("apprise", "http://apprise:8000");
        withUrls.Settings["urls"] = "pover://user@token";
        (json, handler) = await SendAsync(f => new AppriseChannel(f), withUrls);
        Assert.Equal("http://apprise:8000/notify", handler.Sent[0].Request.RequestUri!.AbsoluteUri);
        Assert.Equal("pover://user@token", json.GetProperty("urls").GetString());

        Assert.NotNull(new AppriseChannel(new HandlerFactory(new RecordingHandler())).FindProblem(Channel("apprise", "http://apprise:8000")));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    public async Task Failures_say_whether_a_retry_can_help_and_never_quote_the_address(HttpStatusCode status, bool permanent)
    {
        var handler = new RecordingHandler(new HttpResponseMessage(status));
        var channel = new SlackChannel(new HandlerFactory(handler));

        var ex = await Assert.ThrowsAsync<NotificationException>(() => channel.SendAsync(Channel("slack"), Message, CancellationToken.None));

        Assert.Equal(permanent, ex.Permanent);
        Assert.Contains(((int)status).ToString(), ex.Message);
        Assert.DoesNotContain("SECRET", ex.Message);
    }

    [Fact]
    public async Task Retry_after_from_the_service_is_respected()
    {
        var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        reply.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
        var channel = new SlackChannel(new HandlerFactory(new RecordingHandler(reply)));

        var ex = await Assert.ThrowsAsync<NotificationException>(() => channel.SendAsync(Channel("slack"), Message, CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(90), ex.RetryAfter);
    }

    [Fact]
    public void Connection_errors_are_reported_without_the_address()
    {
        var error = NotificationDispatcher.SafeError(new HttpRequestException(HttpRequestError.ConnectionError, "Could not connect to " + Hook));
        Assert.DoesNotContain("SECRET", error);
        Assert.Contains("ConnectionError", error);
    }

    [Theory]
    [InlineData("", "from", "a@x.example", "b@x.example")]
    [InlineData("smtp.x.example", "from", "", "b@x.example")]
    [InlineData("smtp.x.example", "from", "a@x.example", "")]
    [InlineData("smtp.x.example", "from", "not an address", "b@x.example")]
    [InlineData("smtp.x.example", "from", "a@x.example", "not an address")]
    public void Email_explains_missing_or_invalid_settings(string host, string _, string from, string to)
    {
        var channel = new ChannelDefinition { Name = "Mail", Type = "email" };
        channel.Settings["host"] = host;
        channel.Settings["from"] = from;
        channel.Settings["to"] = to;
        Assert.NotNull(NewEmail().FindProblem(channel));
    }

    private static EmailChannel NewEmail() =>
        NewEmail(new StatusRelayOptions());

    private static EmailChannel NewEmail(StatusRelayOptions options) =>
        new(new ConnectionAuthenticator(new HandlerFactory(new RecordingHandler()), new StaticOptions(options), TimeProvider.System), new StaticOptions(options));

    [Fact]
    public void Email_checks_recipients_and_sign_in_settings()
    {
        var channel = new ChannelDefinition { Name = "Mail", Type = "email" };
        channel.Settings["host"] = "smtp.x.example";
        channel.Settings["from"] = "a@x.example";
        channel.Settings["to"] = "b@x.example, c@x.example";
        Assert.Null(NewEmail().FindProblem(channel));

        channel.Settings["port"] = "465";
        Assert.Null(NewEmail().FindProblem(channel));

        channel.Settings["security"] = "carrier-pigeon";
        Assert.NotNull(NewEmail().FindProblem(channel));
        channel.Settings.Remove("security");

        channel.Settings["username"] = "me";
        Assert.NotNull(NewEmail().FindProblem(channel));
        channel.Settings["oauthConnection"] = "microsoft";
        Assert.Null(NewEmail().FindProblem(channel));
    }

    [Fact]
    public void Email_can_send_through_a_shared_mail_server_and_only_needs_recipients()
    {
        var options = new StatusRelayOptions
        {
            Connections =
            [
                new ConnectionDefinition { Id = "office", Kind = "smtp", Settings = { ["host"] = "smtp.x.example", ["from"] = "alerts@x.example" } },
                new ConnectionDefinition { Id = "inbox", Kind = "imap", Settings = { ["host"] = "imap.x.example" } },
            ],
        };
        var email = NewEmail(options);
        var channel = new ChannelDefinition { Name = "Mail", Type = "email" };
        channel.Settings["mailServer"] = "office";
        channel.Settings["to"] = "ops@x.example";
        Assert.Null(email.FindProblem(channel));

        // The channel can still say who it comes from.
        channel.Settings["from"] = "not an address";
        Assert.Contains("from", email.FindProblem(channel));
        channel.Settings.Remove("from");

        channel.Settings["mailServer"] = "inbox";
        Assert.Contains("not a mail server", email.FindProblem(channel));
        channel.Settings["mailServer"] = "missing";
        Assert.Contains("no mail server called", email.FindProblem(channel));

        channel.Settings.Remove("mailServer");
        Assert.Contains("mail server to send through", email.FindProblem(channel));
    }

    [Fact]
    public void Secrets_can_come_from_the_environment_or_a_file()
    {
        var name = "STATUSRELAY_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, Hook);
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "from-file\n");
        try
        {
            Assert.Equal(Hook, Channel("slack", $"env:{name}").ResolvedUrl);
            var channel = Channel("slack");
            channel.Settings["token"] = $"file:{path}";
            Assert.Equal("from-file", channel.Setting("token"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
            File.Delete(path);
        }
    }

    [Fact]
    public void A_missing_secret_becomes_a_problem_on_the_channel_not_a_crash()
    {
        var channel = Channel("slack", "env:STATUSRELAY_DOES_NOT_EXIST");
        var registry = new ChannelRegistry(new StaticOptions(new StatusRelayOptions { Channels = [channel] }), [new SlackChannel(new HandlerFactory(new RecordingHandler()))]);

        Assert.Contains("STATUSRELAY_DOES_NOT_EXIST", registry.FindProblem(channel));
        Assert.Empty(registry.Usable());
    }
}

public sealed class DeliveryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSender _sender = new();
    private readonly FakeClock _clock = new(DateTimeOffset.Parse("2026-10-30T12:00:00Z"));
    private readonly ChannelDefinition _channel = new() { Name = "Ops", Type = "fake" };

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSender : INotificationChannel
    {
        public string Type => "fake";
        public string? FindProblem(ChannelDefinition channel) => null;
        public List<NotificationMessage> Sent { get; } = [];
        public Queue<Exception> Failures { get; } = new();

        public Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
        {
            if (Failures.TryDequeue(out var failure)) throw failure;
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class SlowSender : INotificationChannel
    {
        public string Type => "slow";
        public string? FindProblem(ChannelDefinition channel) => null;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sent { get; private set; }

        public async Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            Sent++;
        }
    }

    private SqliteStatusStore Store { get; }
    private NotificationRouter Router { get; }
    private NotificationDispatcher Dispatcher { get; }

    public DeliveryTests()
    {
        var options = new StatusRelayOptions { Channels = [_channel] };
        Store = new SqliteStatusStore(Options.Create(options), new DataFolder(_folder), NullLogger<SqliteStatusStore>.Instance);
        var registry = new ChannelRegistry(new StaticOptions(options), [_sender]);
        Router = new NotificationRouter(registry, Store, _clock);
        Dispatcher = new NotificationDispatcher(registry, Store, new StaticOptions(options), _clock, NullLogger<NotificationDispatcher>.Instance);
    }

    private async Task RaiseAsync(params StatusEvent[] events)
    {
        await Store.AppendEventsAsync(events, CancellationToken.None);
        await Router.HandleAsync(events, CancellationToken.None);
    }

    private Task RunAsync() => Dispatcher.RunOnceAsync(CancellationToken.None);

    private string[] SentTitles => _sender.Sent.Select(m => m.Events[0].Title).ToArray();

    [Fact]
    public async Task An_event_is_sent_once()
    {
        var e = Samples.Event(title: "One");
        await RaiseAsync(e);
        await RaiseAsync(e); // the same event routed twice must not alert twice

        await RunAsync();
        await RunAsync();

        Assert.Equal(["One"], SentTitles);
        Assert.Equal(0, Store.GetSummary("ops").Pending);
        Assert.NotNull(Store.GetSummary("ops").LastSentAt);
    }

    [Fact]
    public async Task A_slow_channel_does_not_hold_up_another()
    {
        var slow = new SlowSender();
        var options = new StatusRelayOptions { Channels = [new ChannelDefinition { Name = "Slow", Type = "slow" }, _channel] };
        var registry = new ChannelRegistry(new StaticOptions(options), [slow, _sender]);
        var dispatcher = new NotificationDispatcher(registry, Store, new StaticOptions(options), _clock, NullLogger<NotificationDispatcher>.Instance);
        var e = Samples.Event(title: "First");
        await Store.AppendEventsAsync([e], CancellationToken.None);
        await new NotificationRouter(registry, Store, _clock).HandleAsync([e], CancellationToken.None);

        var rounds = await dispatcher.StartRoundsAsync(CancellationToken.None);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await rounds[1].WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["First"], SentTitles);

        // The next round skips the channel that is still busy, and starts the other one again.
        var next = await dispatcher.StartRoundsAsync(CancellationToken.None);
        Assert.Single(next);
        await next[0].WaitAsync(TimeSpan.FromSeconds(10));

        slow.Release.SetResult();
        await rounds[0].WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, slow.Sent);
    }

    [Fact]
    public async Task Events_a_channel_does_not_want_are_not_queued()
    {
        await RaiseAsync(Samples.Event(StatusEventKind.ComponentChanged));
        Assert.Equal(0, Store.GetSummary("ops").Pending);
    }

    [Fact]
    public async Task A_service_outage_keeps_messages_in_order_and_retries_later()
    {
        // The first message fails, and so does the one try of the next: the service is down.
        _sender.Failures.Enqueue(new NotificationException("The server replied 502."));
        _sender.Failures.Enqueue(new NotificationException("The server replied 502."));
        await RaiseAsync(Samples.Event(title: "First"), Samples.Event(title: "Second"));

        await RunAsync();
        Assert.Empty(_sender.Sent);
        var summary = Store.GetSummary("ops");
        Assert.Equal(2, summary.Pending);
        Assert.Equal("The server replied 502.", summary.LastError);

        // Nothing goes out before the retry time, not even the second message.
        _clock.Now += TimeSpan.FromSeconds(30);
        await RunAsync();
        Assert.Empty(_sender.Sent);

        _clock.Now += TimeSpan.FromMinutes(1);
        await RunAsync();
        Assert.Equal(["First", "Second"], SentTitles);
    }

    [Fact]
    public async Task A_message_that_keeps_failing_stops_holding_up_newer_ones()
    {
        // Two rounds where both messages fail (the service looks down), then the first fails a third time.
        for (var i = 0; i < 2 * (NotificationDispatcher.HoldChannelAttempts - 1) + 1; i++)
            _sender.Failures.Enqueue(new NotificationException("The server replied 500."));
        await RaiseAsync(Samples.Event(title: "First"), Samples.Event(title: "Second"));

        // The first two failures hold the whole channel, keeping the order.
        await RunAsync();
        _clock.Now += TimeSpan.FromMinutes(1);
        await RunAsync();
        Assert.Empty(_sender.Sent);

        // After the third, the failing message waits on its own and the next one goes out.
        _clock.Now += TimeSpan.FromMinutes(2);
        await RunAsync();
        Assert.Equal(["Second"], SentTitles);

        _clock.Now += TimeSpan.FromMinutes(4);
        await RunAsync();
        Assert.Equal(["Second", "First"], SentTitles);
    }

    [Fact]
    public async Task A_message_that_fails_on_its_own_lets_the_next_one_through_at_once()
    {
        _sender.Failures.Enqueue(new NotificationException("The server replied 500."));
        await RaiseAsync(Samples.Event(title: "First"), Samples.Event(title: "Second"), Samples.Event(title: "Third"));

        await RunAsync();
        Assert.Equal(["Second", "Third"], SentTitles);
        Assert.Equal(1, Store.GetSummary("ops").Pending);

        _clock.Now += TimeSpan.FromMinutes(1);
        await RunAsync();
        Assert.Equal(["Second", "Third", "First"], SentTitles);
    }

    [Fact]
    public async Task A_service_that_asks_to_back_off_is_not_tried_again_with_the_next_message()
    {
        _sender.Failures.Enqueue(new NotificationException("The server replied 429.", retryAfter: TimeSpan.FromMinutes(5)));
        await RaiseAsync(Samples.Event(title: "First"), Samples.Event(title: "Second"));

        await RunAsync();
        Assert.Empty(_sender.Sent);

        _clock.Now += TimeSpan.FromMinutes(5);
        await RunAsync();
        Assert.Equal(["First", "Second"], SentTitles);
    }

    [Fact]
    public async Task Waiting_messages_survive_a_restart()
    {
        _sender.Failures.Enqueue(new NotificationException("The server replied 502."));
        await RaiseAsync(Samples.Event(title: "First"));
        await RunAsync();

        var options = new StatusRelayOptions { Channels = [_channel] };
        var restarted = new SqliteStatusStore(Options.Create(options), new DataFolder(_folder), NullLogger<SqliteStatusStore>.Instance);
        var dispatcher = new NotificationDispatcher(new ChannelRegistry(new StaticOptions(options), [_sender]), restarted, new StaticOptions(options), _clock, NullLogger<NotificationDispatcher>.Instance);

        _clock.Now += TimeSpan.FromMinutes(2);
        await dispatcher.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["First"], SentTitles);
    }

    [Fact]
    public async Task A_permanent_failure_gives_up_on_that_message_and_goes_on_to_the_next()
    {
        _sender.Failures.Enqueue(new NotificationException("The server replied 400.", permanent: true));
        await RaiseAsync(Samples.Event(title: "Bad"), Samples.Event(title: "Good"));

        await RunAsync();

        Assert.Equal(["Good"], SentTitles);
        var summary = Store.GetSummary("ops");
        Assert.Equal(1, summary.Failed);
        Assert.Equal(0, summary.Pending);
    }

    [Fact]
    public async Task Repeated_failures_give_up_after_the_limit()
    {
        for (var i = 0; i < NotificationDispatcher.MaxAttempts; i++)
            _sender.Failures.Enqueue(new NotificationException("Down."));
        await RaiseAsync(Samples.Event(title: "Doomed"));

        for (var i = 0; i < NotificationDispatcher.MaxAttempts; i++)
        {
            await RunAsync();
            _clock.Now += TimeSpan.FromHours(1);
        }

        var summary = Store.GetSummary("ops");
        Assert.Equal(1, summary.Failed);
        Assert.Equal(0, summary.Pending);
        Assert.Empty(_sender.Sent);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(6, 32)]
    [InlineData(7, 60)]
    [InlineData(20, 60)]
    public void Retries_wait_longer_each_time(int attempts, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), NotificationDispatcher.RetryDelay(attempts));

    [Fact]
    public async Task A_retry_after_longer_than_our_own_delay_is_honoured()
    {
        _sender.Failures.Enqueue(new NotificationException("Busy.", retryAfter: TimeSpan.FromMinutes(10)));
        await RaiseAsync(Samples.Event(title: "First"));
        await RunAsync();

        _clock.Now += TimeSpan.FromMinutes(5);
        await RunAsync();
        Assert.Empty(_sender.Sent);

        _clock.Now += TimeSpan.FromMinutes(6);
        await RunAsync();
        Assert.Equal(["First"], SentTitles);
    }

    [Fact]
    public async Task Quiet_hours_hold_minor_events_and_send_one_summary_when_they_end()
    {
        _channel.QuietHours = new QuietHoursOptions { Start = "22:00", End = "07:00" };
        _clock.Now = DateTimeOffset.Parse("2026-10-30T23:00:00Z");

        await RaiseAsync(
            Samples.Event(title: "Minor one", at: _clock.Now),
            Samples.Event(title: "Minor two", at: _clock.Now),
            Samples.Event(title: "Big", impact: ServiceHealth.MajorOutage, at: _clock.Now));

        await RunAsync();
        Assert.Equal(["Big"], SentTitles);

        _clock.Now = DateTimeOffset.Parse("2026-10-31T06:59:00Z");
        await RunAsync();
        Assert.Single(_sender.Sent);

        _clock.Now = DateTimeOffset.Parse("2026-10-31T07:00:00Z");
        await RunAsync();
        Assert.Equal(2, _sender.Sent.Count);
        Assert.Equal("2 changes during quiet hours", _sender.Sent[1].Title);
        Assert.Equal(0, Store.GetSummary("ops").Pending);
    }

    [Fact]
    public async Task A_long_outage_does_not_replay_old_alerts()
    {
        _sender.Failures.Enqueue(new NotificationException("Down."));
        await RaiseAsync(Samples.Event(title: "Stale"));
        await RunAsync();

        _clock.Now += TimeSpan.FromDays(3);
        await RunAsync();

        Assert.Empty(_sender.Sent);
        Assert.Equal(0, Store.GetSummary("ops").Pending);
    }

    [Fact]
    public async Task A_turned_off_channel_gets_nothing_queued()
    {
        _channel.Enabled = false;
        await RaiseAsync(Samples.Event());
        await RunAsync();
        Assert.Empty(_sender.Sent);
        Assert.Equal(0, Store.GetSummary("ops").Pending);
    }

    [Fact]
    public async Task The_test_button_is_limited_and_reports_failures()
    {
        Assert.Null(await Dispatcher.SendTestAsync(_channel, CancellationToken.None));
        Assert.Equal("Test message", _sender.Sent.Single().Events[0].Title);

        Assert.Contains("moment ago", await Dispatcher.SendTestAsync(_channel, CancellationToken.None));
        Assert.Single(_sender.Sent);

        _clock.Now += TimeSpan.FromSeconds(31);
        _sender.Failures.Enqueue(new NotificationException("The server replied 404."));
        Assert.Equal("The server replied 404.", await Dispatcher.SendTestAsync(_channel, CancellationToken.None));
    }

    [Fact]
    public async Task A_database_from_the_previous_version_is_upgraded_and_keeps_its_data()
    {
        var folder = Path.Combine(_folder, "old");
        Directory.CreateDirectory(folder);
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(folder, "statusrelay.db")}"))
        {
            connection.Open();
            using var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE sources (source_id TEXT PRIMARY KEY COLLATE NOCASE, state_json TEXT NOT NULL);
                CREATE TABLE events (id TEXT PRIMARY KEY, at_ms INTEGER NOT NULL, source_id TEXT NOT NULL COLLATE NOCASE, impact INTEGER NOT NULL, event_json TEXT NOT NULL);
                INSERT INTO sources VALUES ('gh', '{"sourceId":"gh","name":"GitHub"}');
                INSERT INTO events VALUES ('a', 1, 'gh', 3, '{"sourceId":"gh","sourceName":"GitHub","title":"Old","at":"2026-10-30T10:00:00Z"}');
                PRAGMA user_version = 1;
                """;
            setup.ExecuteNonQuery();
        }

        var store = new SqliteStatusStore(Options.Create(new StatusRelayOptions()), new DataFolder(folder), NullLogger<SqliteStatusStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);

        Assert.Equal("GitHub", Assert.Single(store.GetSources()).Name);
        var old = Assert.Single(store.GetEvents(10));
        Assert.Equal("Old", old.Title);
        Assert.Empty(old.Components);
        Assert.Equal(0, store.GetSummary("anything").Pending);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
