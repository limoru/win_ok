using System.Runtime.InteropServices;
using Automation.Core.Frames;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using OpenCvSharp;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 模板匹配的提速路径（先取分数图最大值、没有分数达到阈值就直接返回；分数图一次拷出，
/// 不再逐点 At；白色字形掩码改用 OpenCV 整图运算；整屏搜索不再复制整帧）必须与 OpenCV
/// 分数图逐点读出的结果完全一致。这里用 OpenCV 直接算出的分数图逐点核对。
/// </summary>
public sealed class TemplateMatcherScoreMapTests
{
    [Trait("Category", TestCategories.Slow)]
    [Fact]
    public void EveryReturnedScoreIsTheOpenCvScoreAtThatPosition()
    {
        // A periodic pattern correlates at every period, so many positions pass the threshold.
        var source = CreateWaveFrame(240, 160, seed: 31);
        var template = source.Crop(150, 90, 24, 20);
        using var scores = ReferenceScores(source, template);

        var hits = BgraTemplateMatcher.FindMany(
            source,
            template,
            TemplateMatchOptions.SingleScale(0.25, maximumResults: 20));

        Assert.True(hits.Count > 1, $"hits={hits.Count}");
        Assert.Equal((150, 90), (hits[0].X, hits[0].Y));
        foreach (var hit in hits)
        {
            var expected = (double)scores.At<float>(hit.Y, hit.X);
            Assert.Equal(expected, hit.Score);
            Assert.True(hit.Score >= 0.25, $"score={hit.Score}");
            Assert.Equal((24, 20), (hit.Width, hit.Height));
        }
    }

    [Fact]
    public void NoScoreReachingTheThresholdReturnsNothingAndTheMaximumItselfStillCounts()
    {
        // Unrelated noise: the best score is well below 1, so a threshold just above it is valid.
        var source = CreateNoiseFrame(240, 160, seed: 77);
        var template = CreateNoiseFrame(24, 20, seed: 4242);
        using var scores = ReferenceScores(source, template);
        var (maximum, x, y) = MaximumByScan(scores);
        Assert.InRange(maximum, 0.05, 0.9);

        Assert.Empty(BgraTemplateMatcher.FindMany(
            source,
            template,
            TemplateMatchOptions.SingleScale(maximum + 1e-6)));

        // score >= threshold: a threshold equal to the maximum must not be skipped by the
        // early return.
        var best = Assert.Single(BgraTemplateMatcher.FindMany(
            source,
            template,
            TemplateMatchOptions.SingleScale(maximum)));
        Assert.Equal((x, y, maximum), (best.X, best.Y, best.Score));
    }

    [Trait("Category", TestCategories.Slow)]
    [Fact]
    public void WholeFrameRegionMatchesTheSameAsAnExplicitlyCroppedFrame()
    {
        var frame = CreateWaveFrame(320, 200, seed: 9);
        var template = frame.Crop(201, 37, 30, 26);
        var matcher = new TemplateFeatureMatcher(
            FeatureTemplateCatalog.FromTemplates([new FeatureTemplate("probe", template)]));
        var expected = BgraTemplateMatcher.FindMany(
            frame.Crop(0, 0, frame.Width, frame.Height),
            template,
            new TemplateMatchOptions(0.3, 1, 1, 0.05, 50));
        var before = frame.Pixels.ToArray();

        var actual = matcher.Find(frame, "probe", FeatureSearchRegion.FullScreen, 0.3);

        Assert.True(expected.Count > 1, $"hits={expected.Count}");
        Assert.Equal(
            expected.Select(hit => (hit.X, hit.Y, hit.Width, hit.Height, hit.Score)),
            actual.Select(hit => (hit.X, hit.Y, hit.Width, hit.Height, hit.Confidence)));
        Assert.Equal(before, frame.Pixels);
    }

