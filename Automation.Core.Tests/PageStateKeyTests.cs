using Automation.Core.Arbitration;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Dedupe key for repeated per-frame work. It must ignore pixel-level motion (breathing
/// animations, particles, cursor blinking) but must NOT ignore counter changes, otherwise
/// flows that advance on numbers (memory refresh "3/4" -> "2/4", prices, credit) would be
/// treated as "same page, nothing to do" and stall.
/// </summary>
public sealed class PageStateKeyTests
{
    private static OcrFrameResult Ocr(params (string Text, int X, int Y)[] lines)
        => new(
            string.Join(' ', lines.Select(line => line.Text)),
            0.95,
            lines.Select(line => new OcrTextLine(
                    line.Text,
                    0.95,
                    new OcrTextRegion(line.X, line.Y, 120, 30)))
                .ToArray());

    [Fact]
    public void CounterChangeProducesADifferentKey()
    {
        var before = PageStateKey.FromOcr(Ocr(("重新搜索", 300, 700), ("3/4", 500, 700)), 1600, 900);
        var after = PageStateKey.FromOcr(Ocr(("重新搜索", 300, 700), ("2/4", 500, 700)), 1600, 900);

        Assert.NotEqual(before, after);
    }

    [Fact]
    public void PriceChangeProducesADifferentKey()
    {
        var cheap = PageStateKey.FromOcr(Ocr(("符文代码", 300, 700), ("35", 500, 700)), 1600, 900);
        var expensive = PageStateKey.FromOcr(Ocr(("符文代码", 300, 700), ("96", 500, 700)), 1600, 900);

        Assert.NotEqual(cheap, expensive);
    }

    [Fact]
    public void SmallMotionProducesTheSameKey()
    {
        // Breathing / idle animation moves pixels; the OCR text and its coarse bucket stay put.
        var steady = PageStateKey.FromOcr(Ocr(("开始战斗", 700, 500)), 1600, 900);
        var nudged = PageStateKey.FromOcr(Ocr(("开始战斗", 706, 505)), 1600, 900);

        Assert.Equal(steady, nudged);
    }

    [Fact]
    public void PunctuationAndSpacingAreIgnored()
    {
        var plain = PageStateKey.FromOcr(Ocr(("记忆 残片", 300, 200)), 1600, 900);
        var spaced = PageStateKey.FromOcr(Ocr(("记忆·残片", 300, 200)), 1600, 900);

        Assert.Equal(plain, spaced);
    }

    [Fact]
    public void PageFingerprintStillCollapsesDigitsWhileStateKeyDoesNot()
    {
        var first = Ocr(("重新搜索", 300, 700), ("3/4", 500, 700));
        var second = Ocr(("重新搜索", 300, 700), ("2/4", 500, 700));

        // Page identity ignores the count (same page)...
        Assert.Equal(
            PageFingerprint.FromOcr(first, 1600, 900),
            PageFingerprint.FromOcr(second, 1600, 900));

        // ...while the state key does not (different page state).
        Assert.NotEqual(
            PageStateKey.FromOcr(first, 1600, 900),
            PageStateKey.FromOcr(second, 1600, 900));
    }

    [Fact]
    public void ObservationCarriesTheStateKey()
    {
        var observation = PageObservation.FromOcr(
            "session",
            1,
            1600,
            900,
            Ocr(("事件任务", 300, 100), ("3", 500, 700)));

        Assert.False(observation.StateKey.IsEmpty);
    }

    [Fact]
    public void ShouldLogStateOnlyReportsChanges()
    {
        var state = new ChaosRunState();

        Assert.True(state.ShouldLogState("event-options", "A"));
        Assert.False(state.ShouldLogState("event-options", "A"));
        Assert.True(state.ShouldLogState("event-options", "B"));
        Assert.True(state.ShouldLogState("shop-prices", "A"));
        Assert.True(state.ShouldLogState("event-options", string.Empty));
    }

    [Fact]
    public void ResetLogStateForcesTheNextLog()
    {
        var state = new ChaosRunState();
        Assert.True(state.ShouldLogState("event-options", "A"));
        Assert.False(state.ShouldLogState("event-options", "A"));

        state.ResetLogState("event-options");

        Assert.True(state.ShouldLogState("event-options", "A"));
    }
}
