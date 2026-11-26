using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

public class HttpProbeTests
{
    [Theory]
    [InlineData(200, "ok", null, null, false)]
    [InlineData(204, "", null, null, false)]
    [InlineData(500, "", null, null, true)]
    [InlineData(301, "", null, null, true)]
    [InlineData(401, "", "401", null, false)]
    [InlineData(200, "", "401", null, true)]
    [InlineData(200, "status: UP", null, "up", false)]
    [InlineData(200, "status: DOWN", null, "up", true)]
    public void Responses_are_judged_by_status_and_content(int status, string body, string? expected, string? contains, bool problem) =>
        Assert.Equal(problem, HttpProbeAdapter.Evaluate(status, body, expected, contains) is not null);

    [Fact]
    public void A_failed_probe_is_an_outage_with_an_incident()
    {
        var snapshot = HttpProbeAdapter.ToSnapshot(new SourceDefinition { Name = "Licence server", Url = "https://x" }, "Got status 500.", TimeSpan.Zero);
        Assert.Equal(ServiceHealth.MajorOutage, snapshot.Overall);
        Assert.Equal("Licence server is not responding as expected", snapshot.Incidents.Single().Title);
    }

    [Fact]
    public void A_good_probe_clears_the_incident_so_channels_hear_it_resolved()
    {
        var source = new SourceDefinition { Name = "Licence server", Url = "https://x" };
        var down = HttpProbeAdapter.ToSnapshot(source, "Got status 500.", TimeSpan.Zero);
        var up = HttpProbeAdapter.ToSnapshot(source, null, TimeSpan.FromMilliseconds(120));

        var events = ChangeDetector.Compare("s", "S", down, null, up, DateTimeOffset.UtcNow).Events;

        Assert.Equal(ServiceHealth.Operational, up.Overall);
        Assert.Equal(StatusEventKind.IncidentResolved, Assert.Single(events).Kind);
    }
}

public class PageChangeTests
{
    private const string Page = """
        <html><head><style>body { color: red }</style><script>var t = 1;</script></head>
        <body><!-- hidden --><h1>Status</h1><p>All &amp; everything is fine</p><footer>Updated 10:42</footer></body></html>
        """;

    [Fact]
    public void Only_visible_text_is_watched() =>
        Assert.Equal("Status All & everything is fine Updated 10:42", PageChangeAdapter.ExtractText(Page, null, null, null));

    [Fact]
    public void Markers_limit_what_is_watched() =>
        Assert.Equal("All & everything is fine", PageChangeAdapter.ExtractText(Page, "All &", "Updated", null));

    [Fact]
    public void An_ignore_pattern_stops_a_clock_from_raising_alerts()
    {
        var earlier = PageChangeAdapter.ExtractText(Page, null, null, @"Updated \d+:\d+");
        var later = PageChangeAdapter.ExtractText(Page.Replace("10:42", "10:47"), null, null, @"Updated \d+:\d+");
        Assert.Equal(earlier, later);
    }

    [Fact]
    public void A_css_selector_limits_what_is_watched()
    {
        const string page = """<html><body><div id="status"><p class="x">All good</p></div><footer>Updated 10:42</footer><script>var a;</script></body></html>""";
        Assert.Equal("All good", PageChangeAdapter.ExtractText(page, null, null, null, "#status .x"));
    }

    [Fact]
    public void A_selector_matching_nothing_or_written_wrongly_is_explained()
    {
        Assert.Contains("matches", Assert.Throws<SourceFormatException>(() => PageChangeAdapter.ExtractText(Page, null, null, null, "#gone")).Message);
        Assert.Contains("not a valid", Assert.Throws<SourceFormatException>(() => PageChangeAdapter.ExtractText(Page, null, null, null, "##")).Message);
    }

    [Fact]
    public void A_missing_marker_is_a_failure_rather_than_a_false_alert() =>
        Assert.Throws<SourceFormatException>(() => PageChangeAdapter.ExtractText(Page, "No such heading", null, null));

    [Fact]
    public void A_bad_ignore_pattern_is_explained() =>
        Assert.Throws<SourceFormatException>(() => PageChangeAdapter.ExtractText(Page, null, null, "("));

    private static SourceSnapshot Snapshot(string text) => new() { Overall = ServiceHealth.Unknown, PageText = text };

    [Fact]
    public void A_change_raises_one_event_showing_the_new_text()
    {
        var events = ChangeDetector.Compare("s", "S", Snapshot("All systems go"), null, Snapshot("All systems down"), DateTimeOffset.UtcNow).Events;
        var e = Assert.Single(events);
        Assert.Equal(StatusEventKind.PageChanged, e.Kind);
        Assert.Equal("Now reads: All systems down", e.Message);
    }

