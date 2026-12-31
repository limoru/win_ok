using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;
using static Automation.Core.Tests.W2Scene;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W2：休息区 / 德朗商店的两处实机卡顿。OCR 行取自 a 机 collect 记录（相对框：左、上、宽、高）。
/// 1. 2026-12-28 23:55:41→42（00:12:31 同样）：点了德朗商店入口，下一帧过渡画面上 rest 谓词没命中、
///    右下角仍是「离开」，leave 路由点下去把商店入口打掉，之后白等 10 秒超时。
/// 2. 2026-12-28 23:56:04→09：商店页点「离开」回到休息页，休息页已经没有可做的事，「离开」却因为和商店页
///    共用动作键 leave，被「重试至少需要 5 帧」挡了 3 帧（约 2.5 秒）。
/// </summary>
public sealed class ChaosShopRestLiveRunTests
{
    private static readonly OcrTextLine RestLeave = LineBox("离开", 0.9206, 0.9044, 0.0419, 0.0456);
    private static readonly FeatureBox RestFeature = Box("rest", 0.27, 0.75, 0.84, 120, 90);

    // ---------------------------------------------------------------- 1. 商店入口不被「离开」打掉

    [Fact]
    public async Task LiveRun2355LeaveIsNotClickedRightAfterTheShopEntrance()
    {
        var task = RestNodeAfterRest();
        var config = Config(("进入商店", true));

        // 帧 #557：休息页，免费休息已用完，node_status['shop']=True → 点德朗商店入口 (0.364, 0.136)。
        var entrance = await RunAsync(task, RestPageBeforeShop(), [RestFeature], config);
        AssertPoint(Assert.Single(entrance.Input.Clicks), 0.364, 0.136);
        Assert.True(task.RunState.AwaitingShopEntry);

        // 帧 #559：过渡画面，只剩 HUD 和右下角「离开」，rest 谓词不命中 → 原来 leave 路由在这里点了「离开」。
        var transition = await RunAsync(task, TransitionFrame(), [], config);
        Assert.Empty(transition.Input.Clicks);
        Assert.DoesNotContain(transition.Logs, log => log.Contains("检测到离开按钮", StringComparison.Ordinal));
        Assert.True(task.RunState.AwaitingShopEntry);
    }