    [Theory]
    [InlineData(186, 186, 186, true)]
    [InlineData(185, 200, 200, false)]
    [InlineData(200, 200, 249, true)]
    [InlineData(200, 200, 250, false)]
    [InlineData(230, 186, 200, true)]
    [InlineData(250, 186, 200, false)]
    [InlineData(255, 185, 255, false)]
    public void WhiteGlyphMaskRequiresMinimumAbove185AndSpreadBelow50(
        byte blue,
        byte green,
        byte red,
        bool white)
    {
        var template = CreateSolidFrame(40, 40, 25, 35, 55);
        DrawGlyph(template, 10, 10, 255, 255, 255);
        var source = CreateSolidFrame(200, 160, 60, 90, 120);
        DrawGlyph(source, 70, 50, blue, green, red);

        var hits = BgraTemplateMatcher.FindManyWhiteGlyph(
            source,
            template,
            TemplateMatchOptions.SingleScale(0.9));

        if (white)
        {
            var best = Assert.Single(hits);
            Assert.Equal((60, 40), (best.X, best.Y));
        }
        else
        {
            Assert.Empty(hits);
        }
    }

    private static Mat ReferenceScores(BgraFrame source, BgraFrame template)
    {
        using var sourceMat = ToBgr(source);
        using var templateMat = ToBgr(template);
        var result = new Mat();
        Cv2.MatchTemplate(sourceMat, templateMat, result, TemplateMatchModes.CCoeffNormed);
        return result;
    }

    private static (double Maximum, int X, int Y) MaximumByScan(Mat scores)
    {
        var rows = scores.Rows;
        var columns = scores.Cols;
        var best = (Maximum: double.NegativeInfinity, X: 0, Y: 0);
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < columns; x++)
            {
                var value = scores.At<float>(y, x);
                if (value > best.Maximum)
                {
                    best = (value, x, y);
                }
            }
        }

        return best;
    }

    private static Mat ToBgr(BgraFrame frame)
    {
        using var bgra = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
        Marshal.Copy(frame.Pixels, 0, bgra.Data, frame.Pixels.Length);
        return bgra.CvtColor(ColorConversionCodes.BGRA2BGR);
    }

    private static BgraFrame CreateNoiseFrame(int width, int height, int seed)
    {
        var pixels = new byte[width * height * 4];
        var state = (uint)seed;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            state = (state * 1664525u) + 1013904223u;
            pixels[offset] = (byte)(state >> 24);
            pixels[offset + 1] = (byte)(state >> 16);
            pixels[offset + 2] = (byte)(state >> 8);
            pixels[offset + 3] = 255;
        }

        return new BgraFrame(width, height, pixels);
    }

    /// <summary>Waves with a 40 x 30 pixel period plus a little noise.</summary>
    private static BgraFrame CreateWaveFrame(int width, int height, int seed)
    {
        var pixels = new byte[width * height * 4];
        var state = (uint)seed;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                state = (state * 1664525u) + 1013904223u;
                var noise = (int)(state >> 27) - 16;
                var wave = (60 * Math.Sin(2 * Math.PI * x / 40)) + (40 * Math.Cos(2 * Math.PI * y / 30));
                var offset = ((y * width) + x) * 4;
                pixels[offset] = (byte)Math.Clamp(128 + (int)wave + noise, 0, 255);
                pixels[offset + 1] = (byte)Math.Clamp(128 - (int)wave + noise, 0, 255);
                pixels[offset + 2] = (byte)Math.Clamp(100 + (int)(wave / 2) - noise, 0, 255);
                pixels[offset + 3] = 255;
            }
        }

        return new BgraFrame(width, height, pixels);
    }

    private static BgraFrame CreateSolidFrame(int width, int height, byte blue, byte green, byte red)
    {
        var pixels = new byte[width * height * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = blue;
            pixels[offset + 1] = green;
            pixels[offset + 2] = red;
            pixels[offset + 3] = 255;
        }

        return new BgraFrame(width, height, pixels);
    }

    /// <summary>A 14x14 square with a notch (156 pixels, about 10% of a 40x40 box).</summary>
    private static void DrawGlyph(BgraFrame frame, int x, int y, byte blue, byte green, byte red)
    {
        for (var row = 2; row < 16; row++)
        {
            for (var column = 2; column < 16; column++)
            {
                if (row < 8 && column > 10)
                {
                    continue;
                }

                var offset = ((y + row) * frame.Stride) + ((x + column) * 4);
                frame.Pixels[offset] = blue;
                frame.Pixels[offset + 1] = green;
                frame.Pixels[offset + 2] = red;
                frame.Pixels[offset + 3] = 255;
            }
        }
    }
}