    [Fact]
    public void No_change_and_the_first_look_raise_nothing()
    {
        Assert.Empty(ChangeDetector.Compare("s", "S", Snapshot("Same"), null, Snapshot("Same"), DateTimeOffset.UtcNow).Events);
        Assert.Empty(ChangeDetector.Compare("s", "S", null, null, Snapshot("First"), DateTimeOffset.UtcNow).Events);
    }

    [Fact]
    public void Channels_get_page_changes_by_default_whatever_their_severity_filter()
    {
        var channel = new ChannelDefinition { Name = "C", Type = "slack", MinimumImpact = "MajorOutage" };
        Assert.True(NotificationRules.Matches(channel, new StatusEvent { SourceId = "s", SourceName = "S", Title = "T", Kind = StatusEventKind.PageChanged }));
    }
}

public class InboundWebhookTests
{
    private static readonly SourceDefinition Source = new() { Name = "Pushed", Url = "https://x", Type = "inbound" };

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public void Statuspage_incident_opens_then_resolves()
    {
        var opened = InboundWebhook.Apply(null, Json("""
            { "page": { "id": "p" }, "incident": { "id": "i1", "name": "API errors", "status": "investigating", "impact": "major", "shortlink": "https://stspg.io/i1",
              "incident_updates": [ { "status": "investigating", "body": "Looking", "created_at": "2026-11-04T10:00:00Z" } ], "components": [ { "name": "API" } ] } }
            """), Source);

        var incident = opened.Incidents.Single();
        Assert.Equal("API errors", incident.Title);
        Assert.Equal(ServiceHealth.PartialOutage, incident.Impact);
        Assert.Equal(ServiceHealth.PartialOutage, opened.Overall);

        var closed = InboundWebhook.Apply(opened, Json("""{ "incident": { "id": "i1", "name": "API errors", "status": "resolved", "impact": "major" } }"""), Source);
        Assert.Empty(closed.Incidents);
        Assert.Equal(ServiceHealth.Operational, closed.Overall);
    }

    [Fact]
    public void Statuspage_component_update_changes_that_component()
    {
        var snapshot = InboundWebhook.Apply(null, Json("""
            { "component": { "id": "c", "name": "API", "status": "major_outage" }, "component_update": { "new_status": "major_outage", "old_status": "operational" } }
            """), Source);
        Assert.Equal(ServiceHealth.MajorOutage, snapshot.Components.Single().Health);
        Assert.Equal(ServiceHealth.MajorOutage, snapshot.Overall);
    }

    [Fact]
    public void Azure_service_health_alert_fires_and_resolves_by_tracking_id()
    {
        string Alert(string condition, string stage) => $$"""
            { "schemaId": "azureMonitorCommonAlertSchema", "data": {
                "essentials": { "alertId": "/x/1", "alertRule": "Service health", "severity": "Sev1", "monitorCondition": "{{condition}}", "firedDateTime": "2026-11-04T10:00:00Z" },
                "alertContext": { "properties": { "title": "Storage errors", "trackingId": "AB-1", "stage": "{{stage}}", "communication": "<p>We are looking</p>" } } } }
            """;

        var fired = InboundWebhook.Apply(null, Json(Alert("Fired", "Active")), Source);
        var incident = fired.Incidents.Single();
        Assert.Equal("AB-1", incident.ExternalId);
        Assert.Equal("Storage errors", incident.Title);
        Assert.Equal("We are looking", incident.LatestMessage);
        Assert.Equal(ServiceHealth.PartialOutage, incident.Impact);

        Assert.Empty(InboundWebhook.Apply(fired, Json(Alert("Fired", "Resolved")), Source).Incidents);
    }

