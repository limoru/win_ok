using System.Runtime.InteropServices;
using System.Text;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Vision.Onnx;
using Kes.Tasks;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W6：动画页面第一道复核的锚点，用真实截图 + 真实 OCR 验证——同一页（另一张同布局的闪光页、
/// 背景和卡面整体变亮的「动画」、休息页场景左右晃 10 px）锚点差异很小，换到别的页面（「点击屏幕可关闭」、
/// 战斗结束、移除卡牌选择页）锚点差异远超阈值 40。设置环境变量 KES_W6_ANCHOR_OUT 时把测得的数写进那个文件。
/// 截图：TestAssets\FrameBus\flash-effect-selection.png（W1 实机）；TestAssets\W6\ 下 4 张取自
/// ok-kes-codex-merged\tests\annotated_templates（4.png / 6.png 闪光效果页、9.png 休息页、14.png 点击屏幕可关闭）。
/// </summary>
[Collection(nameof(W6HeavyTestsCollection))]
[Trait("Category", TestCategories.Slow)]
public sealed class AnimatedClickAnchorScreenshotTests(ITestOutputHelper output)
{
    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");

    private static readonly string[] OtherPages =
    [
        Path.Combine("W6", "close-page-task-complete.png"),
        Path.Combine("W2", "battle-end-keep-material.png"),
        Path.Combine("FrameBus", "remove-card-selection.png")
    ];

    [Fact]
    public void FlashEffectAnchorsIgnoreAnimationAndCatchRealPageChanges()
    {
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;
        var report = new StringBuilder();

        foreach (var (name, sameLayout) in new[]
                 {
                     (Path.Combine("W6", "flash-effect-reflash-paid.png"), Path.Combine("W6", "flash-effect-reflash-free.png")),
                     (Path.Combine("FrameBus", "flash-effect-selection.png"), (string?)null)
                 })
        {
            var decision = Load(name);
            var anchors = ChaosModeTask.FindAnimatedPageAnchors(ocr.Recognize(decision).Lines, decision.Width, decision.Height);
            report.AppendLine($"{name}: anchors = {string.Join(" / ", anchors.Select(anchor => $"{anchor.Text.Trim()}@({anchor.Region.X},{anchor.Region.Y},{anchor.Region.Width}x{anchor.Region.Height})"))}");
            Assert.Contains(anchors, anchor => anchor.Text.Contains("查看原件", StringComparison.Ordinal));
            Assert.True(anchors.Count >= 2, $"{name} 只认出 {anchors.Count} 个锚点");

            // 「动画」：锚点框以外的像素整体变亮 45（卡面特效 + 背后的模糊战斗画面），整屏差异超过原来的阈值 35。
            var animated = BrightenOutside(decision, anchors, 45);
            AssertSamePage(report, $"{name} vs 动画（锚点外 +45）", decision, animated, anchors, expectScreenAbove: 35);

            if (sameLayout is not null)
            {
                // 同一种闪光页的另一张截图：卡面、信用点、右下角按钮都不同，固定界面文字一样。
                AssertSamePage(report, $"{name} vs {sameLayout}", decision, Load(sameLayout), anchors, expectScreenAbove: null);
            }

            foreach (var other in OtherPages)
            {
                AssertChangedPage(report, $"{name} vs {other}", decision, Load(other), anchors);
            }
        }

        Write(report);
    }

    [Fact]
    public void RestPageAnchorIsTheFixedBottomRightButton()
    {
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;
        var report = new StringBuilder();
        var name = Path.Combine("W6", "rest-page.png");
        var decision = Load(name);
        var anchors = ChaosModeTask.FindAnimatedPageAnchors(ocr.Recognize(decision).Lines, decision.Width, decision.Height);
        report.AppendLine($"{name}: anchors = {string.Join(" / ", anchors.Select(anchor => $"{anchor.Text.Trim()}@({anchor.Region.X},{anchor.Region.Y},{anchor.Region.Width}x{anchor.Region.Height})"))}");
        Assert.Contains(anchors, anchor => anchor.Text.Contains("派遣支援", StringComparison.Ordinal));
        Assert.DoesNotContain(anchors, anchor => anchor.Text.Contains("德朗商店", StringComparison.Ordinal));

        // 实机：营地场景（连同「德朗商店」「料理制作」牌子）帧与帧之间左右晃约 10 px，右下角按钮不动。
        var swayed = ShiftSceneKeepingBottomRight(decision, 10);
        AssertSamePage(report, $"{name} vs 场景右移 10 px", decision, swayed, anchors, expectScreenAbove: null);
        foreach (var other in OtherPages)
        {
            AssertChangedPage(report, $"{name} vs {other}", decision, Load(other), anchors);
        }

        Write(report);
    }

