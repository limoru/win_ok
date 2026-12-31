using System.Runtime.InteropServices;
using Automation.Core.Frames;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;
using OpenCvSharp;
using Xunit;
using static Automation.Core.Tests.W2Scene;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W2（实机 2026-12-28 23:38）：最终 Boss 战斗结束后的「战斗结束 / 保留材料」战利品页原来没有消费者，
/// 空转 2 分半。页面：左侧「战斗结束」，右侧战利品列表，右下角橙色按钮「保留材料」(0.929, 0.916)。
/// OCR 行取自 a 机 collect 记录帧 #1681（领取前的「获得奖励」页是帧 #1671）。
/// </summary>
public sealed class ChaosBattleEndKeepMaterialTests
{
    private const double ButtonX = 0.929;
    private const double ButtonY = 0.916;

    [Fact]
    public async Task LiveRun2338PageClicksTheKeepMaterialButton()
    {
        var traces = new List<string?>();
        var result = await RunAsync(KeepMaterialPage(), traces: traces);

        var click = Assert.Single(result.Input.Clicks);
        AssertPoint(click, ButtonX, ButtonY);
        Assert.Contains(traces, routeIds => routeIds == ChaosModeTask.BattleEndKeepMaterialRouteId);
        Assert.Contains(result.Logs, log => log.Contains("检测到战斗结束的保留材料页面，点击「保留材料」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TraditionalBattleEndTitleIsAccepted()
    {
        var lines = KeepMaterialPage()
            .Select(line => line.Text switch
            {
                "战斗" => line with { Text = "戰鬥" },
                "结束" => line with { Text = "結束" },
                _ => line
            })
            .ToArray();
        var result = await RunAsync(lines);

        AssertPoint(Assert.Single(result.Input.Clicks), ButtonX, ButtonY);
    }

    [Fact]
    public async Task TheKeepMaterialButtonIsRequired()
    {
        var traces = new List<string?>();
        var result = await RunAsync(
            KeepMaterialPage().Where(line => line.Text != "保留材料").ToArray(),
            traces: traces);

        Assert.Empty(result.Input.Clicks);
        Assert.DoesNotContain(traces, routeIds => routeIds == ChaosModeTask.BattleEndKeepMaterialRouteId);
    }

    [Fact]
    public async Task LiveRun2313MissedTitleStillClicksWhenTheLootListIsRead()
    {
        // 实机 2026-12-29 23:13：OCR 没认出左侧「战斗结束」，只有右侧「朱牌复制」（卡牌复制）和右下「保留材料」。
        var lines = KeepMaterialPage()
            .Where(line => line.Text is not ("战斗" or "结束"))
            .Select(line => line.Text == "卡牌复制" ? line with { Text = "朱牌复制" } : line)
            .ToArray();
        var result = await RunAsync(lines);

        AssertPoint(Assert.Single(result.Input.Clicks), ButtonX, ButtonY);
    }

    [Fact]
    public async Task WithoutTitleAndLootListTheButtonAloneIsNotEnough()
    {
        var traces = new List<string?>();
        var lines = KeepMaterialPage()
            .Where(line => line.Text is not ("战斗" or "结束"))
            .Where(line => line.Text == "保留材料" || line.Region.X < 0.80 * 1600)
            .ToArray();
        var result = await RunAsync(lines, traces: traces);

        Assert.Empty(result.Input.Clicks);
        Assert.DoesNotContain(traces, routeIds => routeIds == ChaosModeTask.BattleEndKeepMaterialRouteId);
    }

    [Fact]
    public async Task KeepMaterialTextOutsideTheButtonCornerIsIgnored()
    {
        // 「保留材料」必须在右下角按钮区域里；页面中间的同名文字不算。
        var lines = KeepMaterialPage()
            .Where(line => line.Text != "保留材料")
            .Append(LineAt("保留材料", 0.50, 0.50, 120, 40))
            .ToArray();
        var result = await RunAsync(lines);

        Assert.Empty(result.Input.Clicks);
    }

    [Fact]
    public async Task ChooseKeepMaterialTitlePageStaysWithTheExistingRoute()
    {
        // 下一页「选择保留材料 (0/2)」由原来的 keep-material-event 处理，新路由不认它。
        var traces = new List<string?>();
        var lines = KeepMaterialPage()
            .Append(LineBox("选择保留材料 (0/2)", 0.3963, 0.1044, 0.1956, 0.0489))
            .ToArray();
        await RunAsync(lines, traces: traces);

        Assert.DoesNotContain(traces, routeIds => routeIds == ChaosModeTask.BattleEndKeepMaterialRouteId);
    }

    [Fact]
    public async Task LootRouteGroupLetsTheKeepMaterialPageThrough()
    {
        // 「获得奖励」页领取时按列表内容（卡牌复制、生命之露）登记 3 帧的路由组；紧接着出现的保留材料页
        // 必须在允许列表里，否则会被「路由组外」挡掉。
        var task = new ChaosModeTask();
        var claim = await RunAsync(ObtainRewardPage(), task);
        AssertPoint(Assert.Single(claim.Input.Clicks), 0.922, 0.917);
        Assert.Contains(task.RunState.RouteGroupAllowedRoutes, route => route == ChaosModeTask.BattleEndKeepMaterialRouteId);

        var keep = await RunAsync(KeepMaterialPage(), task);
        AssertPoint(Assert.Single(keep.Input.Clicks), ButtonX, ButtonY);
        Assert.DoesNotContain(
            keep.Logs,
            log => log.Contains($"路由组外：{ChaosModeTask.BattleEndKeepMaterialRouteId}", StringComparison.Ordinal));
    }

    [Fact]
    public void RouteSitsRightAfterObtainReward()
    {
        var priorities = ChaosModeTask.GetFrameRoutePriorities().ToDictionary(item => item.Id, item => item.Priority);
        Assert.Equal(391, priorities[ChaosModeTask.BattleEndKeepMaterialRouteId]);
        Assert.True(priorities["obtain-reward"] < priorities[ChaosModeTask.BattleEndKeepMaterialRouteId]);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>a 机 collect 帧 #1681 的 OCR（相对框：左、上、宽、高）。</summary>
    internal static OcrTextLine[] KeepMaterialPage() =>
    [
        LineBox("1740/2849", 0.1625, 0.02, 0.0988, 0.0356),
        LineBox("76", 0.5788, 0.0322, 0.0344, 0.0356),
        LineBox("1073", 0.6713, 0.03, 0.0438, 0.0411),
        LineBox("卡牌复制", 0.8631, 0.19, 0.0544, 0.0333),
        LineBox("战斗", 0.0194, 0.4444, 0.025, 0.02),
        LineBox("生命之", 0.86, 0.4211, 0.035, 0.0333),
        LineBox("结束", 0.0194, 0.4678, 0.0238, 0.02),
        LineBox("保留材料", 0.8906, 0.8922, 0.0769, 0.0467)
    ];

    /// <summary>a 机 collect 帧 #1671：同一场景领取前的「获得奖励」页（右下角是「跳过」「获得」）。</summary>
    private static OcrTextLine[] ObtainRewardPage() =>
    [
        LineBox("1740/ 2849", 0.1625, 0.02, 0.0994, 0.0367),
        LineBox("75", 0.59, 0.0367, 0.0181, 0.0256),
        LineBox("1073", 0.6713, 0.03, 0.0438, 0.0411),
        LineBox("卡牌复制", 0.8538, 0.1889, 0.0644, 0.0378),
        LineBox("战斗", 0.0175, 0.4378, 0.0281, 0.0311),
        LineBox("结束", 0.0175, 0.4656, 0.0275, 0.0233),
        LineBox("生命之露", 0.825, 0.4267, 0.0819, 0.0478),
        LineBox("跳过", 0.7175, 0.8911, 0.0444, 0.0467),
        LineBox("获得", 0.8988, 0.89, 0.0463, 0.0533)
    ];

    private sealed record RunResult(W2InputSink Input, IReadOnlyList<string> Logs);

    private static async Task<RunResult> RunAsync(
        OcrTextLine[] lines,
        ChaosModeTask? task = null,
        List<string?>? traces = null)
    {
        task ??= new ChaosModeTask();
        if (traces is not null)
        {
            task.RouteObserver = trace => traces.AddRange(trace.RouteIds);
        }

        var input = new W2InputSink();
        var context = Context(
            new W2FrameSource(UniformFrame()),
            input,
            new W2OcrProvider(Ocr(lines)),
            new W2FeatureMatcher());
        await task.RunOnceAsync(context, CancellationToken.None);
        return new RunResult(input, context.GetRecentLogs());
    }
}

/// <summary>批次 W2：用实机截图（issues/capture-20261228-234109.png）跑真实 OCR + 模板匹配。</summary>
[Trait("Category", TestCategories.Slow)]
public sealed class ChaosBattleEndKeepMaterialScreenshotTests
{
    [Fact]
    public async Task RealScreenshotIsRoutedAndClicksTheOcrCenterOfTheButton()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestAssets", "W2", "battle-end-keep-material.png");
        Assert.True(File.Exists(path), path);
        var frame = LoadBgraFrame(path);
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;
        var recognized = ocr.Recognize(frame);
        var button = Assert.Single(
            recognized.Lines,
            line => line.Text.Contains("保留材料", StringComparison.Ordinal));
        var expectedX = (button.Region.X + (button.Region.Width / 2d)) / frame.Width;
        var expectedY = (button.Region.Y + (button.Region.Height / 2d)) / frame.Height;
        AssertPoint(new Automation.Core.Targeting.RelativePoint(expectedX, expectedY), 0.929, 0.916, 0.01);

        var catalog = FeatureTemplateCatalog.Load(ChaosFeatureAssets.GetDefaultPath());
        var input = new W2InputSink();
        var context = Context(
            new W2FrameSource(frame),
            input,
            new W2OcrProvider(recognized),
            new TemplateFeatureMatcher(catalog));
        await using var task = new ChaosModeTask(useFrameDispatchBus: true, synchronousFrameBus: true);
        string? consumer = null;
        task.RouteObserver = trace => consumer = trace.ConsumerId;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        Assert.Equal(ChaosModeTask.BattleEndKeepMaterialRouteId, consumer);
        var click = Assert.Single(input.Clicks);
        AssertPoint(click, expectedX, expectedY, 0.002);
    }

    private static BgraFrame LoadBgraFrame(string path)
    {
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty());
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        Assert.True(bgra.IsContinuous());
        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }
}
