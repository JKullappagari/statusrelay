using System.Net;
using System.Text;
using System.Text.Json;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

public class VendorAdapterTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static SourceDefinition Source(params string[] components) => new() { Name = "X", Url = "https://x", Components = [.. components] };

    // Same shape as the live API on 4 Nov 2026, including its "advisory" during maintenance.
    private const string DevOps = """
        { "lastUpdated": "2026-10-19T10:25:36.95Z",
          "status": { "health": "advisory", "message": "Service maintenance is in effect" },
          "services": [
            { "id": "Core services", "geographies": [ { "id": "US", "name": "United States", "health": "healthy" }, { "id": "AU", "name": "Australia", "health": "advisory" } ] },
            { "id": "Boards", "geographies": [ { "id": "AU", "name": "Australia", "health": "healthy" } ] } ] }
        """;

    [Fact]
    public void Azure_devops_reads_services_by_geography_and_opens_an_incident_while_unhealthy()
    {
        var snapshot = AzureDevOpsAdapter.Parse(Json(DevOps), Source());

        Assert.Equal(3, snapshot.Components.Count);
        Assert.Equal(ServiceHealth.Maintenance, snapshot.Overall);
        var incident = snapshot.Incidents.Single();
        Assert.Equal(IncidentState.MaintenanceInProgress, incident.State);
        Assert.Equal(new[] { "Core services / Australia" }, incident.AffectedComponents);
    }

    [Fact]
    public void Azure_devops_filter_gives_regional_health()
    {
        var us = AzureDevOpsAdapter.Parse(Json(DevOps), Source("United States"));
        Assert.Equal(ServiceHealth.Operational, us.Overall);
        Assert.Empty(us.Incidents);
    }

    [Theory]
    [InlineData("healthy", "Everything is looking good", ServiceHealth.Operational, 0)]
    [InlineData("degraded", "Slow", ServiceHealth.Degraded, 1)]
    [InlineData("unhealthy", "Down", ServiceHealth.MajorOutage, 1)]
    [InlineData("advisory", "Heads up about a change", ServiceHealth.Degraded, 1)]
    public void Azure_devops_health_values(string health, string message, ServiceHealth expected, int incidents)
    {
        var snapshot = AzureDevOpsAdapter.Parse(Json($$"""{ "status": { "health": "{{health}}", "message": "{{message}}" }, "services": [] }"""), Source());
        Assert.Equal(expected, snapshot.Overall);
        Assert.Equal(incidents, snapshot.Incidents.Count);
    }

    [Fact]
    public void Azure_devops_rejects_other_documents() =>
        Assert.Throws<SourceFormatException>(() => AzureDevOpsAdapter.Parse(Json("{}"), Source()));

    [Fact]
    public void Zendesk_with_nothing_active_is_operational()
    {
        var empty = Json("""{ "data": [], "included": [] }""");
        var snapshot = ZendeskAdapter.Parse(empty, empty, Source(), "https://status.zendesk.com");
        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);
        Assert.Empty(snapshot.Incidents);
    }

    [Fact]
    public void Zendesk_reads_incidents_with_their_updates_and_services()
    {
        var active = Json("""
            { "data": [ { "id": "7", "type": "incident",
                "attributes": { "title": "Support is slow", "impact": "major", "started_at": "2026-11-01T10:00:00Z" },
                "relationships": { "incident_updates": { "data": [ { "id": "u1", "type": "incident_update" } ] }, "services": { "data": [ { "id": "s1", "type": "service" } ] } } } ],
              "included": [
                { "id": "u1", "type": "incident_update", "attributes": { "description": "<b>Looking</b> into it", "created_at": "2026-11-01T10:05:00Z" } },
                { "id": "u2", "type": "incident_update", "attributes": { "description": "Another incident", "created_at": "2026-11-01T10:06:00Z" } },
                { "id": "s1", "type": "service", "attributes": { "name": "Support" } } ] }
            """);
        var snapshot = ZendeskAdapter.Parse(active, Json("""{ "data": [] }"""), Source(), "https://status.zendesk.com");

        var incident = snapshot.Incidents.Single();
        Assert.Equal(ServiceHealth.PartialOutage, incident.Impact);
        Assert.Equal(IncidentState.Investigating, incident.State);
        Assert.Equal("Looking into it", incident.LatestMessage);
        Assert.Single(incident.Updates);
        Assert.Equal(new[] { "Support" }, incident.AffectedComponents);
        Assert.Equal("https://status.zendesk.com/incidents/7", incident.Url);
        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Overall);
    }

    [Fact]
    public void Zendesk_maintenance_is_scheduled_or_in_progress_by_its_start_time()
    {
        var maintenance = Json("""
            { "data": [
                { "id": "a", "attributes": { "title": "Later", "start_time": "2999-01-01T00:00:00Z" } },
                { "id": "b", "attributes": { "title": "Now", "start_time": "2020-01-01T00:00:00Z" } } ] }
            """);
        var snapshot = ZendeskAdapter.Parse(Json("""{ "data": [] }"""), maintenance, Source(), "https://x");

        Assert.Equal(IncidentState.MaintenanceScheduled, snapshot.Incidents.Single(i => i.ExternalId == "a").State);
        Assert.Equal(IncidentState.MaintenanceInProgress, snapshot.Incidents.Single(i => i.ExternalId == "b").State);
    }

    private static readonly JsonElement[] Graph =
    [
        Json("""
            { "service": "Exchange Online", "status": "serviceDegradation", "issues": [
                { "id": "EX1", "title": "Mail delays", "classification": "incident", "status": "serviceDegradation", "service": "Exchange Online", "isResolved": false,
                  "startDateTime": "2026-11-01T08:00:00Z", "lastModifiedDateTime": "2026-11-01T09:00:00Z", "impactDescription": "Users see delays.",
                  "posts": [ { "createdDateTime": "2026-11-01T08:30:00Z", "description": { "contentType": "html", "content": "<p>First</p>" } },
                             { "createdDateTime": "2026-11-01T09:00:00Z", "description": { "contentType": "html", "content": "<p>Latest</p>" } } ] },
                { "id": "EX0", "title": "Old", "classification": "incident", "isResolved": true, "service": "Exchange Online" } ] }
            """),
        Json("""{ "service": "Teams", "status": "serviceOperational", "issues": [] }"""),
    ];

    [Fact]
    public void Microsoft_365_reads_services_and_only_unresolved_issues()
    {
        var snapshot = Microsoft365Adapter.Parse(Graph, Source());

        Assert.Equal(ServiceHealth.Degraded, snapshot.Components.Single(c => c.Name == "Exchange Online").Health);
        Assert.Equal(ServiceHealth.Operational, snapshot.Components.Single(c => c.Name == "Teams").Health);

        var issue = snapshot.Incidents.Single();
        Assert.Equal("EX1", issue.ExternalId);
        Assert.Equal(ServiceHealth.PartialOutage, issue.Impact);
        Assert.Equal("Latest", issue.LatestMessage);
        Assert.Equal(2, issue.Updates.Count);
        Assert.Equal(new[] { "Exchange Online" }, issue.AffectedComponents);
        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Overall);
    }

    [Fact]
    public void Microsoft_365_filter_limits_to_chosen_services()
    {
        var snapshot = Microsoft365Adapter.Parse(Graph, Source("Teams"));
        Assert.Equal(ServiceHealth.Operational, snapshot.Overall);
        Assert.Empty(snapshot.Incidents);
    }

    [Fact]
    public void Azure_service_health_reads_issues_and_maintenance()
    {
        var now = DateTimeOffset.Parse("2026-11-04T00:00:00Z");
        var snapshot = AzureServiceHealthAdapter.Parse(Json("""
            { "data": [
                { "name": "AB-1", "title": "Storage errors", "summary": "<p>Errors in <b>East US</b></p>", "level": "Error", "eventType": "ServiceIssue", "impactStart": "2026-11-03T00:00:00Z", "lastUpdate": "2026-11-03T01:00:00Z", "impact": [ { "ImpactedService": "Storage" } ] },
                { "name": "AB-2", "title": "VM patching", "level": "Informational", "eventType": "PlannedMaintenance", "impactStart": "2026-11-10T00:00:00Z", "impact": [] } ] }
            """), Source(), now);

        var issue = snapshot.Incidents.Single(i => i.ExternalId == "AB-1");
        Assert.Equal(ServiceHealth.PartialOutage, issue.Impact);
        Assert.Equal("Errors in East US", issue.LatestMessage);
        Assert.Equal(new[] { "Storage" }, issue.AffectedComponents);
        Assert.Equal(IncidentState.MaintenanceScheduled, snapshot.Incidents.Single(i => i.ExternalId == "AB-2").State);
        Assert.Equal(ServiceHealth.PartialOutage, snapshot.Overall);
    }
}

