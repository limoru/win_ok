using Automation.Core.Arbitration;
using Automation.Core.Vision;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// PageFingerprint deliberately identifies a *page*, not a page state: it keeps letters and
/// coarse position buckets but collapses every digit into a single '#'. That makes it stable
/// against pixel-level motion (breathing animations, particle effects, cursor blinking) — and
/// equally blind to counter changes, which must therefore never be used as a dedupe key for
/// flows that advance on numbers.
/// </summary>
public sealed class PageFingerprintTests
{
    private static OcrFrameResult Ocr(params string[] texts)
        => new(
            string.Join(' ', texts),
            0.95,
            texts.Select((text, index) =>
                new OcrTextLine(
                    text,
                    0.95,
                    new OcrTextRegion(200 + (index * 50), 500 + (index * 40), 120, 30)))
                .ToArray());

    [Fact]
    public void SanityCheck_RealTextChangesProduceDifferentFingerprints()
    {
        var first = PageFingerprint.FromOcr(Ocr("重新搜索", "记忆残片"), 1600, 900);
        var second = PageFingerprint.FromOcr(Ocr("重新搜索", "装备"), 1600, 900);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void DifferentDigitValuesProduceTheSameFingerprint()
    {
        // "3/4" vs "2/4" — the counter changed, the page did not.
        var before = PageFingerprint.FromOcr(Ocr("重新搜索", "3/4"), 1600, 900);
        var after = PageFingerprint.FromOcr(Ocr("重新搜索", "2/4"), 1600, 900);

        Assert.Equal(before, after);
    }

    [Fact]
    public void DifferentPricesProduceTheSameFingerprint()
    {
        var cheap = PageFingerprint.FromOcr(Ocr("符文代码", "35"), 1600, 900);
        var expensive = PageFingerprint.FromOcr(Ocr("符文代码", "96"), 1600, 900);

        Assert.Equal(cheap, expensive);
    }

    [Fact]
    public void SmallTextMotionKeepsTheFingerprint()
    {
        // Breathing / idle animation nudges boxes a few pixels; the 10x10 bucketing must absorb it.
        var steady = new OcrFrameResult(
            "开始战斗",
            0.95,
            [new OcrTextLine("开始战斗", 0.95, new OcrTextRegion(700, 500, 200, 40))]);
        var nudged = new OcrFrameResult(
            "开始战斗",
            0.95,
            [new OcrTextLine("开始战斗", 0.95, new OcrTextRegion(706, 505, 200, 40))]);

        Assert.Equal(
            PageFingerprint.FromOcr(steady, 1600, 900),
            PageFingerprint.FromOcr(nudged, 1600, 900));
    }
}