    [Fact]
    public async Task LeaveIsClickedOnTheSameFrameWhenNoShopEntryIsPending()
    {
        var result = await RunAsync(new ChaosModeTask(), TransitionFrame(), [], Config());

        AssertPoint(Assert.Single(result.Input.Clicks), 0.9416, 0.9272);
        Assert.Contains(result.Logs, log => log.Contains("检测到离开按钮", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LeaveIsAvailableAgainOnceTheShopEntryTimesOut()
    {
        var task = new ChaosModeTask();
        task.RunState.BeginShopEntryTransition(DateTimeOffset.Now - TimeSpan.FromSeconds(11));

        var result = await RunAsync(task, TransitionFrame(), [], Config());

        Assert.Single(result.Input.Clicks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseButtonWaitsForThePendingShopEntryToo(bool shopEntryPending)
    {
        var task = new ChaosModeTask();
        if (shopEntryPending)
        {
            task.RunState.BeginShopEntryTransition(DateTimeOffset.Now);
        }

        var result = await RunAsync(task, [LineAt("关闭", 0.512, 0.929, 80, 34)], [], Config());

        Assert.Equal(shopEntryPending ? 0 : 1, result.Input.Clicks.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveRun2308CampDispatchSupportWaitsForThePendingShopEntry(bool shopEntryPending)
    {
        // 实机 2026-12-29 23:08:23：点商店入口后的下一帧 rest 谓词没命中，camp-dispatch-support 点了「派遣支援」。
        var task = new ChaosModeTask();
        if (shopEntryPending)
        {
            task.RunState.BeginShopEntryTransition(DateTimeOffset.Now);
        }

        var lines = TransitionFrame()
            .Where(line => line.Text != "离开")
            .Append(LineAt("派遣支援", 0.923, 0.927, 110, 40))
            .ToArray();
        var result = await RunAsync(task, lines, [], Config());

        Assert.Equal(shopEntryPending ? 0 : 1, result.Input.Clicks.Count);
    }

    // ---------------------------------------------------------------- 2. 休息页没事可做直接点离开

    [Fact]
    public async Task LiveRun2356RestPageWithNothingLeftClicksLeaveWithoutWaitingFiveFrames()
    {
        var task = RestNodeAfterRest();
        var config = Config(("进入商店", true));

        // 商店页（帧 #582）：没有可执行操作（本次商店流程结束）→ 点商店页右下角「离开」(0.953, 0.933)。
        var shop = await RunAsync(task, ShopPageWithNothingToDo(), [], config);
        AssertPoint(Assert.Single(shop.Input.Clicks), 0.9525, 0.9328);
        Assert.False(task.RunState.Shop);

        // 商店页还在（离开还没生效）：照旧等页面变化，不重复点。
        var shopAgain = await RunAsync(task, ShopPageWithNothingToDo(), [], config);
        Assert.Empty(shopAgain.Input.Clicks);

        // 帧 #585：回到休息页，hasRestAction=True、hasFreeRest=False、canRest=False、canMeditate=False、
        // shop=False、latch=True。原来这里打「当前页面动作已经发送…重试至少需要 5 帧」，现在这一帧就点离开。
        var rest = await RunAsync(task, RestPageAfterShop(), [RestFeature], config);
        AssertPoint(Assert.Single(rest.Input.Clicks), 0.9416, 0.9272);
        Assert.Contains(rest.Logs, log => log.Contains("休息页当前没有可执行操作", StringComparison.Ordinal));
        Assert.DoesNotContain(rest.Logs, log => log.Contains("重试至少需要", StringComparison.Ordinal));

        // 休息页还在：同一页上点过之后照旧等页面变化。
        var restAgain = await RunAsync(task, RestPageAfterShop(), [RestFeature], config);
        Assert.Empty(restAgain.Input.Clicks);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>已经免费休息过、本节点要进商店的状态（实机 23:55:40 休息完成后）。</summary>
    private static ChaosModeTask RestNodeAfterRest()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        task.RunState.FlashOrRest = false;
        task.RunState.RestConsumedThisNode = true;
        return task;
    }

    /// <summary>帧 #557：休息页（德朗商店入口、训练、料理制作、冥想 80、离开）。</summary>
    private static OcrTextLine[] RestPageBeforeShop() =>
    [
        LineBox("1596/1596", 0.1669, 0.0244, 0.0919, 0.0267),
        LineBox("31", 0.5881, 0.04, 0.0156, 0.0211),
        LineBox("142", 0.6813, 0.0311, 0.0331, 0.0389),
        LineBox("德朗商店", 0.3256, 0.1133, 0.0769, 0.0444),
        LineBox("训练", 0.8238, 0.17, 0.045, 0.0522),
        LineBox("料理制作", 0.1213, 0.2311, 0.0763, 0.0378),
        LineBox("免费", 0.825, 0.2156, 0.0406, 0.0444),
        LineBox("冥想", 0.8125, 0.56, 0.0425, 0.05),
        LineBox("80", 0.825, 0.6089, 0.0288, 0.04),
        RestLeave
    ];

    /// <summary>帧 #559：点商店入口后的过渡画面。</summary>
    private static OcrTextLine[] TransitionFrame() =>
    [
        LineBox("1596/1596", 0.165, 0.0233, 0.095, 0.0311),
        LineBox("31", 0.5881, 0.04, 0.0163, 0.0211),
        LineBox("142", 0.6813, 0.0311, 0.0331, 0.0389),
        LineBox("D>", 0.8756, 0.0256, 0.0381, 0.0478),
        RestLeave
    ];

    /// <summary>商店页：售罄标记 + 商店页右下角「离开」（帧 #582 的位置），没有可买 / 可刷新的东西。</summary>
    private static OcrTextLine[] ShopPageWithNothingToDo() =>
    [
        LineAt("售", 0.737, 0.292, 60, 25),
        LineBox("离开", 0.93, 0.9089, 0.045, 0.0478)
    ];

    /// <summary>帧 #585：逛完商店回到的休息页（休息「无法使用」）。</summary>
    private static OcrTextLine[] RestPageAfterShop() =>
    [
        LineBox("1596/1596", 0.1669, 0.0244, 0.0919, 0.0267),
        LineBox("31", 0.5875, 0.0367, 0.0175, 0.0278),
        LineBox("142", 0.6813, 0.0311, 0.0331, 0.0389),
        LineBox("德朗商店", 0.3281, 0.11, 0.075, 0.0433),
        LineBox("训练", 0.8256, 0.1667, 0.0431, 0.0467),
        LineBox("料理制作", 0.1225, 0.2256, 0.075, 0.0378),
        LineBox("免费", 0.8244, 0.2089, 0.0425, 0.0467),
        LineBox("冥想", 0.8169, 0.5533, 0.0369, 0.0422),
        LineBox("80", 0.8288, 0.6033, 0.0231, 0.03),
        LineBox("无法使用", 0.3156, 0.7456, 0.0644, 0.0422),
        RestLeave
    ];

    private sealed record RunResult(W2InputSink Input, IReadOnlyList<string> Logs);

    private static async Task<RunResult> RunAsync(
        ChaosModeTask task,
        OcrTextLine[] lines,
        FeatureBox[] features,
        IReadOnlyDictionary<string, object> config)
    {
        var input = new W2InputSink();
        var context = Context(
            new W2FrameSource(UniformFrame()),
            input,
            new W2OcrProvider(Ocr(lines)),
            new W2FeatureMatcher(features),
            config);
        await task.RunOnceAsync(context, CancellationToken.None);
        return new RunResult(input, context.GetRecentLogs());
    }
}
