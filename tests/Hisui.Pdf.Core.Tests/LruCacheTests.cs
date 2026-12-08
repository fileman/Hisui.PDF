using Hisui.Pdf.Core.Collections;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>The single-page preview cache: paging through a long document used to keep every page shown (about 9 MB
/// each) until the tab closed. It now keeps the most recently used few, never the page on screen.</summary>
public class LruCacheTests
{
    private static LruCache<int, string> Filled(params int[] keys)
    {
        var cache = new LruCache<int, string>();
        foreach (var k in keys) cache[k] = $"v{k}";
        return cache;
    }

    [Fact]
    public void TrimTo_DropsLeastRecentlyUsedFirst()
    {
        var cache = Filled(1, 2, 3, 4, 5);

        var dropped = cache.TrimTo(3);

        Assert.Equal([1, 2], dropped.Select(d => d.Key));
        Assert.Equal([5, 4, 3], cache.Keys);
    }

    [Fact]
    public void TryGetValue_MarksTheEntryAsRecentlyUsed()
    {
        var cache = Filled(1, 2, 3);

        Assert.True(cache.TryGetValue(1, out var value));
        Assert.Equal("v1", value);
        cache.TrimTo(2);

        Assert.True(cache.ContainsKey(1));
        Assert.False(cache.ContainsKey(2));
    }

    [Fact]
    public void Indexer_ReadDoesNotChangeOrder_WriteDoes()
    {
        var cache = Filled(1, 2, 3);

        _ = cache[1];
        Assert.Equal([3, 2, 1], cache.Keys);

        cache[2] = "new";
        Assert.Equal([2, 3, 1], cache.Keys);
        Assert.Equal("new", cache[2]);
        Assert.Equal(3, cache.Count);
    }

    [Fact]
    public void TrimTo_NeverDropsKeptEntries_EvenWhenOldest()
    {
        var cache = Filled(1, 2, 3, 4);

        var dropped = cache.TrimTo(2, (key, _) => key == 1);

        Assert.Equal([2, 3], dropped.Select(d => d.Key));
        Assert.Equal([4, 1], cache.Keys);
    }

    [Fact]
    public void TrimTo_KeepsMoreThanCapacity_WhenTooManyAreKept()
    {
        var cache = Filled(1, 2, 3);

        var dropped = cache.TrimTo(1, (_, _) => true);

        Assert.Empty(dropped);
        Assert.Equal(3, cache.Count);
    }

    [Fact]
    public void RemoveAndClear_ForgetEntries()
    {
        var cache = Filled(1, 2, 3);

        Assert.True(cache.Remove(2));
        Assert.False(cache.Remove(2));
        Assert.Equal([3, 1], cache.Keys);
        Assert.Empty(cache.TrimTo(2));

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Empty(cache.Keys);
        Assert.False(cache.TryGetValue(1, out _));
    }
}