    [Fact]
    public void The_plain_format_works_and_other_incidents_are_left_alone()
    {
        var first = InboundWebhook.Apply(null, Json("""{ "id": "a", "title": "First", "status": "identified", "severity": "partial outage", "components": [ "API" ] }"""), Source);
        var both = InboundWebhook.Apply(first, Json("""{ "id": "b", "title": "Second", "message": "Hello" }"""), Source);
        Assert.Equal(2, both.Incidents.Count);

        var one = InboundWebhook.Apply(both, Json("""{ "id": "a", "status": "resolved" }"""), Source);
        Assert.Equal("b", one.Incidents.Single().ExternalId);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{ "hello": "world" }""")]
    public void Unknown_messages_are_refused(string text) =>
        Assert.Throws<SourceFormatException>(() => InboundWebhook.Apply(null, Json(text), Source));
}

public sealed class InboundEndpointTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _app;
    private const string Token = "long-random-token";

    public InboundEndpointTests()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
            b.UseSetting("StatusRelay:Auth:Mode", "Local");
            b.UseSetting("StatusRelay:Auth:AnonymousViewer", "true");
            b.UseSetting("StatusRelay:Auth:Users:0:Username", "a");
            b.UseSetting("StatusRelay:Auth:Users:0:PasswordHash", StatusRelay.Web.StatusRelayAuth.HashPassword("x"));
            b.UseSetting("StatusRelay:Sources:0:Name", "Pushed");
            b.UseSetting("StatusRelay:Sources:0:Type", "inbound");
            b.UseSetting("StatusRelay:Sources:0:Url", "https://example.com");
            b.UseSetting("StatusRelay:Sources:0:Settings:token", Token);
            b.UseSetting("StatusRelay:Sources:1:Name", "No token");
            b.UseSetting("StatusRelay:Sources:1:Type", "inbound");
            b.UseSetting("StatusRelay:Sources:1:Url", "https://example.com");
            b.UseSetting("StatusRelay:Sources:2:Name", "Polled");
            b.UseSetting("StatusRelay:Sources:2:Type", "statuspage");
            b.UseSetting("StatusRelay:Sources:2:Url", "https://localhost:1");
            b.UseSetting("StatusRelay:Sources:2:Settings:token", Token);
        });
    }

    private static readonly object Message = new { id = "a", title = "Broken", status = "investigating", severity = "major outage" };

    [Fact]
    public async Task A_message_with_the_right_token_opens_an_incident_and_raises_an_event_at_once()
    {
        var client = _app.CreateClient();
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync($"/hooks/pushed/{Token}", Message)).StatusCode);

        var dashboard = JsonDocument.Parse(await client.GetStringAsync("/api/dashboard")).RootElement;
        var source = dashboard.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "pushed");
        Assert.Equal("MajorOutage", source.GetProperty("health").GetString());
        Assert.False(source.GetProperty("pending").GetBoolean());
        Assert.Equal("IncidentOpened", dashboard.GetProperty("events")[0].GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("pushed", "wrong-token")]
    [InlineData("nothing", Token)]
    [InlineData("no-token", Token)]
    [InlineData("no-token", "")]
    [InlineData("polled", Token)]
    public async Task Wrong_tokens_and_unknown_or_unsuitable_sources_look_the_same(string id, string token)
    {
        var response = await _app.CreateClient().PostAsJsonAsync($"/hooks/{id}/{token}", Message);
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task Rubbish_gets_a_400_that_reveals_nothing()
    {
        var response = await _app.CreateClient().PostAsync($"/hooks/pushed/{Token}", new StringContent("not json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Oversized_messages_are_refused()
    {
        var huge = new StringContent(new string('x', 1024 * 1024 + 1));
        var response = await _app.CreateClient().PostAsync($"/hooks/pushed/{Token}", huge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    public void Dispose()
    {
        _app.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}

public class EmailAdapterTests
{
    private static readonly SourceDefinition Source = new() { Name = "Doc360", Url = "https://x", Type = "email" };

    private static MailItem Mail(string subject, string body = "", string from = "status@document360.com", int minute = 0, params string[] references) =>
        new(Guid.NewGuid().ToString("N"), from, subject, body, DateTimeOffset.Parse("2026-11-04T10:00:00Z").AddMinutes(minute), null, references);

    [Theory]
    [InlineData("status@document360.com", "Incident", "document360.com", null, true)]
    [InlineData("other@example.com", "Incident", "document360.com", null, false)]
    [InlineData("a@b.com", "Incident: slow", "x.com, b.com", null, true)]
    [InlineData("a@b.com", "Weekly newsletter", null, "incident|maintenance", false)]
    [InlineData("a@b.com", "New MAINTENANCE window", null, "incident|maintenance", true)]
    public void Mail_is_matched_by_sender_and_subject(string from, string subject, string? fromRule, string? subjectRule, bool expected) =>
        Assert.Equal(expected, EmailAdapter.Matches(Mail(subject, from: from), fromRule, subjectRule));

    [Theory]
    [InlineData("Incident: slow", true)]
    [InlineData("Incident resolved", false)]
    public void A_subject_pattern_with_a_lookahead_still_works(string subject, bool expected) =>
        Assert.Equal(expected, EmailAdapter.Matches(Mail(subject), null, "^incident(?!.*resolved)"));

    [Fact]
    public void A_pattern_that_would_backtrack_badly_answers_at_once()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(EmailAdapter.Matches(Mail(new string('a', 5000) + "!"), null, "^(a+)+$"));
        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(500), $"Took {started.Elapsed}.");
    }

    [Fact]
    public void A_bad_subject_pattern_is_explained() =>
        Assert.Throws<SourceFormatException>(() => EmailAdapter.Matches(Mail("x"), null, "("));

    [Fact]
    public void A_thread_opens_updates_and_resolves_by_subject()
    {
        var opened = EmailAdapter.Apply(null, [Mail("[Investigating] Slow search", "<p>We are looking.</p>")], Source);
        var incident = opened.Incidents.Single();
        Assert.Equal(IncidentState.Investigating, incident.State);
        Assert.Equal("We are looking.", incident.LatestMessage);
        Assert.Equal(ServiceHealth.Degraded, opened.Overall);

        var updated = EmailAdapter.Apply(opened, [Mail("Re: [Identified] Slow search", "Found it.", minute: 5)], Source);
        Assert.Equal(IncidentState.Identified, updated.Incidents.Single().State);
        Assert.Equal(2, updated.Incidents.Single().Updates.Count);
        Assert.Equal("[Investigating] Slow search", updated.Incidents.Single().Title);

        var resolved = EmailAdapter.Apply(updated, [Mail("[Resolved] Slow search", minute: 9)], Source);
        Assert.Empty(resolved.Incidents);
        Assert.Equal(ServiceHealth.Operational, resolved.Overall);
    }

    [Fact]
    public void Follow_ups_join_by_references_even_with_a_different_subject()
    {
        var opened = EmailAdapter.Apply(null, [Mail("Slow search", "Investigating", references: "root@x")], Source);
        var closed = EmailAdapter.Apply(opened, [Mail("All clear now", "This is resolved.", minute: 5, references: "root@x")], Source);
        Assert.Empty(closed.Incidents);
    }

    [Fact]
    public void Several_emails_in_one_poll_apply_oldest_first()
    {
        var snapshot = EmailAdapter.Apply(null,
        [
            Mail("[Resolved] Slow search", minute: 9),
            Mail("[Investigating] Slow search", minute: 0),
        ], Source);
        Assert.Empty(snapshot.Incidents);
    }

    [Fact]
    public void Different_problems_stay_separate_and_severity_words_count()
    {
        var snapshot = EmailAdapter.Apply(null,
        [
            Mail("Slow search", "We are investigating."),
            Mail("Major outage in uploads", "We are investigating."),
        ], Source);
        Assert.Equal(2, snapshot.Incidents.Count);
        Assert.Equal(ServiceHealth.MajorOutage, snapshot.Overall);
    }

    [Fact]
    public void Maintenance_mail_is_treated_as_maintenance()
    {
        var incident = EmailAdapter.Apply(null, [Mail("Scheduled maintenance on Sunday", "We will upgrade.")], Source).Incidents.Single();
        Assert.Equal(IncidentState.MaintenanceScheduled, incident.State);
        Assert.Equal(ServiceHealth.Maintenance, incident.Impact);
    }

    private sealed class FakeMailbox(params MailItem[] mail) : IMailboxReader
    {
        public List<string> Processed { get; } = [];
        public Task<IReadOnlyList<MailItem>> ReadAsync(SourceDefinition source, CancellationToken ct) => Task.FromResult<IReadOnlyList<MailItem>>(mail);
        public Task MarkProcessedAsync(SourceDefinition source, IReadOnlyList<string> ids, CancellationToken ct)
        {
            Processed.AddRange(ids);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Only_matching_mail_is_used_and_moved()
    {
        var wanted = Mail("Slow search", "Investigating");
        var other = Mail("Your invoice", from: "billing@example.com");
        var mailbox = new FakeMailbox(wanted, other);
        var folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
        var store = new StatusRelay.Core.Storage.SqliteStatusStore(
            Microsoft.Extensions.Options.Options.Create(new StatusRelayOptions()),
            new StatusRelay.Core.Storage.DataFolder(folder),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<StatusRelay.Core.Storage.SqliteStatusStore>.Instance);
        try
        {
            var source = new SourceDefinition { Name = "Doc360", Url = "https://x", Settings = { ["from"] = "document360.com" } };
            var snapshot = await new EmailAdapter(mailbox, store).FetchAsync(source, CancellationToken.None);

            Assert.Single(snapshot.Incidents);
            Assert.Equal(wanted.Id, Assert.Single(mailbox.Processed));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }
}
