using System.Runtime.InteropServices;
using Automation.Core.Frames;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;
using OpenCvSharp;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 特殊标记（Python handle_special_marker_event）用真实模板走一遍共用模板匹配器的整屏路径：
/// 整屏、阈值 0.7。批次 D 把匹配器精修阶段改成每个候选一次 MatchTemplate（原来 25 次），
/// 这里钉住结果：粘贴的图标在原位置被找到，真实截图里没有误命中（Python 实测其他位置最高 0.56）。
/// </summary>
[Trait("Category", TestCategories.Slow)]
public sealed class ChaosSpecialMarkerMatcherTests
{
    [Theory]
    [InlineData("special_marker", 0.15, 0.85)]
    [InlineData("special_marker", 0.575, 0.527)]
    [InlineData("special_marker_2", 0.724, 0.566)]
    [InlineData("special_marker_2", 0.02, 0.03)]
    public void FullScreenSearchFindsAPastedMarkerAtItsExactPosition(string feature, double centerX, double centerY)
    {
        var catalog = FeatureTemplateCatalog.Load(ChaosFeatureAssets.GetDefaultPath());
        var template = Assert.Single(catalog.GetTemplates(feature));
        var width = template.SourceImageWidth > 0 ? template.SourceImageWidth : 1600;
        var height = template.SourceImageHeight > 0 ? template.SourceImageHeight : 900;
        var frame = CreateBackground(width, height);
        var x = Math.Clamp((int)Math.Round((centerX * width) - (template.Image.Width / 2d)), 0, width - template.Image.Width);
        var y = Math.Clamp((int)Math.Round((centerY * height) - (template.Image.Height / 2d)), 0, height - template.Image.Height);
        Paste(frame, template.Image, x, y);

        var hits = new TemplateFeatureMatcher(catalog)
            .Find(frame, feature, FeatureSearchRegion.FullScreen, ChaosModeTask.SpecialMarkerThreshold);

        var best = hits.OrderByDescending(hit => hit.Confidence).First();
        Assert.Equal((x, y), (best.X, best.Y));
        Assert.Equal((template.Image.Width, template.Image.Height), (best.Width, best.Height));
        Assert.True(best.Confidence > 0.99, $"confidence={best.Confidence:0.0000}");
    }

    [Theory]
    [InlineData("flash-effect-selection.png")]
    [InlineData("remove-card-selection-after-card-selected.png")]
    [InlineData("main-member-flash-confirm-inactive.png")]
    public void RealScreensWithoutAMarkerHaveNoHitAtTheLooserThreshold(string screenshot)
    {
        var catalog = FeatureTemplateCatalog.Load(ChaosFeatureAssets.GetDefaultPath());
        var matcher = new TemplateFeatureMatcher(catalog);
        var frame = LoadBgraFrame(Path.Combine(AppContext.BaseDirectory, "TestAssets", "FrameBus", screenshot));

        foreach (var feature in new[] { "special_marker", "special_marker_2" })
        {
            Assert.Empty(matcher.Find(frame, feature, FeatureSearchRegion.FullScreen, ChaosModeTask.SpecialMarkerThreshold));
        }
    }

    /// <summary>平滑渐变加确定性噪声：没有零方差区域，也不会和图标相关。</summary>
    private static BgraFrame CreateBackground(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        uint seed = 12345;
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                seed = (seed * 1103515245) + 12345;
                var noise = (int)((seed >> 16) & 0x1F);
                var offset = ((row * width) + column) * 4;
                pixels[offset] = (byte)((column * 160 / width) + noise);
                pixels[offset + 1] = (byte)((row * 160 / height) + noise);
                pixels[offset + 2] = (byte)(60 + noise);
                pixels[offset + 3] = 255;
            }
        }

        return new BgraFrame(width, height, pixels);
    }

    private static void Paste(BgraFrame target, BgraFrame image, int x, int y)
    {
        for (var row = 0; row < image.Height; row++)
        {
            Buffer.BlockCopy(
                image.Pixels,
                row * image.Stride,
                target.Pixels,
                ((y + row) * target.Stride) + (x * 4),
                image.Width * 4);
        }
    }

    private static BgraFrame LoadBgraFrame(string path)
    {
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty());
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }
}
