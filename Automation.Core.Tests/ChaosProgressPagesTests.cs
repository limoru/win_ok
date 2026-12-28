using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 A：Python #1 handle_keyword_pause、#2 handle_auto_stop、#5 log_credit、#6 log_node_status、
/// #7 handle_stuck_log、#37 handle_data_collected、#64 handle_season_chaos_initial_page、
/// #65 handle_zero_system_initial_page、#66 handle_disable_adaptation_distortion、
/// #70 handle_trauma_center，以及共用规则 r.status-reset。测试按流程图判断节点逐条覆盖。
/// </summary>
public sealed class ChaosProgressPagesTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    private static readonly RelativePoint EnterPoint = new(0.830, 0.930);

    // ------------------------- #1 handle_keyword_pause -------------------------

    [Fact]
    public void KeywordPauseConfigSplitsOnEverySeparatorAndDropsBlankParts()
    {
        var keywords = ChaosModeTask.ParsePauseKeywords(" 暂停词 ,观测，抽卡;  ；结束； ");

        Assert.Equal(new[] { "暂停词", "观测", "抽卡", "结束" }, keywords.Select(keyword => keyword.Configured));
        Assert.Empty(ChaosModeTask.ParsePauseKeywords("  "));
        Assert.Empty(ChaosModeTask.ParsePauseKeywords(" ,，;；"));
    }

    [Fact]
    public async Task KeywordPausePausesWhenOneOcrBoxContainsAKeywordAndEndsTheFrame()
    {
        var input = new RecordingInputSink();
        var pause = new RecordingPauseSink();
        var context = CreateContext(
            CreateOcr(LineAt("请手动处理观测结果", 0.500, 0.500, width: 400), EnterLine()),
            input,
            new Dictionary<string, object> { ["关键词暂停"] = "不相关，观测" },
            pause: pause);
        var task = new ChaosModeTask();

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var request = Assert.Single(pause.Requests);
        Assert.Contains("观测", request, StringComparison.Ordinal);
        Assert.Empty(input.Clicks);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("命中暂停关键词「观测」，OCR文本「请手动处理观测结果」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeywordPauseNeedsTheWholeKeywordInsideOneBox()
    {
        var input = new RecordingInputSink();
        var pause = new RecordingPauseSink();
        var context = CreateContext(
            CreateOcr(LineAt("观测", 0.400, 0.500), LineAt("结果", 0.600, 0.500), EnterLine()),
            input,
            new Dictionary<string, object> { ["关键词暂停"] = "观测结果" },
            pause: pause);

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(pause.Requests);
        AssertSingleClickAt(input, EnterPoint);
    }

    [Fact]
    public async Task KeywordPauseIsOffWhenNoKeywordIsConfigured()
    {
        var input = new RecordingInputSink();
        var pause = new RecordingPauseSink();
        var context = CreateContext(
            CreateOcr(LineAt("观测", 0.400, 0.500), EnterLine()),
            input,
            new Dictionary<string, object> { ["关键词暂停"] = "" },
            pause: pause);

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(pause.Requests);
        AssertSingleClickAt(input, EnterPoint);
    }

    [Fact]
    public async Task KeywordPauseMatchesATraditionalKeywordOnSimplifiedText()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var pause = new RecordingPauseSink();
        var context = CreateContext(
            CreateOcr(LineAt("再次观测", 0.500, 0.500)),
            new RecordingInputSink(),
            new Dictionary<string, object> { ["关键词暂停"] = "觀測" },
            pause: pause);

        Assert.True(await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None));

        Assert.Single(pause.Requests);
    }

    [Fact]
    public async Task KeywordPauseWithoutAPauseReceiverDoesNotSwallowTheFrame()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            CreateOcr(LineAt("观测", 0.400, 0.500), EnterLine()),
            input,
            new Dictionary<string, object> { ["关键词暂停"] = "观测" });

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        AssertSingleClickAt(input, EnterPoint);
    }

    // ------------------------- #2 handle_auto_stop -------------------------

    [Fact]
    public async Task AutoStopRequestsStopOnceWhenTotalRoundsReachTheLimit()
    {
        var input = new RecordingInputSink();
        var stop = new RecordingStopSink();
        var context = CreateContext(
            CreateOcr(EnterLine()),
            input,
            new Dictionary<string, object> { ["几轮后停止(0为不停止)"] = 2 },
            stop: stop);
        var task = new ChaosModeTask();
        task.RunState.TotalRounds = 2;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var request = Assert.Single(stop.Requests);
        Assert.Contains("已达到配置的停止轮数 2", request, StringComparison.Ordinal);
        Assert.Contains("total_rounds=2", request, StringComparison.Ordinal);
        Assert.Empty(input.Clicks);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(3, 2)]
    public async Task AutoStopDoesNothingWhenDisabledOrBelowTheLimit(int stopRounds, int totalRounds)
    {
        var input = new RecordingInputSink();
        var stop = new RecordingStopSink();
        var context = CreateContext(
            CreateOcr(EnterLine()),
            input,
            new Dictionary<string, object> { ["几轮后停止(0为不停止)"] = stopRounds },
            stop: stop);
        var task = new ChaosModeTask();
        task.RunState.TotalRounds = totalRounds;

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(stop.Requests);
        AssertSingleClickAt(input, EnterPoint);
    }

    [Fact]
    public async Task AutoStopWithoutAStopReceiverDoesNotSwallowTheFrame()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            CreateOcr(EnterLine()),
            input,
            new Dictionary<string, object> { ["几轮后停止(0为不停止)"] = 1 });
        var task = new ChaosModeTask();
        task.RunState.TotalRounds = 1;

        await task.RunOnceAsync(context, CancellationToken.None);

        AssertSingleClickAt(input, EnterPoint);
    }

    // ------------------------- #5 log_credit -------------------------

    [Fact]
    public void StatusCreditPrefersTheRightmostDigitBoxInTheResourceBar()
    {
        var credit = ChaosModeTask.ReadStatusCredit(
            [
                LineAt("120", 0.700, 0.055, width: 60),
                LineAt("1,234", 0.780, 0.055, width: 60),
                LineAt("信用点", 0.810, 0.055, width: 40),
                LineAt("9999", 0.900, 0.055, width: 60)
            ],
            FrameWidth,
            FrameHeight);

        Assert.Equal(1234, credit);
    }

    [Fact]
    public void StatusCreditFallsBackToTheFixedPointsAndTakesTheLargestValue()
    {
        // 框中心落在资源栏范围外（y≈0.10），但框覆盖了固定点 y=0.054。
        var credit = ChaosModeTask.ReadStatusCredit(
            [
                LineAt("456", 0.763, 0.100, width: 40, height: 110),
                LineAt("789", 0.697, 0.100, width: 40, height: 110),
                LineAt("abc", 0.794, 0.100, width: 40, height: 110)
            ],
            FrameWidth,
            FrameHeight);

        Assert.Equal(789, credit);
        Assert.Equal(0, ChaosModeTask.ReadStatusCredit([LineAt("信用点", 0.5, 0.5)], FrameWidth, FrameHeight));
    }

    [Fact]
    public async Task LogCreditWritesThePanelOnlyForPositiveCreditAndNeverEndsTheFrame()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            CreateContext(CreateOcr(LineAt("1,234", 0.780, 0.055, width: 60), EnterLine()), input),
            CancellationToken.None);

        Assert.Equal("1234", task.RunState.StatusPanel["当前信用点"]);
        AssertSingleClickAt(input, EnterPoint);

        var noCredit = new ChaosModeTask();
        await noCredit.RunOnceAsync(
            CreateContext(CreateOcr(LineAt("0", 0.780, 0.055, width: 60)), new RecordingInputSink()),
            CancellationToken.None);
        Assert.Null(noCredit.RunState.StatusPanel["当前信用点"]);
    }

    [Fact]
    public void StatusPanelWritesOnlyChangedValues()
    {
        var panel = new ChaosStatusPanel();

        Assert.True(panel.SetIfChanged("当前信用点", "500"));
        Assert.False(panel.SetIfChanged("当前信用点", "500"));
        Assert.True(panel.SetIfChanged("当前信用点", "480"));
        Assert.Equal("480", panel["当前信用点"]);
        Assert.Equal(new[] { "当前信用点" }, panel.Keys);
    }

    // ------------------------- #6 log_node_status -------------------------

    [Fact]
    public async Task NodeStatusFillsThePanelLikePython()
    {
        var context = CreateContext(CreateOcr(LineAt("普通页面", 0.5, 0.5)), new RecordingInputSink());
        var task = new ChaosModeTask();
        var state = task.RunState;
        state.PassFinalBossCount = 1;
        state.NodeCount = 3;
        state.NodeType = "事件";
        state.ReachFinalBoss = true;
        state.RemovedCardCount = 2;
        state.NeutralCardCount = 1;
        state.EquipmentNames[1] = "异象石碑";

        await task.RunOnceAsync(context, CancellationToken.None);

        var panel = state.StatusPanel;
        Assert.False(string.IsNullOrEmpty(panel["版本号"]));
        Assert.Equal("简体中文", panel["游戏语言"]);
        Assert.Equal("第2层，第3节点，事件", panel["所处层数，节点，类型"]);
        Assert.Equal("True", panel["是否到达关底boss"]);
        Assert.Equal("False", panel["是否进入关底boss战斗"]);
        Assert.Equal("False", panel["是否已逃脱"]);
        Assert.Equal("False", panel["是否已获得特定闪光"]);
        Assert.Equal("False", panel["获取刷存档主战员头像"]);
        Assert.Equal("2", panel["本局已移除卡牌"]);
        Assert.Equal("1", panel["本局已获得中立牌"]);
        Assert.Equal("1号位：空，2号位：异象石碑，3号位：空", panel["装备信息"]);
        Assert.Equal("False", panel["冥想：剑雨"]);
        Assert.Equal("False", panel["冥想：展开极光"]);
        Assert.Equal("0/0 NaN", panel["当前胜率"]);
        Assert.Equal(string.Empty, panel["Log"]);

        state.TotalRounds = 3;
        state.SuccessRounds = 2;
        state.MeditationCards["剑雨"] = true;
        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal("2/3 (66%)", panel["当前胜率"]);
        Assert.Equal("True", panel["冥想：剑雨"]);
    }

    [Fact]
    public async Task NodeStatusLogsOnlyTheValuesThatChanged()
    {
        var context = CreateContext(CreateOcr(LineAt("普通页面", 0.5, 0.5)), new RecordingInputSink());
        var task = new ChaosModeTask();

        await task.RunOnceAsync(context, CancellationToken.None);
        await task.RunOnceAsync(context, CancellationToken.None);
        var statusLogs = StatusLogs(context);
        var first = Assert.Single(statusLogs);
        Assert.Contains("版本号=", first, StringComparison.Ordinal);
        Assert.Contains("当前胜率=0/0 NaN", first, StringComparison.Ordinal);

        task.RunState.NodeCount = 1;
        await task.RunOnceAsync(context, CancellationToken.None);

        statusLogs = StatusLogs(context);
        Assert.Equal(2, statusLogs.Length);
        Assert.Equal("状态更新：所处层数，节点，类型=第1层，第1节点，", statusLogs[1]);
    }

    [Fact]
    public async Task StatusChangesAreReportedAsSessionProgressWithTheStopLimit()
    {
        var activity = new RecordingActivityReporter();
        var context = CreateContext(
            CreateOcr(LineAt("普通页面", 0.5, 0.5)),
            new RecordingInputSink(),
            new Dictionary<string, object> { ["几轮后停止(0为不停止)"] = 5 },
            activity: activity);
        var task = new ChaosModeTask();
        task.RunState.TotalRounds = 1;
        task.RunState.SuccessRounds = 1;

        await task.RunOnceAsync(context, CancellationToken.None);

        var report = Assert.Single(activity.Reports, item => item.StepId == "chaos-status");
        Assert.Equal(SessionActivityKind.Progress, report.Kind);
        Assert.Equal("第1层，第0节点，", report.StepLabel);
        Assert.Contains("胜率 1/1 (100%)", report.Detail, StringComparison.Ordinal);
        Assert.Equal(1, report.Current);
        Assert.Equal(5, report.Total);
    }

    // ------------------------- #7 handle_stuck_log -------------------------

    [Fact]
    public void FrameStuckTrackerFlagsAStaticScreenAfterTenSeconds()
    {
        var tracker = new ChaosFrameStuckTracker();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var frame = CreateFrame(64, 36);

        Assert.False(tracker.Observe(frame, start));
        Assert.Equal(start, tracker.LastChangeAt);
        Assert.Null(tracker.LastChangeRatio);
        Assert.False(tracker.Observe(frame, start.AddSeconds(9.9)));
        Assert.Equal(0d, tracker.LastChangeRatio);
        Assert.True(tracker.Observe(frame, start.AddSeconds(10)));
        Assert.True(tracker.IsStuck);
        Assert.Equal(10, tracker.StuckSeconds);
        Assert.True(tracker.Observe(frame, start.AddSeconds(15)));
        Assert.Equal(15, tracker.StuckSeconds);
    }

    [Fact]
    public void FrameStuckTrackerOnlyRestartsTheTimerOnAChangeOfAtLeastEightPercent()
    {
        var tracker = new ChaosFrameStuckTracker();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        tracker.Observe(CreateFrame(64, 36), start);

        // 64×36 缩到 16×9 = 144 个点；改 2 个 4×4 块 ≈ 1.4%，不算变化。
        var small = CreateFrame(64, 36);
        PaintBlocks(small, blocks: 2, value: 200);
        Assert.True(tracker.Observe(small, start.AddSeconds(11)));
        Assert.Equal(start, tracker.LastChangeAt);

        // 改一整行 16 个块 ≈ 11%，算变化，计时重新开始。
        var large = CreateFrame(64, 36);
        PaintBlocks(large, blocks: 16, value: 200);
        Assert.False(tracker.Observe(large, start.AddSeconds(12)));
        Assert.Equal(start.AddSeconds(12), tracker.LastChangeAt);
        Assert.True(tracker.LastChangeRatio >= ChaosFrameStuckTracker.ChangeRatioThreshold);

        // 灰度差不超过 30 的像素不算变化。
        var faint = CreateFrame(64, 36);
        PaintBlocks(faint, blocks: 16, value: 200 + 30);
        Assert.False(tracker.Observe(faint, start.AddSeconds(13)));
        Assert.Equal(start.AddSeconds(12), tracker.LastChangeAt);
    }

    [Fact]
    public void FrameStuckTrackerSkipsMissingFramesAndDoesNotCompareDifferentSizes()
    {
        var tracker = new ChaosFrameStuckTracker();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        tracker.Observe(CreateFrame(64, 36), start);

        Assert.False(tracker.Observe(null, start.AddSeconds(30)));
        Assert.Equal(start, tracker.LastChangeAt);

        // 尺寸变了不比较，也不刷新计时（与 Python 一样只替换上一帧）。
        var resized = CreateFrame(80, 40);
        PaintBlocks(resized, blocks: 20, value: 255);
        Assert.True(tracker.Observe(resized, start.AddSeconds(31)));
        Assert.Null(tracker.LastChangeRatio);
        Assert.Equal(start, tracker.LastChangeAt);
    }

    [Fact]
    public async Task StuckLogClicksClosePageAndEndsTheFrame()
    {
        var frame = CreateFrame();
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["close_page"] = [new FeatureBox("close_page", 1500, 20, 60, 40, 0.95)]
        });
        var context = CreateContext(CreateOcr(EnterLine()), input, matcher: matcher, frame: frame);
        var task = CreateStuckTask(frame, secondsStuck: 11);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClickAt(input, new RelativePoint(1530d / FrameWidth, 40d / FrameHeight));
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("画面卡住已持续11秒，检测到close_page特征", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StuckLogStaysQuietWhileTheScreenIsNotStuck()
    {
        var frame = CreateFrame();
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["close_page"] = [new FeatureBox("close_page", 1500, 20, 60, 40, 0.95)]
        });
        var context = CreateContext(CreateOcr(LineAt("普通页面", 0.5, 0.5)), input, matcher: matcher, frame: frame);
        var task = CreateStuckTask(frame, secondsStuck: 5);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.False(task.RunState.FrameStuck.IsStuck);
        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task StuckLogDragsAHandCardToTheSecretEnemyAndCarriesOn()
    {
        var frame = CreateFrame();
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["secret_enemy"] = [new FeatureBox("secret_enemy", 1200, 300, 80, 80, 0.90)]
        });
        var context = CreateContext(
            CreateOcr(LineAt("3/10", 0.513, 0.975, width: 60)),
            input,
            matcher: matcher,
            frame: frame);
        var task = CreateStuckTask(frame, secondsStuck: 11);

        await task.RunOnceAsync(context, CancellationToken.None);

        var swipe = Assert.Single(input.Swipes);
        Assert.InRange(swipe.From.X, 0.202, 0.795);
        Assert.InRange(swipe.From.Y, 0.726, 0.911);
        Assert.Equal(1240d / FrameWidth, swipe.To.X, 3);
        Assert.Equal(340d / FrameHeight, swipe.To.Y, 3);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("画面卡住，已持续11秒", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StuckLogWithoutBattleOrEnemyDoesNotDrag()
    {
        var frame = CreateFrame();
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["secret_enemy"] = [new FeatureBox("secret_enemy", 1200, 300, 80, 80, 0.90)]
        });
        // 没有手牌数「数字/数字」：不在战斗页面。
        var context = CreateContext(CreateOcr(LineAt("普通页面", 0.5, 0.5)), input, matcher: matcher, frame: frame);

        await CreateStuckTask(frame, secondsStuck: 11).RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Swipes);
        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task StuckLogClicksARecognisedCard()
    {
        var frame = CreateFrame();
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["attack"] = [new FeatureBox("attack", 470, 350, 20, 20, 0.95)]
        });
        // 卡牌特征中心 (0.300, 0.400)；名字区域中心 = 中心 + (0.065, -0.0405)。
        var context = CreateContext(
            CreateOcr(
                LineAt("剑雨", 0.365, 0.360, width: 80, height: 20),
                LineAt("造成伤害", 0.350, 0.600, width: 120, height: 20)),
            input,
            matcher: matcher,
            frame: frame);

        await CreateStuckTask(frame, secondsStuck: 11).RunOnceAsync(context, CancellationToken.None);

        var click = input.Clicks[0];
        Assert.Equal(0.365, click.X, 3);
        Assert.Equal(0.3595, click.Y, 3);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("画面卡住兜底: 随机点击卡牌「剑雨」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StuckLogClicksARandomPointWhenTheConfirmButtonIsGrey()
    {
        var frame = CreateFrame();
        PaintRect(frame, 1360, 810, 70, 50, 160);
        var input = new RecordingInputSink();
        var context = CreateContext(
            CreateOcr(LineAt("确认", 0.916, 0.931, width: 74, height: 45)),
            input,
            frame: frame);

        await CreateStuckTask(frame, secondsStuck: 11).RunOnceAsync(context, CancellationToken.None);

        var click = input.Clicks[0];
        Assert.InRange(click.X, 0.043, 0.972);
        Assert.InRange(click.Y, 0.149, 0.843);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("确认按钮不可点击，随机点击页面区域", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StuckLogLeavesAnActiveConfirmButtonAlone()
    {
        var frame = CreateFrame();
        var input = new RecordingInputSink();
        // 黑色背景：按钮左侧不是灰色，按钮可点击，不做随机点击。
        var context = CreateContext(
            CreateOcr(LineAt("确认", 0.916, 0.931, width: 74, height: 45)),
            input,
            frame: frame);

        await CreateStuckTask(frame, secondsStuck: 11).RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(
            context.GetRecentLogs(),
            log => log.Contains("随机点击页面区域", StringComparison.Ordinal));
    }

    // ------------------------- #37 handle_data_collected -------------------------

    [Fact]
    public async Task DataCollectedDeletesAnArchiveNotAboveTheThreshold()
    {
        var input = new RecordingInputSink();
        var lease = CreateLease();
        var context = CreateContext(
            DataCollectedOcr(LineAt("50,000TB", DeleteCardsCenter.X - 0.107, DeleteCardsCenter.Y - 0.025, width: 100)),
            input,
            matcher: DeleteCardsMatcher(),
            lease: lease);
        var task = new ChaosModeTask();

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClickAt(input, DeleteCardsCenter);
        Assert.Equal(lease.CapturedAt, task.RunState.StorageDeleteClickedAt);
    }

    [Fact]
    public async Task DataCollectedKeepsHighValueAndUnreadableArchives()
    {
        var input = new RecordingInputSink();
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["deletecards"] = [DeleteCardsBox],
            ["deletecards2"] = [new FeatureBox("deletecards2", 1028, 704, 36, 44, 0.95)]
        });
        var context = CreateContext(
            DataCollectedOcr(LineAt("70000TB", DeleteCardsCenter.X - 0.107, DeleteCardsCenter.Y - 0.025, width: 100)),
            input,
            matcher: matcher);
        var task = new ChaosModeTask();

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Null(task.RunState.StorageDeleteClickedAt);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("deletecards对应存档价值70000TB高于保留阈值62000TB", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("deletecards2未识别到存档价值", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("检测到存储数据收集完成，由通用按钮处理", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DataCollectedKeepsEverythingWhenTheThresholdIsZero()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            DataCollectedOcr(LineAt("100TB", DeleteCardsCenter.X - 0.107, DeleteCardsCenter.Y - 0.025, width: 100)),
            input,
            new Dictionary<string, object> { ["保留大于多少TB的存档"] = 0 },
            matcher: DeleteCardsMatcher());

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("保留大于多少TB的存档设置为0，保留全部存档", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("是否确定删除该存档")]
    [InlineData("確認刪除")]
    public async Task DataCollectedLeavesTheDeleteConfirmationToGenericButtons(string confirmText)
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            DataCollectedOcr(
                LineAt("50000TB", DeleteCardsCenter.X - 0.107, DeleteCardsCenter.Y - 0.025, width: 100),
                LineAt(confirmText, 0.300, 0.300, width: 200)),
            input,
            matcher: DeleteCardsMatcher());

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(input.Clicks, click => IsNear(click, DeleteCardsCenter));
    }

    [Theory]
    [InlineData(0.5, false)]
    [InlineData(2.0, true)]
    public async Task DataCollectedWaitsOneSecondAfterClickingATrashCan(double secondsSinceClick, bool clicksAgain)
    {
        var input = new RecordingInputSink();
        var lease = CreateLease();
        var context = CreateContext(
            DataCollectedOcr(LineAt("50000TB", DeleteCardsCenter.X - 0.107, DeleteCardsCenter.Y - 0.025, width: 100)),
            input,
            matcher: DeleteCardsMatcher(),
            lease: lease);
        var task = new ChaosModeTask();
        task.RunState.StorageDeleteClickedAt = lease.CapturedAt.AddSeconds(-secondsSinceClick);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(clicksAgain ? 1 : 0, input.Clicks.Count);
    }

    [Fact]
    public async Task DataCollectedForgetsTheClickTimeOnceThePageIsGone()
    {
        var context = CreateContext(CreateOcr(LineAt("普通页面", 0.5, 0.5)), new RecordingInputSink());
        var task = new ChaosModeTask();
        task.RunState.StorageDeleteClickedAt = DateTimeOffset.Now;

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Null(task.RunState.StorageDeleteClickedAt);
    }

    [Fact]
    public async Task DataCollectedRecognisesTheTraditionalClientTitle()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            CreateOcr(
                LineAt("存档资料收集完成", 0.505, 0.111, width: 300),
                LineAt("50000TB", DeleteCardsCenter.X - 0.107, DeleteCardsCenter.Y - 0.025, width: 100)),
            input,
            new Dictionary<string, object> { ["游戏语言"] = "繁体中文" },
            matcher: DeleteCardsMatcher());

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        AssertSingleClickAt(input, DeleteCardsCenter);
    }

    // ------------------------- #64 handle_season_chaos_initial_page -------------------------

    [Theory]
    [InlineData("存储数据保存上限120", 120)]
    [InlineData("存档资料：135", 135)]
    [InlineData("储存上限 88 层", 88)]
    [InlineData("保存上限99", 99)]
    [InlineData("当前 150 PT", 150)]
    [InlineData("150pt", 150)]
    [InlineData("没有数字", null)]
    [InlineData("", null)]
    public void StorageDataLevelMatchesPythonRules(string text, int? expected)
        => Assert.Equal(expected, ChaosModeTask.MatchStorageDataLevel(["存储数据"], text));

    [Fact]
    public async Task SeasonPageObservesAgainWhileTheLevelIsTooLow()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        Assert.True(await task.RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限100pt", currency: "25", cost: "10"), input),
            CancellationToken.None));

        AssertSingleClickAt(input, SeasonObservePoint);
        Assert.True(task.RunState.SeasonObserveClicked);
        Assert.Equal("100|存储数据保存上限100pt", task.RunState.SeasonObserveLastSignature);
        Assert.False(task.RunState.SeasonObserveExhausted);
    }

    [Fact]
    public async Task SeasonPageResetsItsGuardAndHandsOverOnceTheLevelIsReached()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.SeasonObserveClicked = true;
        task.RunState.SeasonObserveLastSignature = "100|x";
        task.RunState.SeasonObserveUnchangedCount = 2;
        task.RunState.SeasonObserveExhausted = true;

        await task.RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限130pt", currency: "25", cost: "10"), input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.SeasonObserveClicked);
        Assert.Null(task.RunState.SeasonObserveLastSignature);
        Assert.Equal(0, task.RunState.SeasonObserveUnchangedCount);
        Assert.False(task.RunState.SeasonObserveExhausted);
    }

    [Fact]
    public async Task SeasonPageEntersWhenTheLevelIsReached()
    {
        var input = new RecordingInputSink();

        await new ChaosModeTask().RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限130pt", currency: "25", cost: "10", EnterLine()), input),
            CancellationToken.None);

        AssertSingleClickAt(input, EnterPoint);
    }

    [Fact]
    public async Task SeasonPageStopsRefreshingOnceExhausted()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.SeasonObserveExhausted = true;

        await task.RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限100pt", currency: "25", cost: "10"), input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.True(task.RunState.SeasonObserveExhausted);
    }

    [Theory]
    [InlineData("赛季货币不足，无法再次观测")]
    [InlineData("观测点数不足")]
    [InlineData("無法再次觀測")]
    public async Task SeasonPageStopsOnAnInsufficientCurrencyPrompt(string prompt)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            CreateContext(
                SeasonOcr("存储数据保存上限100pt", currency: "25", cost: "10", LineAt(prompt, 0.500, 0.500, width: 300)),
                input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.True(task.RunState.SeasonObserveExhausted);
    }

    [Fact]
    public async Task SeasonPageStopsWhenTheCurrencyCannotPayForAnotherObservation()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限100pt", currency: "5", cost: "10"), input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.True(task.RunState.SeasonObserveExhausted);
    }

    [Fact]
    public async Task SeasonPageAssumesAnObservationCostsTenAndIgnoresTicketCounters()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        // 「4/4」是入场券，不算赛季货币；读到的赛季货币 9 ＜ 默认消耗 10。
        await task.RunOnceAsync(
            CreateContext(
                SeasonOcr("存储数据保存上限100pt", currency: "9", cost: null, LineAt("4/4", 0.790, 0.055, width: 40)),
                input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.True(task.RunState.SeasonObserveExhausted);
    }

    [Fact]
    public async Task SeasonPageKeepsObservingWhenTheCurrencyIsUnreadable()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限100pt", currency: null, cost: "10"), input),
            CancellationToken.None);

        AssertSingleClickAt(input, SeasonObservePoint);
    }

    [Fact]
    public async Task SeasonPageGivesUpAfterThreeObservationsWithoutAnyChange()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            SeasonOcr("存储数据保存上限100pt", currency: "25", cost: "10"),
            input,
            frames: new SequencedFrameSource(CreateFrame()));
        var task = new ChaosModeTask();

        for (var frame = 0; frame < 5; frame++)
        {
            await task.RunOnceAsync(context, CancellationToken.None);
        }

        Assert.Equal(3, input.Clicks.Count);
        Assert.True(task.RunState.SeasonObserveExhausted);
        Assert.Equal(3, task.RunState.SeasonObserveUnchangedCount);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("连续3次点击再次观测后pt与词条均无变化", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeasonPageResetsTheUnchangedCounterWhenTheRollChanges()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.SeasonObserveClicked = true;
        task.RunState.SeasonObserveLastSignature = "90|存储数据保存上限90pt";
        task.RunState.SeasonObserveUnchangedCount = 2;

        await task.RunOnceAsync(
            CreateContext(SeasonOcr("存储数据保存上限100pt", currency: "25", cost: "10"), input),
            CancellationToken.None);

        AssertSingleClickAt(input, SeasonObservePoint);
        Assert.Equal(0, task.RunState.SeasonObserveUnchangedCount);
        Assert.Equal("100|存储数据保存上限100pt", task.RunState.SeasonObserveLastSignature);
    }

    [Fact]
    public async Task SeasonPageNeedsTheTitleTheButtonAndAReadableLevel()
    {
        var noTitle = new RecordingInputSink();
        await new ChaosModeTask().RunOnceAsync(
            CreateContext(
                CreateOcr(
                    LineAt("赛季活动", 0.190, 0.050),
                    LineAt("再次观测", 0.800, 0.790),
                    LineAt("存储数据保存上限100pt", 0.830, 0.500, width: 300)),
                noTitle),
            CancellationToken.None);
        Assert.Empty(noTitle.Clicks);

        var noButton = new RecordingInputSink();
        await new ChaosModeTask().RunOnceAsync(
            CreateContext(
                CreateOcr(
                    LineAt("赛季卡厄思", 0.190, 0.050),
                    LineAt("存储数据保存上限100pt", 0.830, 0.500, width: 300)),
                noButton),
            CancellationToken.None);
        Assert.Empty(noButton.Clicks);

        var noLevel = new RecordingInputSink();
        var noLevelContext = CreateContext(SeasonOcr("词条说明", currency: "25", cost: "10"), noLevel);
        await new ChaosModeTask().RunOnceAsync(noLevelContext, CancellationToken.None);
        Assert.Empty(noLevel.Clicks);
        Assert.Contains(
            noLevelContext.GetRecentLogs(),
            log => log.Contains("未识别到存储数据价值层级，区域文本=「词条说明」", StringComparison.Ordinal));
    }

    // ------------------------- #65 handle_zero_system_initial_page -------------------------

    private static readonly RelativePoint RecomposePoint = new(0.968, 0.153);

    [Fact]
    public async Task ZeroSystemRecomposesWhileTheLevelIsTooLow()
    {
        var input = new RecordingInputSink();

        Assert.True(await new ChaosModeTask().RunOnceAsync(
            CreateContext(ZeroSystemOcr("存储数据保存上限100"), input),
            CancellationToken.None));

        AssertSingleClickAt(input, RecomposePoint);
    }

    [Fact]
    public async Task ZeroSystemTreatsAnUnreadableLevelAsTooLow()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(ZeroSystemOcr("词条说明"), input);

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        AssertSingleClickAt(input, RecomposePoint);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("零式系统未识别到存储数据保存上限", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ZeroSystemLeavesTheEnterButtonOnceTheLevelIsReached()
    {
        var input = new RecordingInputSink();

        await new ChaosModeTask().RunOnceAsync(
            CreateContext(
                ZeroSystemOcr("存储数据保存上限150"),
                input,
                new Dictionary<string, object> { ["存储数据保存上限大于多少"] = 150 }),
            CancellationToken.None);

        AssertSingleClickAt(input, EnterPoint);
    }

    [Fact]
    public async Task ZeroSystemNeedsBothTheTitleAndTheEnterButton()
    {
        var input = new RecordingInputSink();

        await new ChaosModeTask().RunOnceAsync(
            CreateContext(
                CreateOcr(
                    LineAt("零式系统", 0.180, 0.060),
                    LineAt("存储数据保存上限100", 0.830, 0.500, width: 300)),
                input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task ZeroSystemRecognisesTheTraditionalClientTitle()
    {
        var input = new RecordingInputSink();

        await new ChaosModeTask().RunOnceAsync(
            CreateContext(
                CreateOcr(
                    LineAt("零號系統", 0.180, 0.060),
                    LineAt("存檔資料 100", 0.830, 0.500, width: 300),
                    LineAt("進入", EnterPoint.X, EnterPoint.Y, width: 80)),
                input,
                new Dictionary<string, object> { ["游戏语言"] = "繁体中文" }),
            CancellationToken.None);

        AssertSingleClickAt(input, RecomposePoint);
    }

    // ------------------------- #66 handle_disable_adaptation_distortion（已删除） -------------------------

    // 批次 R：「刷空档」功能按用户决定删除，#66 路由不再登记。旧方案里还存着「刷空档 = true」时，
    // 适应畸变开关是橙色（已开启）也不点，同一帧直接交给「进入」。
    [Fact]
    public async Task AdaptationToggleIsLeftAloneEvenWithTheLegacyEmptySlotRunKey()
    {
        var input = new RecordingInputSink();
        var frame = CreateFrame();
        PaintPixel(frame, 920, 84, red: 255, green: 186, blue: 55);
        var context = CreateContext(
            AdaptationOcr(),
            input,
            new Dictionary<string, object> { ["刷空档"] = true },
            frame: frame);

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        AssertSingleClickAt(input, EnterPoint);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("适应畸变", StringComparison.Ordinal));
    }

    // ------------------------- #70 handle_trauma_center -------------------------

    private static readonly RelativePoint TraumaBackPoint = new(0.044, 0.046);
    private static readonly RelativePoint TraumaMemberPoint = new(0.420, 0.339);
    private static readonly RelativePoint GoldTreatmentPoint = new(0.702, 0.924);
    private static readonly RelativePoint TicketTreatmentPoint = new(0.798, 0.924);

    [Fact]
    public async Task TraumaCenterGoesBackWhenNoMemberIsRecovering()
    {
        var input = new RecordingInputSink();

        Assert.True(await new ChaosModeTask().RunOnceAsync(
            CreateContext(TraumaOcr(LineAt("没有恢复中的战员", 0.500, 0.500, width: 300)), input),
            CancellationToken.None));

        AssertSingleClickAt(input, TraumaBackPoint);
    }

    [Fact]
    public async Task TraumaCenterOpensTheMemberThenUsesGoldByDefault()
    {
        var input = new RecordingInputSink();
        var frames = new SequencedFrameSource(CreateFrame());
        var context = CreateContext(TraumaOcr(TicketLine("3")), input, frames: frames);
        var task = new ChaosModeTask();

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        AssertSingleClickAt(input, TraumaMemberPoint);
        Assert.Equal(frames.Last!.CapturedAt, task.RunState.TraumaCenterMemberClickedAt);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.Equal(2, input.Clicks.Count);
        Assert.True(IsNear(input.Clicks[1], GoldTreatmentPoint));
        Assert.Null(task.RunState.TraumaCenterMemberClickedAt);
    }

    [Theory]
    [InlineData("3", true)]
    [InlineData("0", false)]
    public async Task TraumaCenterUsesATicketWhenGoldIsNotPreferred(string tickets, bool usesTicket)
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            TraumaOcr(TicketLine(tickets)),
            input,
            new Dictionary<string, object> { ["优先使用金币治疗"] = false },
            frames: new SequencedFrameSource(CreateFrame()));
        var task = new ChaosModeTask();

        await task.RunOnceAsync(context, CancellationToken.None);
        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal(2, input.Clicks.Count);
        Assert.True(IsNear(input.Clicks[1], usesTicket ? TicketTreatmentPoint : GoldTreatmentPoint));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("x3")]
    public async Task TraumaCenterSkipsTreatmentWhenTheTicketCountIsUnusable(string? tickets)
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            tickets is null ? TraumaOcr() : TraumaOcr(TicketLine(tickets)),
            input,
            frames: new SequencedFrameSource(CreateFrame()));
        var task = new ChaosModeTask();

        await task.RunOnceAsync(context, CancellationToken.None);
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClickAt(input, TraumaMemberPoint);
        Assert.Null(task.RunState.TraumaCenterMemberClickedAt);
    }

    [Fact]
    public async Task TraumaCenterStartsOverWhenTheMemberClickIsStale()
    {
        var input = new RecordingInputSink();
        var lease = CreateLease();
        var task = new ChaosModeTask();
        task.RunState.TraumaCenterMemberClickedAt = lease.CapturedAt.AddSeconds(-10);

        await task.RunOnceAsync(CreateContext(TraumaOcr(TicketLine("3")), input, lease: lease), CancellationToken.None);

        AssertSingleClickAt(input, TraumaMemberPoint);
        Assert.Equal(lease.CapturedAt, task.RunState.TraumaCenterMemberClickedAt);
    }

    [Fact]
    public async Task TraumaCenterIsRecognisedOnTheTraditionalClient()
    {
        var input = new RecordingInputSink();

        await new ChaosModeTask().RunOnceAsync(
            CreateContext(
                CreateOcr(
                    LineAt("治療中心", 0.125, 0.049, width: 160),
                    LineAt("無恢復中的幹員", 0.500, 0.500, width: 300)),
                input,
                new Dictionary<string, object> { ["游戏语言"] = "繁体中文" }),
            CancellationToken.None);

        AssertSingleClickAt(input, TraumaBackPoint);
    }

    [Fact]
    public async Task TraumaCenterIgnoresOtherPages()
    {
        var input = new RecordingInputSink();

        await new ChaosModeTask().RunOnceAsync(
            CreateContext(CreateOcr(LineAt("没有恢复中的战员", 0.500, 0.500, width: 300)), input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    // ------------------------- r.status-reset -------------------------

    [Fact]
    public void ResetLayerKeepsWhatPythonResetLayerStatusKeeps()
    {
        var state = CreateDirtyState();

        state.ResetLayer();

        // 保留：pass_final_boss_count、total_rounds、success_rounds、save_target_member、
        // target_mask_card_position、get_specific_flash、removed_card_count、shop_removed_card_count、
        // neutral_card_count，以及 member_status 和 task 上的临时标记。
        Assert.Equal(1, state.PassFinalBossCount);
        Assert.Equal(4, state.TotalRounds);
        Assert.Equal(3, state.SuccessRounds);
        Assert.True(state.SaveTargetMember);
        Assert.Equal(2, state.TargetMaskCardPosition);
        Assert.True(state.GetSpecificFlash);
        Assert.Equal(5, state.RemovedCardCount);
        Assert.Equal(1, state.ShopRemovedCardCount);
        Assert.Equal(2, state.NeutralCardCount);
        Assert.Equal("异象石碑", state.EquipmentNames[2]);
        Assert.True(state.MeditationCards["剑雨"]);
        Assert.True(state.PendingShopRemoval);
        Assert.Equal(1, state.PendingRemovedCardCount);
        Assert.True(state.SeasonObserveClicked);
        Assert.Equal("100|x", state.SeasonObserveLastSignature);
        Assert.Equal(2, state.SeasonObserveUnchangedCount);
        Assert.True(state.SeasonObserveExhausted);

        // 清回初始值：shop、flash_or_rest、reach_final_boss、final_boss_battle、node_count、
        // enter_new_node、node_type、is_escaped，以及 node_status 里的 storage_delete_clicked。
        Assert.False(state.Shop);
        Assert.False(state.FlashOrRest);
        Assert.False(state.ReachFinalBoss);
        Assert.False(state.FinalBossBattle);
        Assert.Equal(0, state.NodeCount);
        Assert.False(state.EnterNewNode);
        Assert.Equal(string.Empty, state.NodeType);
        Assert.False(state.IsEscaped);
        Assert.Null(state.StorageDeleteClickedAt);
        Assert.Null(state.TraumaCenterMemberClickedAt);
        Assert.True(state.ForceRecognitionRefresh);
    }

    [Fact]
    public void ResetMissionKeepsOnlyRoundStatisticsAndTheTargetMember()
    {
        var state = CreateDirtyState();

        state.ResetMission();

        Assert.Equal(4, state.TotalRounds);
        Assert.Equal(3, state.SuccessRounds);
        Assert.True(state.SaveTargetMember);

        Assert.Equal(0, state.PassFinalBossCount);
        Assert.Equal(-1, state.TargetMaskCardPosition);
        Assert.False(state.GetSpecificFlash);
        Assert.Equal(0, state.RemovedCardCount);
        Assert.Equal(0, state.ShopRemovedCardCount);
        Assert.Equal(0, state.NeutralCardCount);
        Assert.Equal(0, state.NodeCount);
        Assert.Equal(new[] { "", "", "" }, state.EquipmentNames);
        Assert.Empty(state.MeditationCards);
        Assert.False(state.PendingShopRemoval);
        Assert.Equal(0, state.PendingRemovedCardCount);
        Assert.False(state.SeasonObserveClicked);
        Assert.Null(state.SeasonObserveLastSignature);
        Assert.Equal(0, state.SeasonObserveUnchangedCount);
        Assert.False(state.SeasonObserveExhausted);
        Assert.Null(state.StorageDeleteClickedAt);
        Assert.True(state.ForceRecognitionRefresh);
    }

    [Fact]
    public void ResetsNeverTouchTaskLevelProgressState()
    {
        var state = new ChaosRunState();
        state.StatusPanel.Set("当前信用点", "500");
        state.FrameStuck.Observe(CreateFrame(64, 36), DateTimeOffset.UnixEpoch);
        state.AutoStopRequestAccepted = true;

        state.ResetLayer();
        state.ResetMission();

        Assert.Equal("500", state.StatusPanel["当前信用点"]);
        Assert.Equal(DateTimeOffset.UnixEpoch, state.FrameStuck.LastChangeAt);
        Assert.True(state.AutoStopRequestAccepted);
    }

    [Fact]
    public async Task ClickingEnterStartsANewMission()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.TotalRounds = 2;
        task.RunState.SuccessRounds = 1;
        task.RunState.NodeCount = 5;
        task.RunState.RemovedCardCount = 3;
        task.RunState.SeasonObserveExhausted = true;

        Assert.True(await task.RunOnceAsync(CreateContext(CreateOcr(EnterLine()), input), CancellationToken.None));

        AssertSingleClickAt(input, EnterPoint);
        Assert.Equal(2, task.RunState.TotalRounds);
        Assert.Equal(1, task.RunState.SuccessRounds);
        Assert.Equal(0, task.RunState.NodeCount);
        Assert.Equal(0, task.RunState.RemovedCardCount);
        Assert.False(task.RunState.SeasonObserveExhausted);
    }

    // ------------------------- 辅助方法 -------------------------

    private static readonly FeatureBox DeleteCardsBox = new("deletecards", 519, 704, 36, 44, 0.95);

    private static readonly RelativePoint DeleteCardsCenter = new(537d / FrameWidth, 726d / FrameHeight);

    private static readonly RelativePoint SeasonObservePoint = new(0.800, 0.790);

    private static StaticFeatureMatcher DeleteCardsMatcher()
        => new(new Dictionary<string, IReadOnlyList<FeatureBox>> { ["deletecards"] = [DeleteCardsBox] });

    private static OcrFrameResult DataCollectedOcr(params OcrTextLine[] extra)
        => CreateOcr([LineAt("存储数据收集完成", 0.505, 0.111, width: 300), .. extra]);

    private static OcrFrameResult SeasonOcr(string levelText, string? currency, string? cost, params OcrTextLine[] extra)
    {
        var lines = new List<OcrTextLine>
        {
            LineAt("赛季卡厄思", 0.190, 0.050),
            LineAt("再次观测", SeasonObservePoint.X, SeasonObservePoint.Y),
            LineAt(levelText, 0.830, 0.500, width: 300)
        };
        if (currency is not null)
        {
            lines.Add(LineAt(currency, 0.840, 0.055, width: 40));
        }

        if (cost is not null)
        {
            lines.Add(LineAt(cost, 0.940, 0.800, width: 40));
        }

        lines.AddRange(extra);
        return CreateOcr([.. lines]);
    }

    private static OcrFrameResult ZeroSystemOcr(string levelText)
        => CreateOcr(
            LineAt("零式系统", 0.180, 0.060),
            LineAt(levelText, 0.830, 0.500, width: 300),
            EnterLine());

    private static OcrFrameResult AdaptationOcr()
        => CreateOcr(LineAt("适应畸变", 0.5265, 0.093, width: 100), EnterLine());

    private static OcrFrameResult TraumaOcr(params OcrTextLine[] extra)
        => CreateOcr([LineAt("创伤中心", 0.125, 0.049, width: 160), .. extra]);

    private static OcrTextLine TicketLine(string text) => LineAt(text, 0.952, 0.9235, width: 30, height: 20);

    private static OcrTextLine EnterLine() => LineAt("进入", EnterPoint.X, EnterPoint.Y, width: 80);

    private static ChaosRunState CreateDirtyState()
    {
        var state = new ChaosRunState
        {
            Shop = true,
            FlashOrRest = true,
            ReachFinalBoss = true,
            FinalBossBattle = true,
            PassFinalBossCount = 1,
            TotalRounds = 4,
            SuccessRounds = 3,
            NodeCount = 6,
            EnterNewNode = true,
            NodeType = "精英",
            IsEscaped = true,
            SaveTargetMember = true,
            TargetMaskCardPosition = 2,
            GetSpecificFlash = true,
            RemovedCardCount = 5,
            ShopRemovedCardCount = 1,
            NeutralCardCount = 2,
            PendingShopRemoval = true,
            PendingRemovedCardCount = 1,
            SeasonObserveClicked = true,
            SeasonObserveLastSignature = "100|x",
            SeasonObserveUnchangedCount = 2,
            SeasonObserveExhausted = true,
            StorageDeleteClickedAt = DateTimeOffset.UnixEpoch,
            TraumaCenterMemberClickedAt = DateTimeOffset.UnixEpoch,
            ForceRecognitionRefresh = true
        };
        state.EquipmentNames[2] = "异象石碑";
        state.MeditationCards["剑雨"] = true;
        return state;
    }

    /// <summary>卡住检测已经看过同一帧、并且距那次已经过去 <paramref name="secondsStuck"/> 秒。</summary>
    private static ChaosModeTask CreateStuckTask(BgraFrame frame, double secondsStuck)
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var task = new ChaosModeTask { FrameStuckClock = () => start.AddSeconds(secondsStuck) };
        task.RunState.FrameStuck.Observe(frame, start);
        return task;
    }

    private static string[] StatusLogs(TaskContext context)
        => context.GetRecentLogs()
            .Select(log => log[(log.IndexOf("状态更新：", StringComparison.Ordinal) is var index and >= 0 ? index : 0)..])
            .Where(log => log.StartsWith("状态更新：", StringComparison.Ordinal))
            .ToArray();

    private static void AssertSingleClickAt(RecordingInputSink input, RelativePoint expected)
    {
        var click = Assert.Single(input.Clicks);
        Assert.True(IsNear(click, expected), $"点击 ({click.X:0.000}, {click.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})");
    }

    private static bool IsNear(RelativePoint actual, RelativePoint expected)
        => Math.Abs(actual.X - expected.X) <= 0.002 && Math.Abs(actual.Y - expected.Y) <= 0.002;

    private static TaskContext CreateContext(
        OcrFrameResult ocr,
        RecordingInputSink input,
        IReadOnlyDictionary<string, object>? config = null,
        IFeatureMatcher? matcher = null,
        ITaskStopRequestSink? stop = null,
        ITaskPauseRequestSink? pause = null,
        IActivityReporter? activity = null,
        BgraFrame? frame = null,
        TestBgraFrameLease? lease = null,
        IFrameSource? frames = null)
        => new(
            "progress-pages-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            frames ?? new StaticFrameSource(lease ?? CreateLease(frame)),
            input,
            activity: activity,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            taskConfigSchema: ChaosModeConfigSchema.Instance,
            featureMatcher: matcher ?? new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>()),
            stopRequestSink: stop,
            pauseRequestSink: pause);

    private static TestBgraFrameLease CreateLease(BgraFrame? frame = null)
        => new(frame ?? CreateFrame());

    private static OcrFrameResult CreateOcr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private static OcrTextLine LineAt(
        string text,
        double relativeX,
        double relativeY,
        int width = 160,
        int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((relativeX * FrameWidth) - (width / 2d)),
                (int)Math.Round((relativeY * FrameHeight) - (height / 2d)),
                width,
                height));

    private static BgraFrame CreateFrame(int width = FrameWidth, int height = FrameHeight)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(width, height, pixels);
    }

    /// <summary>从左上角开始，按行把若干个 4×4 像素块涂成同一灰度。</summary>
    private static void PaintBlocks(BgraFrame frame, int blocks, int value)
    {
        var blocksPerRow = frame.Width / 4;
        for (var block = 0; block < blocks; block++)
        {
            PaintRect(frame, (block % blocksPerRow) * 4, (block / blocksPerRow) * 4, 4, 4, value);
        }
    }

    private static void PaintRect(BgraFrame frame, int left, int top, int width, int height, int value)
    {
        for (var y = top; y < top + height; y++)
        {
            for (var x = left; x < left + width; x++)
            {
                PaintPixel(frame, x, y, value, value, value);
            }
        }
    }

    private static void PaintPixel(BgraFrame frame, int x, int y, int red, int green, int blue)
    {
        var offset = (y * frame.Stride) + (x * 4);
        frame.Pixels[offset] = (byte)blue;
        frame.Pixels[offset + 1] = (byte)green;
        frame.Pixels[offset + 2] = (byte)red;
    }

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);
    }

    /// <summary>每次取帧都给一张新拍的帧（序号递增、拍摄时间为当前时间），点击之后的下一帧才能被接受。</summary>
    private sealed class SequencedFrameSource(BgraFrame frame) : IFrameSource
    {
        private long _sequence;

        public TestBgraFrameLease? Last { get; private set; }

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestBgraFrameLease Next()
            => Last = new TestBgraFrameLease(frame, Interlocked.Increment(ref _sequence), DateTimeOffset.Now);
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence = 1, DateTimeOffset? capturedAt = null)
        : FrameLease(
            sequence,
            capturedAt ?? DateTimeOffset.Now,
            frame.Width,
            frame.Height,
            "BGRA32"),
        IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class StaticOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class StaticFeatureMatcher(
        IReadOnlyDictionary<string, IReadOnlyList<FeatureBox>> boxes) : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => boxes.TryGetValue(featureName, out var matches) ? matches : [];
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public List<(RelativePoint From, RelativePoint To)> Swipes { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            Swipes.Add((from, to));
            return ValueTask.CompletedTask;
        }

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class RecordingStopSink : ITaskStopRequestSink
    {
        public List<string> Requests { get; } = [];

        public void RequestStop(string sessionId, string reason) => Requests.Add(reason);
    }

    private sealed class RecordingPauseSink : ITaskPauseRequestSink
    {
        public List<string> Requests { get; } = [];

        public bool RequestPause(string sessionId, string reason)
        {
            Requests.Add(reason);
            return true;
        }
    }

    private sealed class RecordingActivityReporter : IActivityReporter
    {
        public List<SessionActivity> Reports { get; } = [];

        public void Report(SessionActivity activity) => Reports.Add(activity);
    }
}
