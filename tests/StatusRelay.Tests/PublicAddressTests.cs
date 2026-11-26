using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>The "Add a provider" helper must not reach the server's own network, whatever the page does.</summary>
public sealed class PublicAddressTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TcpListener _local = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _connections;

    public PublicAddressTests()
    {
        // A tiny web server on loopback that answers every request like a Statuspage summary.
        _local.Start();
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _local.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                var stream = client.GetStream();
                var buffer = new byte[4096];
                await stream.ReadAsync(buffer, _stop.Token);
                var body = """{"page":{"id":"p","name":"Internal"},"status":{"indicator":"none"}}""";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), _stop.Token);
            }
        });
    }

    private string LocalUrl => $"http://127.0.0.1:{((IPEndPoint)_local.LocalEndpoint).Port}";

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.10.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)] // cloud metadata
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:4700::1111", false)]
    public void Private_and_local_addresses_are_recognised(string address, bool isPrivate) =>
        Assert.Equal(isPrivate, PublicAddresses.IsPrivate(IPAddress.Parse(address)));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task The_guard_refuses_to_connect_to_a_local_address(string host)
    {
        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = PublicAddresses.ConnectAsync, UseProxy = false });
        var port = ((IPEndPoint)_local.LocalEndpoint).Port;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://{host}:{port}/"));
        Assert.Contains(PublicAddresses.Refused, ex.ToString());
        Assert.Equal(0, _connections);
    }

    [Fact]
    public async Task Detection_through_the_api_never_connects_to_a_local_page_but_a_config_source_may()
    {
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
        });
        var detector = app.Services.GetRequiredService<SourceTypeDetector>();

        // Asked for through the API: the registered client refuses, so not one connection is made.
        var refused = await detector.DetectAsync(LocalUrl, CancellationToken.None, publicOnly: true);
        Assert.False(refused.Success);
        Assert.Equal(0, _connections);

        // An "auto" source an admin put in the config may be internal, so the normal client still reaches it.
        var allowed = await detector.DetectAsync(LocalUrl, CancellationToken.None);
        Assert.Equal(SourceTypes.Statuspage, allowed.Type);
        Assert.True(_connections > 0);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _local.Stop();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
