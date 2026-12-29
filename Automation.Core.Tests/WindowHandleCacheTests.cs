using Automation.Core.Diagnostics;
using Automation.Core.Targeting;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>会话里复用已找到的窗口句柄（实机每次点击 / 抓帧重新找窗口固定多出约 800 ms）。</summary>
public sealed class WindowHandleCacheTests
{
    [Fact]
    public void EmptyCacheHasNoHandle()
    {
        var cache = new WindowHandleCache(_ => true, _ => 42);
        Assert.False(cache.TryGet(out var handle));
        Assert.Equal(0, handle);
    }

    [Fact]
    public void RememberedHandleIsReusedWhileTheWindowLivesInTheSameProcess()
    {
        var cache = new WindowHandleCache(_ => true, _ => 42);
        cache.Remember(1001);
        Assert.True(cache.TryGet(out var first));
        Assert.True(cache.TryGet(out var second));
        Assert.Equal(1001, first);
        Assert.Equal(1001, second);
    }

    [Fact]
    public void AClosedWindowDropsTheCacheForGood()
    {
        var usable = true;
        var cache = new WindowHandleCache(_ => usable, _ => 42);
        cache.Remember(1001);
        usable = false;
        Assert.False(cache.TryGet(out _));
        usable = true;
        Assert.False(cache.TryGet(out _));
    }

    [Fact]
    public void AHandleNowOwnedByAnotherProcessIsNotReused()
    {
        uint processId = 42;
        var cache = new WindowHandleCache(_ => true, _ => processId);
        cache.Remember(1001);
        processId = 43;
        Assert.False(cache.TryGet(out _));
    }

    [Fact]
    public void AHandleWithoutAProcessIdIsNotCached()
    {
        var cache = new WindowHandleCache(_ => true, _ => 0);
        cache.Remember(1001);
        Assert.False(cache.TryGet(out _));
        cache.Remember(0);
        Assert.False(cache.TryGet(out _));
    }

    [Fact]
    public void ClearForgetsTheHandle()
    {
        var cache = new WindowHandleCache(_ => true, _ => 42);
        cache.Remember(1001);
        cache.Clear();
        Assert.False(cache.TryGet(out _));
    }

    [Fact]
    public void ACachedLookupIsShownAsCachedInTheClickLog()
    {
        var cached = new WindowResolveStats(0.01, false, 0, 0, 0, 0, 0, 0, true, CachedHandle: true);
        Assert.Equal("(cached)", InputTimingFormat.FormatResolve(cached));
    }
}