public class ConnectionTests
{
    private static HttpResponseMessage TokenReply(string token, int expiresIn = 3600) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""{ "access_token": "{{token}}", "expires_in": {{expiresIn}} }""", Encoding.UTF8, "application/json"),
    };

    private static (ConnectionAuthenticator Auth, RecordingHandler Handler) Make(ConnectionDefinition connection, params HttpResponseMessage[] replies)
    {
        var handler = new RecordingHandler(replies);
        var options = new StaticOptions(new StatusRelayOptions { Connections = [connection] });
        return (new ConnectionAuthenticator(new HandlerFactory(handler), options, TimeProvider.System), handler);
    }

    private static ConnectionDefinition Connection(string kind, params (string, string)[] settings)
    {
        var connection = new ConnectionDefinition { Id = "c", Kind = kind };
        foreach (var (key, value) in settings) connection.Settings[key] = value;
        return connection;
    }

    private static HttpRequestMessage Request() => new(HttpMethod.Get, "https://api.example.com/");

    [Fact]
    public async Task No_connection_changes_nothing()
    {
        var (auth, _) = Make(Connection("bearer"));
        var request = Request();
        await auth.ApplyAsync(request, null, null, CancellationToken.None);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task Bearer_api_key_and_basic_set_the_right_headers()
    {
        var request = Request();
        await Make(Connection("bearer", ("token", "abc"))).Auth.ApplyAsync(request, "c", null, CancellationToken.None);
        Assert.Equal("Bearer abc", request.Headers.Authorization!.ToString());

        request = Request();
        await Make(Connection("apikey", ("key", "k1"), ("header", "X-Key"))).Auth.ApplyAsync(request, "C", null, CancellationToken.None);
        Assert.Equal("k1", request.Headers.GetValues("X-Key").Single());

        request = Request();
        await Make(Connection("basic", ("username", "u"), ("password", "p"))).Auth.ApplyAsync(request, "c", null, CancellationToken.None);
        Assert.Equal("Basic dTpw", request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Entra_signs_in_once_and_reuses_the_token()
    {
        var connection = Connection("entra", ("tenantId", "t1"), ("clientId", "id"), ("clientSecret", "shh"));
        var (auth, handler) = Make(connection, TokenReply("tok1"));

        var first = Request();
        var second = Request();
        await auth.ApplyAsync(first, "c", "https://graph.microsoft.com/.default", CancellationToken.None);
        await auth.ApplyAsync(second, "c", "https://graph.microsoft.com/.default", CancellationToken.None);

        Assert.Equal("Bearer tok1", first.Headers.Authorization!.ToString());
        Assert.Equal("Bearer tok1", second.Headers.Authorization!.ToString());
        var call = handler.Sent.Single();
        Assert.Equal("https://login.microsoftonline.com/t1/oauth2/v2.0/token", call.Request.RequestUri!.AbsoluteUri);
        Assert.Contains("grant_type=client_credentials", call.Body);
        Assert.Contains("scope=https%3A%2F%2Fgraph.microsoft.com%2F.default", call.Body);
    }

    [Fact]
    public async Task A_token_close_to_expiry_is_renewed()
    {
        var connection = Connection("oauth2", ("tokenUrl", "https://idp.example/token"), ("clientId", "id"), ("clientSecret", "shh"));
        var (auth, handler) = Make(connection, TokenReply("short", expiresIn: 30), TokenReply("fresh"));

        await auth.ApplyAsync(Request(), "c", null, CancellationToken.None);
        var request = Request();
        await auth.ApplyAsync(request, "c", null, CancellationToken.None);

        Assert.Equal("Bearer fresh", request.Headers.Authorization!.ToString());
        Assert.Equal(2, handler.Sent.Count);
    }

    [Fact]
    public async Task A_failed_sign_in_explains_itself_without_quoting_secrets()
    {
        var connection = Connection("entra", ("tenantId", "t1"), ("clientId", "id"), ("clientSecret", "SUPER-SECRET"));
        var reply = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{ "error": "invalid_client" }""") };
        var (auth, _) = Make(connection, reply);

        var ex = await Assert.ThrowsAsync<SourceFormatException>(() => auth.ApplyAsync(Request(), "c", "scope", CancellationToken.None));

        Assert.Contains("invalid_client", ex.Message);
        Assert.DoesNotContain("SUPER-SECRET", ex.Message);
    }

    [Theory]
    [InlineData("missing")]
    public async Task An_unknown_connection_is_explained(string id)
    {
        var (auth, _) = Make(Connection("bearer", ("token", "abc")));
        var ex = await Assert.ThrowsAsync<SourceFormatException>(() => auth.ApplyAsync(Request(), id, null, CancellationToken.None));
        Assert.Contains(id, ex.Message);
    }

    [Fact]
    public async Task An_unknown_kind_and_missing_settings_are_explained()
    {
        await Assert.ThrowsAsync<SourceFormatException>(() => Make(Connection("carrier-pigeon")).Auth.ApplyAsync(Request(), "c", null, CancellationToken.None));
        await Assert.ThrowsAsync<SourceFormatException>(() => Make(Connection("bearer")).Auth.ApplyAsync(Request(), "c", null, CancellationToken.None));
    }
}