    private void AssertSamePage(
        StringBuilder report,
        string label,
        BgraFrame decision,
        BgraFrame fresh,
        IReadOnlyList<Automation.Core.Vision.OcrTextLine> anchors,
        double? expectScreenAbove)
    {
        var screen = ScreenChange(decision, fresh);
        var verdict = ChaosModeTask.JudgeAnimatedClick(decision, fresh, anchors, screen);
        report.AppendLine($"  {label}: {verdict.Describe()}");
        Assert.True(verdict.UsedAnchors, label);
        Assert.False(verdict.Changed, $"{label}: {verdict.Describe()}");
        Assert.True(verdict.Value < 15, $"{label}: {verdict.Describe()}");
        if (expectScreenAbove is { } threshold)
        {
            Assert.True(screen > threshold, $"{label}: 整屏差异 {screen:0.0}");
        }
    }

    private void AssertChangedPage(
        StringBuilder report,
        string label,
        BgraFrame decision,
        BgraFrame fresh,
        IReadOnlyList<Automation.Core.Vision.OcrTextLine> anchors)
    {
        var verdict = ChaosModeTask.JudgeAnimatedClick(decision, fresh, anchors, ScreenChange(decision, fresh));
        report.AppendLine($"  {label}: {verdict.Describe()}");
        Assert.True(verdict.UsedAnchors, label);
        Assert.True(verdict.Changed, $"{label}: {verdict.Describe()}");
    }

    private void Write(StringBuilder report)
    {
        output.WriteLine(report.ToString());
        var path = Environment.GetEnvironmentVariable("KES_W6_ANCHOR_OUT");
        if (!string.IsNullOrWhiteSpace(path))
        {
            File.AppendAllText(path, report.ToString(), new UTF8Encoding(false));
        }
    }

    private static double ScreenChange(BgraFrame before, BgraFrame after)
        => FrameSignature.Compute(before).MeanAbsoluteDifference(FrameSignature.Compute(after));

    private static BgraFrame BrightenOutside(BgraFrame frame, IReadOnlyList<Automation.Core.Vision.OcrTextLine> anchors, int amount)
    {
        var pixels = (byte[])frame.Pixels.Clone();
        for (var y = 0; y < frame.Height; y++)
        {
            for (var x = 0; x < frame.Width; x++)
            {
                if (anchors.Any(anchor => x >= anchor.Region.X - 4 && x < anchor.Region.X + anchor.Region.Width + 4
                                          && y >= anchor.Region.Y - 4 && y < anchor.Region.Y + anchor.Region.Height + 4))
                {
                    continue;
                }

                var offset = ((y * frame.Width) + x) * 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    pixels[offset + channel] = (byte)Math.Min(255, pixels[offset + channel] + amount);
                }
            }
        }

        return new BgraFrame(frame.Width, frame.Height, pixels);
    }

    /// <summary>整幅画面右移 <paramref name="pixels"/> 像素（左边补原来第一列），右下角 x ≥ 0.8、y ≥ 0.85 的界面层不动。</summary>
    private static BgraFrame ShiftSceneKeepingBottomRight(BgraFrame frame, int pixels)
    {
        var shifted = (byte[])frame.Pixels.Clone();
        var fixedLeft = (int)(frame.Width * 0.8);
        var fixedTop = (int)(frame.Height * 0.85);
        for (var y = 0; y < frame.Height; y++)
        {
            for (var x = 0; x < frame.Width; x++)
            {
                if (x >= fixedLeft && y >= fixedTop)
                {
                    continue;
                }

                var source = ((y * frame.Width) + Math.Max(0, x - pixels)) * 4;
                var target = ((y * frame.Width) + x) * 4;
                Buffer.BlockCopy(frame.Pixels, source, shifted, target, 4);
            }
        }

        return new BgraFrame(frame.Width, frame.Height, shifted);
    }

    private static BgraFrame Load(string relative)
    {
        var path = Path.Combine(Assets, relative);
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty(), path);
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        Assert.True(bgra.IsContinuous());
        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }
}

/// <summary>
/// 批次 W6 里吃 CPU 的测试（真实 OCR、整帧缩小 + PNG 编码）：不和其他测试并行跑，
/// 免得拖慢那些对帧龄 / 计时敏感的实机截图测试。
/// </summary>
[CollectionDefinition(nameof(W6HeavyTestsCollection), DisableParallelization = true)]
public sealed class W6HeavyTestsCollection;
