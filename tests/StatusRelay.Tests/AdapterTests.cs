using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

public class StatuspageAdapterTests
{
    private static JsonElement Fixture() => JsonDocument.Parse(File.ReadAllText(Path.Combine("Fixtures", "statuspage-summary.json"))).RootElement;

    [Fact]
    public void Reads_overall_components_incidents_and_maintenance()
    {
        var snapshot = StatuspageAdapter.Parse(Fixture(), new SourceDefinition { Name = "GitHub", Url = "https://www.githubstatus.com" });

        Assert.Equal(ServiceHealth.Degraded, snapshot.Overall);
        Assert.Equal("Minor Service Outage", snapshot.Description);

        // The group header is not a component itself; its children carry its name.
        Assert.Equal(4, snapshot.Components.Count);
        var actions = snapshot.Components.Single(c => c.Name == "Actions");
        Assert.Equal("Core", actions.Group);
        Assert.Equal(ServiceHealth.Degraded, actions.Health);

        Assert.Equal(3, snapshot.Incidents.Count);
        var delays = snapshot.Incidents.Single(i => i.ExternalId == "inc1");
        Assert.Equal(IncidentState.Identified, delays.State);
        Assert.Equal(ServiceHealth.Degraded, delays.Impact);
        Assert.Equal("We have identified the cause.", delays.LatestMessage);
        Assert.Equal(new[] { "Actions" }, delays.AffectedComponents);
        Assert.Equal(new[] { IncidentState.Identified, IncidentState.Investigating }, delays.Updates.Select(u => u.State));
        Assert.Equal("We have identified the cause.", delays.Updates[0].Message);

        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Incidents.Single(i => i.ExternalId == "inc2").Impact);

        var maintenance = snapshot.Incidents.Single(i => i.ExternalId == "mnt1");
        Assert.Equal(IncidentState.MaintenanceScheduled, maintenance.State);
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T14:00:00Z"), maintenance.ScheduledFor);
    }

    [Fact]
    public void Component_filter_limits_components_incidents_and_overall_health()
    {
        var source = new SourceDefinition { Name = "GitHub", Url = "https://x", Components = ["Copilot"] };
        var snapshot = StatuspageAdapter.Parse(Fixture(), source);

        Assert.Single(snapshot.Components);
        Assert.Equal("Copilot", snapshot.Components[0].Name);
        Assert.Equal(new[] { "inc2" }, snapshot.Incidents.Select(i => i.ExternalId));
        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Overall);
    }

    [Fact]
    public void Group_names_can_be_used_in_the_filter()
    {
        var snapshot = StatuspageAdapter.Parse(Fixture(), new SourceDefinition { Url = "https://x", Components = ["Core /"] });
        Assert.Equal(new[] { "Git Operations", "Actions" }, snapshot.Components.Select(c => c.Name));
    }

    [Fact]
    public void Maintenance_starts_at_its_window_and_shared_component_names_carry_their_group()
    {
        // Shaped like Twilio's live summary: started_at on scheduled maintenance is when the notice was posted,
        // and the same component name appears in two groups.
        var doc = JsonDocument.Parse("""
            {
              "status": { "indicator": "none", "description": "All Systems Operational" },
              "components": [
                { "id": "g1", "name": "CARRIER NETWORK", "status": "operational", "group": true },
                { "id": "g2", "name": "ZIPWHIP MESSAGING", "status": "operational", "group": true },
                { "id": "a", "name": "SMS Long Code, North America", "status": "operational", "group": false, "group_id": "g1" },
                { "id": "b", "name": "SMS Long Code, North America", "status": "operational", "group": false, "group_id": "g2" },
                { "id": "c", "name": "SMS, APAC", "status": "operational", "group": false, "group_id": "g1" }
              ],
              "incidents": [],
              "scheduled_maintenances": [
                {
                  "id": "m1", "name": "Carrier maintenance", "status": "scheduled", "impact": "maintenance",
                  "created_at": "2026-10-08T16:40:56Z", "started_at": "2026-10-08T16:40:56Z",
                  "scheduled_for": "2026-11-02T20:00:00Z", "scheduled_until": "2026-11-02T22:00:00Z",
                  "incident_updates": [],
                  "components": [
                    { "id": "a", "name": "SMS Long Code, North America", "group_id": "g1" },
                    { "id": "b", "name": "SMS Long Code, North America", "group_id": "g2" },
                    { "id": "c", "name": "SMS, APAC", "group_id": "g1" }
                  ]
                }
              ]
            }
            """).RootElement;

        var maintenance = StatuspageAdapter.Parse(doc, new SourceDefinition { Url = "https://x" }).Incidents.Single();

        Assert.Equal(DateTimeOffset.Parse("2026-11-02T20:00:00Z"), maintenance.StartedAt);
        Assert.Equal(
            new[] { "CARRIER NETWORK / SMS Long Code, North America", "ZIPWHIP MESSAGING / SMS Long Code, North America", "SMS, APAC" },
            maintenance.AffectedComponents);
    }

    [Fact]
    public void Rejects_documents_that_are_not_statuspage()
    {
        var doc = JsonDocument.Parse("""{ "hello": "world" }""").RootElement;
        Assert.Throws<SourceFormatException>(() => StatuspageAdapter.Parse(doc, new SourceDefinition { Url = "https://x" }));
    }
}

