using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// OCR merges counted badges and separators into labels ("获得" + "3" → "获得3", "结算 ×2").
/// Exact label matching must tolerate that, without letting genuinely different labels collapse
/// into each other ("闪光" vs "重新闪光", "第1层" vs "第2层").
/// </summary>
public sealed class LabelMatchTests
{
    [Theory]
    [InlineData("获得3", "获得")]
    [InlineData("获得 3", "获得")]
    [InlineData("获得３", "获得")]
    [InlineData("结算12", "结算")]
    [InlineData("跳过2", "跳过")]
    [InlineData("移除 1", "移除")]
    [InlineData("获得", "获得")]
    public void ToleratesTrailingCountOnObservedLabel(string observed, string expected)
    {
        Assert.True(ChaosModeTask.CleanMatch(observed, expected));
    }

    [Theory]
    [InlineData("重新闪光", "闪光")]
    [InlineData("第2层", "第1层")]
    [InlineData("获得卡牌3", "获得")]
    [InlineData("前往卡厄思核心", "卡厄思")]
    [InlineData("故事模式", "故事")]
    public void DoesNotCollapseDifferentLabels(string observed, string expected)
    {
        Assert.False(ChaosModeTask.CleanMatch(observed, expected));
    }

    [Fact]
    public void ExpectedLabelEndingWithDigitIsNeverTrimmed()
    {
        // "第1层" must not match "第1层3" by trimming when the expectation carries a digit:
        // the guard here is that the expected text ends with a digit, so no trimming happens.
        Assert.False(ChaosModeTask.CleanMatch("第1层3", "第1"));
        Assert.True(ChaosModeTask.CleanMatch("第1层", "第1层"));
    }

    [Theory]
    [InlineData("", "获得")]
    [InlineData("获得", "")]
    [InlineData("   ", "获得")]
    public void EmptyInputsNeverMatch(string observed, string expected)
    {
        Assert.False(ChaosModeTask.CleanMatch(observed, expected));
    }
}
