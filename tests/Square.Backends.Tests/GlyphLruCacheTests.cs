using Square.Text.Glyph;
using Xunit;

namespace Square.Backends.Tests;

public sealed class GlyphLruCacheTests
{
    [Fact]
    public void BudgetPressureEvictsOnlyTheLeastRecentlyUsedEntries()
    {
        var cache = new GlyphLruCache<int, string>(3, 10);
        cache.Add(1, "frequent", 4);
        cache.Add(2, "old", 6);
        Assert.True(cache.TryGet(1, out _));
        cache.Add(3, "new", 2);
        cache.Add(4, "oversized", 11);
        Assert.False(cache.TryGet(2, out _));
        Assert.False(cache.TryGet(4, out _));
        Assert.True(cache.TryGet(3, out _));
        Assert.True(cache.TryGet(1, out _));

        cache.Add(5, "empty", 0);
        cache.Add(6, "also empty", 0);
        Assert.False(cache.TryGet(3, out _));
        Assert.True(cache.TryGet(1, out _));
        cache.Clear();
        Assert.False(cache.TryGet(1, out _));
        cache.Add(1, "replacement", 10);
        Assert.True(cache.TryGet(1, out var value));
        Assert.Equal("replacement", value);
    }
}
