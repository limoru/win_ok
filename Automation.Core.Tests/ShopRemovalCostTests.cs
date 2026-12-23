using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// The shop's card-removal price rises by 40 per removal inside a run (80, 120, 160, ...).
/// OCR misses that number occasionally, which used to abandon every removal in the visit, so the
/// shop now estimates it — from the last price actually read from the game when available,
/// otherwise from the run's removal count.
/// </summary>
public sealed class ShopRemovalCostTests
{
    [Theory]
    [InlineData(0, 0, 80)]     // first removal
    [InlineData(1, 0, 120)]    // second removal
    [InlineData(2, 0, 160)]    // third removal
    [InlineData(4, 0, 240)]    // fifth removal (the shop limit)
    public void EstimatesFromRemovalCountWithoutHistory(int removedInShop, int lastCost, int expected)
    {
        Assert.Equal(
            expected,
            ChaosModeTask.EstimateShopRemovalCost(removedInShop, lastCost));
    }

    [Theory]
    [InlineData(0, 80, 120)]
    [InlineData(1, 120, 160)]
    [InlineData(3, 200, 240)]
    public void PrefersExtrapolatingFromTheLastPriceActuallyRead(int removedInShop, int lastCost, int expected)
    {
        // The observed price is ground truth, so it wins over the count-based guess.
        Assert.Equal(
            expected,
            ChaosModeTask.EstimateShopRemovalCost(removedInShop, lastCost));
    }

    [Theory]
    [InlineData("80", 80)]
    [InlineData(" 120 ", 120)]
    [InlineData("1 6 0", 160)]
    [InlineData("80信用点", 80)]
    public void ParsesCostText(string text, int expected)
    {
        Assert.Equal(expected, ChaosModeTask.ParseRemovalCost(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("免费")]
    [InlineData("9")]        // single digit is more likely a misread than a real price
    [InlineData("12345")]    // too long to be a removal price
    public void RejectsUnreadableCostText(string? text)
    {
        Assert.Null(ChaosModeTask.ParseRemovalCost(text));
    }
}