public class StatusIoAdapterTests
{
    private static JsonElement Fixture() => JsonDocument.Parse(File.ReadAllText(Path.Combine("Fixtures", "statusio-status.json"))).RootElement;

    [Fact]
    public void Reads_containers_as_components_and_latest_message()
    {
        var snapshot = StatusIoAdapter.Parse(Fixture(), new SourceDefinition { Url = "https://status.example.com" }, "https://status.example.com", "abc");

        Assert.Equal(ServiceHealth.MajorOutage, snapshot.Overall);
        Assert.Equal(4, snapshot.Components.Count);
        var middleEast = snapshot.Components.Single(c => c.Name == "Middle East");
        Assert.Equal("Halo Core Application", middleEast.Group);
        Assert.Equal(ServiceHealth.MajorOutage, middleEast.Health);

        var incident = snapshot.Incidents.Single(i => !i.IsMaintenance);
        Assert.Equal(IncidentState.Monitoring, incident.State);
        Assert.Equal(ServiceHealth.MajorOutage, incident.Impact);
        Assert.Equal("There is no current timeline for restoring service.", incident.LatestMessage);
        Assert.Equal(new[] { IncidentState.Monitoring, IncidentState.Identified }, incident.Updates.Select(u => u.State));
        Assert.Equal("There is no current timeline for restoring service.", incident.Updates[0].Message);
        Assert.Equal("https://status.example.com/pages/incident/abc/6adf180278316b05ca79a309", incident.Url);

        var maintenance = snapshot.Incidents.Single(i => i.IsMaintenance);
        Assert.Equal(IncidentState.MaintenanceScheduled, maintenance.State);
        Assert.Equal(DateTimeOffset.Parse("2026-11-03T16:00:00Z"), maintenance.ScheduledFor);
        // datetime_open is when the notice went up (as on Let's Encrypt's page); the start is the planned start.
        Assert.Equal(DateTimeOffset.Parse("2026-11-03T16:00:00Z"), maintenance.StartedAt);
    }

    [Fact]
    public void Filter_by_region_gives_regional_health()
    {
        var snapshot = StatusIoAdapter.Parse(Fixture(), new SourceDefinition { Url = "https://x", Components = ["APAC"] }, "https://x", "abc");

        Assert.Single(snapshot.Components);
        Assert.Equal("APAC", snapshot.Components[0].Name);
        // The outage is in the Middle East only, so an APAC view stays green.
        Assert.DoesNotContain(snapshot.Incidents, i => !i.IsMaintenance);
        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);

