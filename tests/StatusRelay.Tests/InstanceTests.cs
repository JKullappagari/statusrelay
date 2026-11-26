using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusRelay.Core;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

public sealed class InstanceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Stands in for the database's clock with the test's, so time can be moved on.</summary>
    private sealed class ClockedLeases(ILeaseStore inner, TimeProvider clock) : ILeaseStore
    {
        public Task<bool> TryHoldLeaseAsync(string holder, TimeSpan duration, CancellationToken ct, DateTimeOffset? at = null) =>
            inner.TryHoldLeaseAsync(holder, duration, ct, at ?? clock.GetUtcNow());
    }

    [Fact]
    public async Task A_second_copy_waits_on_standby_and_takes_over_when_the_first_stops()
    {
        var sqlite = new SqliteStatusStore(Options.Create(new StatusRelayOptions()), new DataFolder(_folder), NullLogger<SqliteStatusStore>.Instance);
        await sqlite.InitializeAsync(CancellationToken.None);
        var clock = new Clock();
        var store = new ClockedLeases(sqlite, clock);
        var first = new InstanceLease(store, clock, NullLogger<InstanceLease>.Instance);
        var second = new InstanceLease(store, clock, NullLogger<InstanceLease>.Instance);

        Assert.True(await first.HoldAsync(CancellationToken.None));
        Assert.False(await second.HoldAsync(CancellationToken.None));

        // The first keeps renewing while it runs.
        clock.Now += TimeSpan.FromSeconds(20);
        Assert.True(await first.HoldAsync(CancellationToken.None));
        Assert.False(await second.HoldAsync(CancellationToken.None));

        // It stops renewing; once its lease runs out, the second takes over.
        clock.Now += InstanceLease.Duration + TimeSpan.FromSeconds(1);
        Assert.True(await second.HoldAsync(CancellationToken.None));
        Assert.True(second.IsActive);
        Assert.False(await first.HoldAsync(CancellationToken.None));
        Assert.False(first.IsActive);
    }

    [Fact]
    public void Provider_responses_are_limited_in_size()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["StatusRelay:DataPath"] = _folder, ["StatusRelay:MaxResponseMegabytes"] = "5" })
            .Build();
        var services = new ServiceCollection().AddLogging();
        services.AddStatusRelay(configuration, _folder);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        Assert.Equal(5L * 1024 * 1024, factory.CreateClient(AdapterSupport.HttpClientName).MaxResponseContentBufferSize);
        Assert.Equal(5L * 1024 * 1024, factory.CreateClient(HttpProbeAdapter.HttpClientName).MaxResponseContentBufferSize);
        Assert.Equal(32L * 1024 * 1024, new StatusRelayOptions().MaxResponseMegabytes * 1024L * 1024);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
