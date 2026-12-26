using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests.Rendering;

[TestClass]
public sealed class LruStringCacheTests
{
    [TestMethod]
    public void SpanLookupPromotesEntryBeforeEviction()
    {
        var cache = new LruStringCache<int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);

        Assert.IsTrue(cache.TryGet("a".AsSpan(), out int value));
        Assert.AreEqual(1, value);

        cache.Set("c", 3);

        Assert.IsTrue(cache.TryGet("a".AsSpan(), out _));
        Assert.IsFalse(cache.TryGet("b".AsSpan(), out _));
        Assert.IsTrue(cache.TryGet("c".AsSpan(), out _));
    }

    [TestMethod]
    public void UpdatingAnEntryKeepsItsRecencyAndCount()
    {
        var cache = new LruStringCache<int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("a", 3);

        Assert.AreEqual(2, cache.Count);
        Assert.IsTrue(cache.TryGet("a".AsSpan(), out int value));
        Assert.AreEqual(3, value);

        cache.Clear();

        Assert.AreEqual(0, cache.Count);
        Assert.IsFalse(cache.TryGet("a".AsSpan(), out _));
    }
}