        var middleEast = StatusIoAdapter.Parse(Fixture(), new SourceDefinition { Url = "https://x", Components = ["Middle East"] }, "https://x", "abc");
        Assert.Equal(new[] { "Halo Core Application / Middle East" }, middleEast.Incidents.Single(i => !i.IsMaintenance).AffectedComponents);
        Assert.Equal(ServiceHealth.MajorOutage, middleEast.Overall);
    }

    [Theory]
    [InlineData("<a href=\"/pages/history/63ef45da7ee94905308a1a4a\">History</a>", "63ef45da7ee94905308a1a4a")]
    [InlineData("<a href=\"https://letsencrypt.status.io/pages/55957a99e800baa4470002da\">Status</a>", "55957a99e800baa4470002da")]
    [InlineData("<p>no id here</p>", null)]
    public void Finds_page_id_in_html(string html, string? expected) =>
        Assert.Equal(expected, StatusIoAdapter.FindPageIdInHtml(html));
}

public class IncidentIoAdapterTests
{
    [Fact]
    public void Reads_widget_document()
    {
        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine("Fixtures", "incidentio-widget.json"))).RootElement;
        var snapshot = IncidentIoAdapter.Parse(root, new SourceDefinition { Url = "https://status.openai.com" });

        Assert.Equal(ServiceHealth.Degraded, snapshot.Overall);
        Assert.Equal("Codex / Codex Web", snapshot.Components.Single().FullName);

        var incident = snapshot.Incidents.Single(i => !i.IsMaintenance);
        Assert.Equal(IncidentState.Monitoring, incident.State);
        Assert.Equal(ServiceHealth.Degraded, incident.Impact);

        var maintenance = snapshot.Incidents.Single(i => i.IsMaintenance);
        Assert.Equal(IncidentState.MaintenanceScheduled, maintenance.State);
        Assert.Equal(DateTimeOffset.Parse("2026-11-05T04:00:00Z"), maintenance.ScheduledUntil);
    }
}

public class RssAdapterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-30T10:00:00Z");

    [Fact]
    public void Statuspage_feed_keeps_only_open_items_within_lookback()
    {
        var xml = File.ReadAllText(Path.Combine("Fixtures", "statuspage-history.rss"));
        var snapshot = RssAdapter.Parse(xml, new SourceDefinition { Url = "https://status.grafana.com/history.rss" }, Now);

        Assert.Equal(2, snapshot.Incidents.Count);

        var incident = snapshot.Incidents.Single(i => i.Title == "Degraded Cloud Integrations");
        Assert.Equal(IncidentState.Monitoring, incident.State);
        Assert.Equal(DateTimeOffset.Parse("2026-10-30T08:05:00Z"), incident.StartedAt);
        Assert.Equal("Monitoring - Things are no longer degraded.", incident.LatestMessage);

        var maintenance = snapshot.Incidents.Single(i => i.IsMaintenance);
        Assert.Equal(IncidentState.MaintenanceInProgress, maintenance.State);
        Assert.Equal(DateTimeOffset.Parse("2026-10-30T07:00:00Z"), maintenance.StartedAt);

        Assert.Equal(ServiceHealth.Degraded, snapshot.Overall);
        Assert.Equal("Grafana Cloud Status - Incident History", snapshot.Description);
    }

    [Fact]
    public void Atom_items_without_status_words_are_open_only_within_active_window()
    {
        var xml = File.ReadAllText(Path.Combine("Fixtures", "azure.atom"));
        var snapshot = RssAdapter.Parse(xml, new SourceDefinition { Url = "https://azure", Settings = new() { ["activeWindowHours"] = "24" } }, Now);

        var incident = Assert.Single(snapshot.Incidents);
        Assert.Equal("urn:azure:issue:ABC-123", incident.ExternalId);
        Assert.Equal(IncidentState.Investigating, incident.State);
        Assert.Equal("https://azure.status.microsoft/en-us/status", incident.Url);
        Assert.Equal(DateTimeOffset.Parse("2026-10-30T09:45:00Z"), incident.UpdatedAt);
    }

    [Fact]
    public void Unknown_items_can_be_ignored()
    {
        var xml = File.ReadAllText(Path.Combine("Fixtures", "azure.atom"));
        var snapshot = RssAdapter.Parse(xml, new SourceDefinition { Url = "https://azure", Settings = new() { ["unknownIsActive"] = "false" } }, Now);
        Assert.Empty(snapshot.Incidents);
        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);
    }

    [Fact]
    public void Invalid_xml_is_a_format_error() =>
        Assert.Throws<SourceFormatException>(() => RssAdapter.Parse("<html><body>not a feed", new SourceDefinition { Url = "https://x" }, Now));
}

