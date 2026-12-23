using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Shop prices arrive from OCR as merged or noisy strings. The parser must still find
/// the payable price, otherwise every slot reports "price unrecognised" and the shop
/// never buys anything (it refreshes instead).
/// </summary>
public sealed class ChaosShopPriceTests
{
    [Theory]
    [InlineData("96", 96)]
    [InlineData("9 6", 96)]
    [InlineData("¥96", 96)]
    [InlineData("96 ", 96)]
    [InlineData("35 25", 25)]
    [InlineData("3525", 25)]
    [InlineData("96|80", 80)]
    [InlineData("0", 0)]
    public void ParsesNumericPriceVariants(string text, int expected)
    {
        Assert.Equal(expected, ChaosModeTask.ParseDiscountedPrice(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("未识别")]
    [InlineData("免费")]
    public void ReturnsNullWhenNoDigits(string text)
    {
        Assert.Null(ChaosModeTask.ParseDiscountedPrice(text));
    }
}
