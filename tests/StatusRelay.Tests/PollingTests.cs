using System.Net;
using System.Net.Http.Headers;
using System.Text;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

public class RetryDelayTests
{
    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 300)]
    [InlineData(4, 600)]
    [InlineData(5, 1200)]
    [InlineData(6, 2400)]
    [InlineData(7, 3600)]
    [InlineData(500, 3600)]
    public void Five_minute_source_backs_off_to_an_hour(int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), PollingService.RetryDelay(failures, TimeSpan.FromMinutes(5)));

    [Fact]
    public void Quick_retries_never_exceed_the_interval() =>
        Assert.Equal(TimeSpan.FromSeconds(60), PollingService.RetryDelay(2, TimeSpan.FromSeconds(60)));

    [Fact]
    public void A_slow_source_is_never_polled_more_often_than_its_interval() =>
        Assert.Equal(TimeSpan.FromHours(3), PollingService.RetryDelay(9, TimeSpan.FromHours(3)));
}

public class ConditionalRequestHandlerTests
{
    /// <summary>Answers from a queue and records the requests it was sent.</summary>
    private sealed class StubServer(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private static HttpResponseMessage Ok(string body, string? etag = null, DateTimeOffset? lastModified = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (etag is not null) response.Headers.ETag = new EntityTagHeaderValue(etag, isWeak: true);
        if (lastModified is not null) response.Content.Headers.LastModified = lastModified;
        return response;
    }

    private static (HttpClient Client, StubServer Server) Client(params HttpResponseMessage[] responses)
    {
        var server = new StubServer(responses);
        return (new HttpClient(new ConditionalRequestHandler(new ResponseCache()) { InnerHandler = server }), server);
    }

    [Fact]
    public async Task Not_modified_returns_the_saved_body()
    {
        var (client, server) = Client(Ok("first", "\"v1\""), new HttpResponseMessage(HttpStatusCode.NotModified));

        Assert.Equal("first", await client.GetStringAsync("https://x/a"));
        var second = await client.GetAsync("https://x/a");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("first", await second.Content.ReadAsStringAsync());
        Assert.Equal("application/json", second.Content.Headers.ContentType!.MediaType);
        Assert.Empty(server.Requests[0].Headers.IfNoneMatch);
        Assert.Equal("W/\"v1\"", server.Requests[1].Headers.IfNoneMatch.Single().ToString());
    }

    [Fact]
    public async Task New_content_replaces_the_saved_copy()
    {
        var (client, server) = Client(Ok("first", "\"v1\""), Ok("second", "\"v2\""), new HttpResponseMessage(HttpStatusCode.NotModified));

        await client.GetStringAsync("https://x/a");
        Assert.Equal("second", await client.GetStringAsync("https://x/a"));
        Assert.Equal("second", await client.GetStringAsync("https://x/a"));
        Assert.Equal("W/\"v2\"", server.Requests[2].Headers.IfNoneMatch.Single().ToString());
    }

    [Fact]
    public async Task Last_modified_is_sent_back_when_there_is_no_etag()
    {
        var modified = DateTimeOffset.Parse("2026-10-30T10:00:00Z");
        var (client, server) = Client(Ok("first", lastModified: modified), new HttpResponseMessage(HttpStatusCode.NotModified));

        await client.GetStringAsync("https://x/a");
        Assert.Equal("first", await client.GetStringAsync("https://x/a"));
        Assert.Equal(modified, server.Requests[1].Headers.IfModifiedSince);
    }

    [Fact]
    public async Task Responses_without_validators_are_not_revalidated()
    {
        var (client, server) = Client(Ok("first"), Ok("second"));

        await client.GetStringAsync("https://x/a");
        Assert.Equal("second", await client.GetStringAsync("https://x/a"));
        Assert.Empty(server.Requests[1].Headers.IfNoneMatch);
    }

    [Fact]
    public async Task Different_credentials_do_not_share_a_saved_copy()
    {
        var (client, server) = Client(Ok("for-alice", "\"v1\""), Ok("for-bob", "\"v1\""));

        async Task<string> Get(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://x/a");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }

        Assert.Equal("for-alice", await Get("alice"));
        Assert.Equal("for-bob", await Get("bob"));
        Assert.Empty(server.Requests[1].Headers.IfNoneMatch);
    }

    [Fact]
    public async Task Failures_pass_through_and_keep_the_saved_copy()
    {
        var (client, server) = Client(Ok("first", "\"v1\""), new HttpResponseMessage(HttpStatusCode.BadGateway), new HttpResponseMessage(HttpStatusCode.NotModified));

        await client.GetStringAsync("https://x/a");
        Assert.Equal(HttpStatusCode.BadGateway, (await client.GetAsync("https://x/a")).StatusCode);
        Assert.Equal("first", await client.GetStringAsync("https://x/a"));
        Assert.Equal(3, server.Requests.Count);
    }
}