public class JsonFeedAdapterTests
{
    private const string Body = """
        {
          "service": { "state": "degraded" },
          "data": {
            "incidents": [
              { "key": "A1", "headline": "Login slow", "phase": "Investigating", "sev": "partial_outage",
                "times": { "changed": "2026-10-30T09:00:00Z" }, "latest": { "text": "Looking into it" }, "link": "https://x/a1" },
              { "key": "A2", "headline": "Old problem", "phase": "resolved", "sev": "major_outage" }
            ]
          }
        }
        """;

    [Fact]
    public void Maps_fields_with_paths_and_drops_closed_items()
    {
        var source = new SourceDefinition
        {
            Url = "https://x",
            Settings = new(StringComparer.OrdinalIgnoreCase)
            {
                ["itemsPath"] = "data.incidents",
                ["idPath"] = "key",
                ["titlePath"] = "headline",
                ["statusPath"] = "phase",
                ["impactPath"] = "sev",
                ["updatedPath"] = "times.changed",
                ["messagePath"] = "latest.text",
                ["urlPath"] = "link",
                ["overallPath"] = "service.state",
            },
        };

        var snapshot = JsonFeedAdapter.Parse(JsonDocument.Parse(Body).RootElement, source);

        var incident = Assert.Single(snapshot.Incidents);
        Assert.Equal("A1", incident.ExternalId);
        Assert.Equal("Login slow", incident.Title);
        Assert.Equal(IncidentState.Investigating, incident.State);
        Assert.Equal(ServiceHealth.PartialOutage, incident.Impact);
        Assert.Equal("Looking into it", incident.LatestMessage);
        Assert.Equal(DateTimeOffset.Parse("2026-10-30T09:00:00Z"), incident.UpdatedAt);
        Assert.Equal(ServiceHealth.Degraded, snapshot.Overall);
    }

    [Fact]
    public void Missing_items_path_is_explained()
    {
        var ex = Assert.Throws<SourceFormatException>(() => JsonFeedAdapter.Parse(JsonDocument.Parse("{}").RootElement, new SourceDefinition { Url = "https://x" }));
        Assert.Contains("itemsPath", ex.Message);
    }
}

public class JsonPathTests
{
    private static readonly JsonElement Doc = JsonDocument.Parse("""{ "a": { "b": [ { "c": "x" }, { "c": 5 } ] }, "Mixed": "y" }""").RootElement;

    [Theory]
    [InlineData("a.b[0].c", "x")]
    [InlineData("$.a.b[1].c", "5")]
    [InlineData("mixed", "y")]
    [InlineData("a.missing", null)]
    [InlineData("a.b[9].c", null)]
    public void Selects_values(string path, string? expected) => Assert.Equal(expected, JsonPath.SelectString(Doc, path));
}

