using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// The shop's card-removal price rises by 40 per removal inside a run (80, 120, 160, ...).
/// When OCR misses that number the shop skips the removal like Python does; the estimate (from the
/// last price actually read from the game when available, otherwise from the run's removal count)
/// is only written to the log.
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

    // F1a: the removal cost now follows Python _try_remove_shop_card (utils.py:5378): the text at
    // (0.724, 0.319) must be all digits (str.isdigit). The old lenient ParseRemovalCost is gone.
    [Theory]
    [InlineData("80", 80)]
    [InlineData("120", 120)]
    [InlineData("９", 9)]
    [InlineData("１２０", 120)]
    public void ParsesCostText(string text, int expected)
    {
        Assert.Equal(expected, ChaosShopLogic.ParseAllDigits(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("免费")]
    [InlineData(" 120 ")]
    [InlineData("1 6 0")]
    [InlineData("80信用点")]
    [InlineData("99999999999")]
    public void RejectsUnreadableCostText(string? text)
    {
        Assert.Null(ChaosShopLogic.ParseAllDigits(text));
    }
}
