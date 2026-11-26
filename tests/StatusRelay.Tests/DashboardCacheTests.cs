using StatusRelay.Web;
using Xunit;

namespace StatusRelay.Tests;

public sealed class DashboardCacheTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 14, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private int _builds;
    private object Build() => ++_builds;

    [Fact]
    public void Viewers_share_one_answer_until_something_changes()
    {
        var cache = new DashboardCache(_clock);
        var options = new object();

        Assert.Equal(1, cache.Get(7, options, Build));
        Assert.Equal(1, cache.Get(7, options, Build));

        Assert.Equal(2, cache.Get(8, options, Build));           // this copy wrote to the store
        var reloaded = new object();
        Assert.Equal(3, cache.Get(8, reloaded, Build));          // the settings were reloaded

        _clock.Now += DashboardCache.MaxAge - TimeSpan.FromMilliseconds(1);
        Assert.Equal(3, cache.Get(8, reloaded, Build));
        _clock.Now += TimeSpan.FromMilliseconds(1);              // another copy may have written
        Assert.Equal(4, cache.Get(8, reloaded, Build));
    }

    [Fact]
    public void A_store_that_cannot_count_its_writes_is_always_reread()
    {
        var cache = new DashboardCache(_clock);
        var options = new object();
        cache.Get(-1, options, Build);
        cache.Get(-1, options, Build);
        Assert.Equal(2, _builds);
    }
}