public class StatusTextTests
{
    [Theory]
    [InlineData("operational", ServiceHealth.Operational)]
    [InlineData("degraded_performance", ServiceHealth.Degraded)]
    [InlineData("Partial Outage", ServiceHealth.PartialOutage)]
    [InlineData("major_outage", ServiceHealth.MajorOutage)]
    [InlineData("full_outage", ServiceHealth.MajorOutage)]
    [InlineData("under_maintenance", ServiceHealth.Maintenance)]
    [InlineData("something else", ServiceHealth.Unknown)]
    public void Maps_health(string text, ServiceHealth expected) => Assert.Equal(expected, StatusText.ToHealth(text));

    [Theory]
    [InlineData("investigating", IncidentState.Investigating)]
    [InlineData("identified", IncidentState.Identified)]
    [InlineData("fixing", IncidentState.Identified)]
    [InlineData("monitoring", IncidentState.Monitoring)]
    [InlineData("resolved", IncidentState.Resolved)]
    [InlineData("postmortem", IncidentState.Resolved)]
    [InlineData("maintenance_scheduled", IncidentState.MaintenanceScheduled)]
    [InlineData("maintenance_in_progress", IncidentState.MaintenanceInProgress)]
    [InlineData("in_progress", IncidentState.MaintenanceInProgress)]
    [InlineData("completed", IncidentState.MaintenanceCompleted)]
    public void Maps_state(string text, IncidentState expected) => Assert.Equal(expected, StatusText.ToState(text));

    [Theory]
    [InlineData("<strong>Resolved</strong> - fixed. <strong>Investigating</strong> - looking.", IncidentState.Resolved)]
    [InlineData("<strong>Update</strong> - still working. <strong>Identified</strong> - found it.", IncidentState.Investigating)]
    [InlineData("<strong>In progress</strong> - Scheduled maintenance is in progress.", IncidentState.MaintenanceInProgress)]
    [InlineData("No keywords at all.", IncidentState.Unknown)]
    public void Finds_first_state_in_text(string text, IncidentState expected) => Assert.Equal(expected, StatusText.FirstStateIn(text));
}

/// <summary>AdminLabs pages, such as Document360's. The fixture was saved from status.document360.com on 8 Dec 2026.</summary>
public class AdminLabsAdapterTests
{
    private const string Origin = "https://status.document360.com";
    private const string PageId = "107010e5-4082-11e8-88e9-000c29d658bc";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");

    private static SourceSnapshot Read(string json, params string[] components) =>
        AdminLabsAdapter.Parse(JsonDocument.Parse(json).RootElement,
            new SourceDefinition { Url = Origin, Components = [.. components] }, Origin, PageId, Now);

    [Fact]
    public void Reads_the_live_page_with_every_part_under_its_region()
    {
        var snapshot = Read(File.ReadAllText(Path.Combine("Fixtures", "adminlabs-status.json")));

        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);
        Assert.Equal(15, snapshot.Components.Count);
        Assert.Contains(snapshot.Components, c => c.FullName == "Europe / Knowledge base");
        Assert.All(snapshot.Components, c => Assert.Equal(ServiceHealth.Operational, c.Health));
        // Every incident on the live page is resolved or closed.
        Assert.Empty(snapshot.Incidents);
    }

    private const string Trouble = """
        {
          "status_page_id": "107010e5-4082-11e8-88e9-000c29d658bc",
          "name": "Document360 Status",
          "overall_status_code": "warning",
          "components": [
            { "id": "eu", "name": "Europe", "state": "degradedPerformance", "state_label": "Degraded performance", "children": [
              { "id": "kb", "name": "Knowledge base", "state": "partialOutage", "state_label": "Partial outage" },
              { "id": "portal", "name": "Portal", "state": "operational", "state_label": "Operational" } ] },
            { "id": "us", "name": "US", "state": "operational", "state_label": "Operational", "children": [
              { "id": "us-kb", "name": "Knowledge base", "state": "operational", "state_label": "Operational" } ] }
          ],
          "incidents": [
            { "id": "open-1", "title": "Slowness in the EU knowledge base", "state": "open",
              "state_changes": [
                { "state": "open", "created_at": "2026-12-08T10:00:00+00:00", "description": "We are looking into it." },
                { "state": "resolutionInProgress", "created_at": "2026-12-08T11:00:00+00:00", "description": "A fix is <b>being rolled out</b>." } ],
              "affected_components": [ { "id": "eu", "name": "Europe", "children": [ { "id": "kb", "name": "Knowledge base" } ] } ] }
          ],
          "resolved_incidents": [
            { "id": "old-1", "title": "Old problem", "state": "resolved",
              "state_changes": [ { "state": "resolved", "created_at": "2026-12-01T10:00:00+00:00", "description": "Fixed." } ],
              "affected_components": [] }
          ],
          "maintenances": [
            { "id": "mw-1", "title": "Database upgrade", "starts_at": "2026-12-10T22:00:00+00:00", "ends_at": "2026-12-10T23:00:00+00:00",
              "state_changes": [], "affected_components": [ { "id": "us", "name": "US", "children": [] } ] },
            { "id": "mw-0", "title": "Last week's upgrade", "starts_at": "2026-12-01T22:00:00+00:00", "ends_at": "2026-12-01T23:00:00+00:00",
              "state_changes": [], "affected_components": [] }
          ]
        }
        """;

    [Fact]
    public void Reads_open_incidents_degraded_parts_and_maintenance()
    {
        var snapshot = Read(Trouble);

        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Overall);
        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Components.Single(c => c.FullName == "Europe / Knowledge base").Health);

        var incident = snapshot.Incidents.Single(i => !i.IsMaintenance);
        Assert.Equal("open-1", incident.ExternalId);
        Assert.Equal(IncidentState.Identified, incident.State);
        Assert.Equal(ServiceHealth.PartialOutage, incident.Impact);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T10:00:00Z"), incident.StartedAt);
        Assert.Equal("A fix is being rolled out .", incident.LatestMessage);
        Assert.Equal(["Europe / Knowledge base"], incident.AffectedComponents);
        Assert.Equal($"{Origin}/status/incident/id/{PageId}-open-1", incident.Url);
        Assert.Equal([IncidentState.Identified, IncidentState.Investigating], incident.Updates.Select(u => u.State));

        // Upcoming maintenance is kept; finished maintenance is left out like any closed item.
        var maintenance = snapshot.Incidents.Single(i => i.IsMaintenance);
        Assert.Equal(IncidentState.MaintenanceScheduled, maintenance.State);
        Assert.Equal(DateTimeOffset.Parse("2026-12-10T23:00:00Z"), maintenance.ScheduledUntil);
    }

    [Fact]
    public void A_region_filter_keeps_only_that_region()
    {
        var snapshot = Read(Trouble, "US");

        Assert.Equal(["US / Knowledge base"], snapshot.Components.Select(c => c.FullName));
        Assert.Equal(["Database upgrade"], snapshot.Incidents.Select(i => i.Title));
        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);
    }

    [Fact]
    public void Something_else_is_refused()
    {
        Assert.Throws<SourceFormatException>(() => Read("""{"page":{},"status":{}}"""));
    }

    [Theory]
    [InlineData("""<script>url: "/status/subscribe/id/107010E5-4082-11e8-88e9-000c29d658bc"</script>""", "107010e5-4082-11e8-88e9-000c29d658bc")]
    [InlineData("""<a href="/status/incident/id/107010e5-4082-11e8-88e9-000c29d658bc-ed695e8d-03f6-11f0-8d2d-000c29cdc144">""", "107010e5-4082-11e8-88e9-000c29d658bc")]
    [InlineData("<html>no ids here</html>", null)]
    public void Finds_page_id_in_html(string html, string? expected) =>
        Assert.Equal(expected, AdminLabsAdapter.FindPageIdInHtml(html));
}
