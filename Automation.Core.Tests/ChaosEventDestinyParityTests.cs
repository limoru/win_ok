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
/// 批次 F3：事件任务页面（Python handle_event_task, utils.py:4065）、命运选择（handle_destiny_choice, utils.py:2180）、
/// 主界面去信息统计（handle_save_target_member, utils_chaos.py:706）、信息统计页面截头像
/// （handle_archive_target_member, utils_chaos.py:606）。按流程图 h.handle_event_task(.2/.3)、h.handle_destiny_choice、
/// h.handle_save_target_member、h.handle_archive_target_member 的判断节点逐条断言。画面 1600x900，坐标用 Python 的相对坐标。
/// </summary>
public sealed class ChaosEventDestinyParityTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    // 三个事件选项图标的中心 x（间距 0.25 > 去重距离 0.207），默认 y 0.95（≥ 0.925，不触发「偏上的选项」）。
    private const double LeftX = 0.25;
    private const double MiddleX = 0.50;
    private const double RightX = 0.75;
    private const double OptionY = 0.95;

    // =====================================================================
    // h.handle_event_task（1/3）：底部计数、奖励图标、识别选项、禁选项、check
    // =====================================================================

    [Fact]
    public async Task BottomCounterTextMeansNotAnEventPage()
    {
        var scene = new EventScene().Option(MiddleX, "获得信用点");
        scene.Lines.Add(LineAt("1/3", 0.516, 0.971, 60, 24));
        var result = await scene.RunAsync();

        Assert.False(result.Handled);
        Assert.Empty(result.Input.Clicks);
    }

    [Theory]
    [InlineData("taskreward")]
    [InlineData("task_reward2")]
    [InlineData("taskreward3")]
    public async Task TaskRewardIconInsideRegionIsClickedBeforeOptions(string featureName)
    {
        var scene = new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature(featureName, 0.60, 0.50);
        var result = await scene.RunAsync();

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.60, 0.50);
    }

    [Fact]
    public async Task TaskRewardOutsideItsSearchRegionIsIgnored()
    {
        // (0.40, 0.50) 不在 taskreward 搜索区域 (0.434, 0.292)-(0.979, 0.688) 内。
        var scene = new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature("taskreward", 0.40, 0.50);
        var result = await scene.RunAsync();

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task RewardIconCenterOutsideClickBandFallsThroughToOptions()
    {
        // 在搜索区域内（x ≤ 0.979），但中心 x 0.96 超出可点击范围 0.350–0.950。
        var scene = new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature("taskreward", 0.96, 0.50);
        var result = await scene.RunAsync();

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task TreasureRewardIconIsUsedOnlyWhenNoTaskRewardExists()
    {
        var withTaskReward = await new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature("treasure2", 0.40, 0.40, 0.90)
            .Feature("taskreward", 0.70, 0.60)
            .RunAsync();
        AssertSingleClick(withTaskReward.Input, 0.70, 0.60);

        var treasureOnly = await new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature("treasure3", 0.40, 0.40, 0.80)
            .RunAsync();
        AssertSingleClick(treasureOnly.Input, 0.40, 0.40);
    }

    [Fact]
    public async Task RewardIconsAreTakenTopMostFirst()
    {
        var result = await new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature("taskreward", 0.50, 0.60, 0.99)
            .Feature("task_reward2", 0.80, 0.35, 0.85)
            .RunAsync();

        AssertSingleClick(result.Input, 0.80, 0.35);
    }

    [Theory]
    [InlineData("treasure2", 0.80)]
    [InlineData("task_reward2", 0.90)]
    [InlineData("taskreward3", 0.90)]
    public async Task RewardIconOnlyPageAfterAnEventChoiceIsHandledByTheLateRoute(string featureName, double confidence)
    {
        // 选过事件选项后、页面上没有选项，只剩奖励图标：由 event-task-reward-icon（495）点击。
        var task = AfterEventChoice();
        var result = await new EventScene()
            .Feature(featureName, 0.55, 0.45, confidence)
            .RunAsync(task);

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.55, 0.45);
    }

    [Fact]
    public async Task TaskRewardOnlyPageIsHandledByTheEventRouteEvenWithoutAChoice()
    {
        var result = await new EventScene()
            .Feature("taskreward", 0.55, 0.45)
            .RunAsync();

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.55, 0.45);
    }

    [Fact]
    public async Task RewardIconOnlyRouteIsGatedByARecentEventChoice()
    {
        // 有意差异（性能）：没有刚选过的事件选项时，谓词不找 treasure2 / treasure3 / task_reward2 / taskreward3。
        var result = await new EventScene()
            .Feature("treasure2", 0.55, 0.45, 0.80)
            .RunAsync();

        Assert.False(result.Handled);
        Assert.Empty(result.Input.Clicks);
    }

    [Fact]
    public async Task RewardIconOnlyPageIgnoresTreasureBelowThreshold()
    {
        var result = await new EventScene()
            .Feature("treasure2", 0.55, 0.45, 0.74)
            .RunAsync(AfterEventChoice());

        Assert.False(result.Handled);
        Assert.Empty(result.Input.Clicks);
    }

    private static ChaosModeTask AfterEventChoice()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingEventOptionKey = "获得信用点";
        task.RunState.PendingEventOptionAttempts = 2;
        return task;
    }

    [Fact]
    public void LateRewardIconRouteKeepsPythonRelativeOrder()
    {
        var priorities = ChaosModeTask.GetFrameRoutePriorities().ToDictionary(item => item.Id, item => item.Priority);
        Assert.Equal(495, priorities["event-task-reward-icon"]);
        Assert.True(priorities["skip"] < priorities["event-task-reward-icon"]);
        Assert.True(priorities["event-task-reward-icon"] < priorities["held-cards"]);
    }

    [Fact]
    public async Task NoEventOptionsMeansNotAnEventPage()
    {
        var result = await new EventScene().RunAsync();

        Assert.False(result.Handled);
        Assert.Empty(result.Input.Clicks);
    }

    [Theory]
    [InlineData(0.85, false)]
    [InlineData(0.93, true)]
    public async Task Event9AndEvent10UseTheHigherThreshold(double confidence, bool recognized)
    {
        var scene = new EventScene();
        scene.Features.Add(Box("event9", MiddleX, OptionY, confidence));
        scene.Lines.Add(LineAt("获得信用点", MiddleX, OptionY - 0.11));
        var result = await scene.RunAsync();

        Assert.Equal(recognized, result.Handled);
        if (recognized)
        {
            AssertOptionClicked(result.Input, MiddleX);
        }
        else
        {
            Assert.Empty(result.Input.Clicks);
        }
    }

    [Fact]
    public async Task EventIconsCloserThanTheDedupDistanceKeepTheMoreConfidentOne()
    {
        // 两个图标中心相距 0.10 ＜ 0.207：只保留相似度高的 event2（x 0.60），它上方的描述才是选项。
        var scene = new EventScene();
        scene.Features.Add(Box("event1", 0.50, OptionY, 0.90));
        scene.Features.Add(Box("event2", 0.60, OptionY, 0.97));
        scene.Lines.Add(LineAt("获得信用点", 0.60, OptionY - 0.11, 100));
        var result = await scene.RunAsync();

        AssertOptionClicked(result.Input, 0.60);
        Assert.Contains(result.Logs, log => log.Contains("识别到1个事件选项", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForbiddenOptionIsFilteredOut()
    {
        var scene = new EventScene()
            .Option(LeftX, "获得稀有卡牌")
            .Option(MiddleX, "获得信用点")
            .Forbidden(LeftX);
        var result = await scene.RunAsync(random: new FixedRandom(0));

        Assert.True(result.Handled);
        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("事件选项已被禁止，过滤描述「获得稀有卡牌」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllForbiddenOptionsSkipThisFrame()
    {
        var result = await new EventScene()
            .Option(LeftX, "获得稀有卡牌")
            .Option(MiddleX, "获得信用点")
            .Forbidden(LeftX)
            .Forbidden(MiddleX)
            .RunAsync();

        // 处理器返回 False（Python 同样不选）；路由已认领本帧，所以 RunOnceAsync 仍报告已处理。
        Assert.Empty(result.Input.Clicks);
        Assert.Contains(result.Logs, log => log.Contains("事件任务页面的所有选项均被禁止", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckFeatureWithHighestConfidenceIsClicked()
    {
        var result = await new EventScene()
            .Option(MiddleX, "获得信用点")
            .Feature("check", 0.50, 0.40, 0.85)
            .Feature("check2", 0.70, 0.50, 0.95)
            .RunAsync();

        AssertSingleClick(result.Input, 0.70, 0.50);
    }

    // =====================================================================
    // h.handle_event_task.2（2/3）：精密加工记忆、宝箱类图标、偏上的选项、刷初始卡牌（刷空档已删除）
    // =====================================================================

    [Fact]
    public async Task NotYetVisitedPrecisionMemoryPrefersTheSculptOption()
    {
        var result = await new EventScene()
            .Option(LeftX, "就此离开")
            .Option(MiddleX, "进行精密加工记忆")
            .RunAsync(config: Config(("任务优先级", new[] { "离开" })));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("尚未进入过精密加工记忆", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("雕琢记忆")]
    [InlineData("记忆雕琢")]
    public async Task SculptKeywordsAreMatchedAsContiguousText(string keyword)
    {
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, $"开始{keyword}")
            .RunAsync(random: new FixedRandom(0));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task SculptKeywordIsNotMatchedAsSubsequence()
    {
        // 「雕琢记忆」是「雕琢的记忆」的子序列，但不是连续包含：不走精密加工分支，按任务优先级选。
        var result = await new EventScene()
            .Option(LeftX, "雕琢的记忆")
            .Option(MiddleX, "获得信用点")
            .RunAsync(config: Config(("任务优先级", new[] { "信用点" })));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Theory]
    [InlineData("就此离开")]
    [InlineData("就此離開")]
    [InlineData("事件结束")]
    public async Task VisitedPrecisionMemoryPrefersTheLeaveOption(string leaveText)
    {
        var task = new ChaosModeTask();
        task.RunState.PrecisionMemoryVisited = true;
        var result = await new EventScene()
            .Option(LeftX, "再次雕琢记忆")
            .Option(MiddleX, leaveText)
            .RunAsync(task);

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("已进入过精密加工记忆/雕琢记忆，选择「离开」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VisitedPrecisionMemoryLeavesEvenWhenTheSculptOptionIsStillPending()
    {
        // 从雕琢记忆页回到事件页：上次点的雕琢选项仍在、仍是「已点过」状态，也要选「离开」。
        var first = new ChaosModeTask();
        var firstResult = await new EventScene()
            .Option(LeftX, "离开")
            .Option(MiddleX, "进行精密加工记忆")
            .RunAsync(first);
        AssertOptionClicked(firstResult.Input, MiddleX);
        Assert.NotEqual(string.Empty, first.RunState.PendingEventOptionKey);

        // 还没进过雕琢记忆页面时：同一选项不再点第三次，只等待页面变化。
        var waiting = CarryPendingOption(first);
        var waitingResult = await new EventScene()
            .Option(LeftX, "离开")
            .Option(MiddleX, "进行精密加工记忆")
            .RunAsync(waiting);
        Assert.True(waitingResult.Handled);
        Assert.Empty(waitingResult.Input.Clicks);

        var returned = CarryPendingOption(first);
        returned.RunState.PrecisionMemoryVisited = true;
        var returnedResult = await new EventScene()
            .Option(LeftX, "离开")
            .Option(MiddleX, "进行精密加工记忆")
            .RunAsync(returned);
        AssertOptionClicked(returnedResult.Input, LeftX);
    }

    /// <summary>新任务实例（没有旧的动作会话），只带上一帧点过的事件选项状态。</summary>
    private static ChaosModeTask CarryPendingOption(ChaosModeTask source)
    {
        var task = new ChaosModeTask();
        task.RunState.PendingEventOptionKey = source.RunState.PendingEventOptionKey;
        task.RunState.PendingEventOptionAttempts = source.RunState.PendingEventOptionAttempts;
        return task;
    }

    [Fact]
    public async Task VisitedPrecisionMemoryWithoutLeaveOptionFallsThroughToPriority()
    {
        var task = new ChaosModeTask();
        task.RunState.PrecisionMemoryVisited = true;
        var result = await new EventScene()
            .Option(LeftX, "再次雕琢记忆")
            .Option(MiddleX, "复制一张卡牌")
            .RunAsync(task, Config(("任务优先级", new[] { "复制" })));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public void PrecisionMemoryVisitedIsClearedByEnteringANewNodeAndByResets()
    {
        var state = new ChaosRunState();
        state.PrecisionMemoryVisited = true;
        Assert.True(state.PrecisionMemoryVisited);
        state.NodeCount++;
        Assert.False(state.PrecisionMemoryVisited);

        state.PrecisionMemoryVisited = true;
        state.ResetLayer();
        Assert.False(state.PrecisionMemoryVisited);

        state.PrecisionMemoryVisited = true;
        state.ResetMission();
        Assert.False(state.PrecisionMemoryVisited);
    }

    [Fact]
    public async Task TreasureFeaturesInTheTaskAreaAreClickedTopMostFirst()
    {
        var result = await new EventScene()
            .Option(MiddleX, "复制一张卡牌")
            .Feature("memoryshards", 0.50, 0.40, 0.90)
            .Feature("treasure", 0.30, 0.60, 0.95)
            .Feature("eyes", 0.80, 0.20, 0.75)
            .RunAsync(config: Config(("任务优先级", new[] { "复制" })));

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.80, 0.20);
    }

    [Theory]
    [InlineData(0.72, true)]
    [InlineData(0.69, false)]
    public async Task TreasureBranchUsesThresholdPointSeven(double confidence, bool clicked)
    {
        // 0.72 低于奖励图标分支的 0.75，但达到宝箱类图标分支的 0.7。
        var result = await new EventScene()
            .Option(MiddleX, "复制一张卡牌")
            .Feature("treasure2", 0.40, 0.40, confidence)
            .RunAsync(config: Config(("任务优先级", new[] { "复制" })));

        if (clicked)
        {
            AssertSingleClick(result.Input, 0.40, 0.40);
        }
        else
        {
            AssertOptionClicked(result.Input, MiddleX);
        }
    }

    [Fact]
    public async Task TreasureOutsideTheTaskAreaIsIgnored()
    {
        // y 0.80 超出 (0.084, 0.121)-(0.991, 0.762)。
        var result = await new EventScene()
            .Option(MiddleX, "复制一张卡牌")
            .Feature("data_of_light", 0.40, 0.80, 0.95)
            .RunAsync(config: Config(("任务优先级", new[] { "复制" })));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task UpperOptionIsChosenBeforeInitialRuleBlacklistAndPriority()
    {
        var scene = new EventScene()
            .Option(MiddleX, "复制一张卡牌")
            .Option(LeftX, "获得咒术卡牌", y: 0.90);
        var result = await scene.RunAsync(config: Config(
            ("任务优先级", new[] { "复制" }),
            ("拉黑任务", new[] { "咒术" }),
            ("刷初始卡牌", "剑雨")));

        AssertOptionClicked(result.Input, LeftX, 0.90);
        Assert.Contains(result.Logs, log => log.Contains("检测到Y坐标小于0.925的任务", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitialCardRuleSelectsTheLegendaryCardTask()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "获得传说卡牌1张")
            .RunAsync(config: Config(("任务优先级", new[] { "复制" }), ("刷初始卡牌", "  剑雨  ")));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("刷初始卡牌「剑雨」：选择包含“传说卡牌”的事件任务", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitialCardRuleAcceptsTraditionalGlyphs()
    {
        var result = await new EventScene()
            .Option(LeftX, "複製一張卡牌")
            .Option(MiddleX, "獲得傳說卡牌1張")
            .RunAsync(config: Config(("刷初始卡牌", "剑雨")));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialRuleWithoutTargetTaskOpensMenuThenEscapes(bool stableMode)
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var config = Config(("刷初始卡牌", "剑雨"), ("刷存档主战员", string.Empty));
        var eventResult = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "获得信用点")
            .RunAsync(task, config, input: input, stableMode: stableMode);

        Assert.True(eventResult.Handled);
        AssertSingleClick(input, 0.959, 0.053);
        Assert.Contains(eventResult.Logs, log => log.Contains("未找到包含“传说卡牌”的事件任务", StringComparison.Ordinal));

        // 菜单打开后：escape 路由（Python #79）凭逃脱指令点「逃脱」。
        var menuScene = new EventScene();
        menuScene.Lines.Add(LineAt("逃脱", 0.952, 0.928, 100));
        var menuResult = await menuScene.RunAsync(task, config, input: input, stableMode: stableMode);

        Assert.True(menuResult.Handled);
        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(input.Clicks[1], 0.952, 0.928);
        Assert.True(task.RunState.IsEscaped);
    }

    // 批次 R：「刷空档」按用户决定删除。旧方案里还存着「刷空档 = true」时，第一个节点之前不再
    // 强制选「移除2张」，也不会因为找不到它而打开菜单重开（以下三条由原来的刷空档测试改写）。
    [Fact]
    public async Task LegacyEmptyDeckKeyNoLongerForcesTheRemoveTwoTask()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "移除2张卡牌")
            .RunAsync(config: Config(("任务优先级", new[] { "复制" }), ("刷空档", true)));

        AssertOptionClicked(result.Input, LeftX);
        Assert.DoesNotContain(result.Logs, log => log.Contains("刷空档", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyEmptyDeckKeyNoLongerOpensTheMenu()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "移除1张卡牌")
            .RunAsync(
                config: Config(("刷空档", true), ("移除卡牌列表", new[] { "剑幕" })),
                random: new FixedRandom(1));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.DoesNotContain(result.Input.Clicks, click => IsNear(click, 0.959, 0.053));
    }

    [Fact]
    public async Task InitialCardRuleIgnoresTheLegacyEmptyDeckKey()
    {
        var result = await new EventScene()
            .Option(LeftX, "移除2张卡牌")
            .Option(MiddleX, "获得传说卡牌1张")
            .RunAsync(config: Config(("刷初始卡牌", "剑雨"), ("刷空档", true)));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.DoesNotContain(result.Logs, log => log.Contains("不能同时进行", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public async Task InitialRulesOnlyApplyBeforeTheFirstNode(int nodeCount, int passFinalBossCount)
    {
        var task = new ChaosModeTask();
        task.RunState.NodeCount = nodeCount;
        task.RunState.PassFinalBossCount = passFinalBossCount;
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "获得信用点")
            .RunAsync(task, Config(("任务优先级", new[] { "复制" }), ("刷初始卡牌", "剑雨"), ("刷空档", true)));

        AssertOptionClicked(result.Input, LeftX);
    }

    // =====================================================================
    // h.handle_event_task.3（3/3）：拉黑任务、装备优先级 + 任务优先级、attack_event、随机
    // =====================================================================

    [Fact]
    public async Task BlacklistRemovesOptionsBySubsequenceAndLogsEachOne()
    {
        var result = await new EventScene()
            .Option(LeftX, "获得咒术卡牌")
            .Option(MiddleX, "获得信用点")
            .RunAsync(config: Config(("拉黑任务", new[] { "咒卡" })), random: new FixedRandom(0));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("过滤前2个，过滤后1个", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("已拉黑: 描述: 获得咒术卡牌", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllBlacklistedFallsBackToTheOriginalOptions()
    {
        var result = await new EventScene()
            .Option(LeftX, "获得咒术卡牌")
            .Option(MiddleX, "压力增加")
            .RunAsync(config: Config(("拉黑任务", new[] { "咒术", "压力" })), random: new FixedRandom(1));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("所有任务均被拉黑，兜底使用原列表", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BlankBlacklistItemsAreIgnored()
    {
        var result = await new EventScene()
            .Option(LeftX, "获得咒术卡牌")
            .Option(MiddleX, "获得信用点")
            .RunAsync(config: Config(("拉黑任务", new[] { "", "咒术" })), random: new FixedRandom(0));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task EquipmentPriorityComesBeforeTaskPriority()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "获得拷问工具箱")
            .RunAsync(config: Config(
                ("任务优先级", new[] { "复制" }),
                ("装备2号位优先级", new[] { "拷问工具箱" })));

        AssertOptionClicked(result.Input, MiddleX);
        Assert.Contains(result.Logs, log => log.Contains("优先选择「拷问工具箱」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PriorityKeywordOrderWinsOverOptionOrder()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张卡牌")
            .Option(MiddleX, "信用点增加80")
            .RunAsync(config: Config(("任务优先级", new[] { "信点", "复制" })));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task BlacklistedOptionsAreNotChosenByPriority()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张咒术卡牌")
            .Option(MiddleX, "获得信用点")
            .RunAsync(config: Config(("任务优先级", new[] { "复制" }), ("拉黑任务", new[] { "咒术" })));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task AttackEventIsClickedWhenNoPriorityMatches()
    {
        var task = new ChaosModeTask();
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, "挑战敌人")
            .Feature("attack_event", 0.60, 0.50, 0.97)
            .RunAsync(task);

        AssertSingleClick(result.Input, 0.60, 0.50);
        Assert.Equal(BattleEventPhase.EventSelected, task.RunState.BattleEvent.Phase);
    }

    [Fact]
    public async Task AttackEventBelowPointNineFiveIsIgnored()
    {
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, "挑战敌人")
            .Feature("attack_event", 0.60, 0.50, 0.94)
            .RunAsync(random: new FixedRandom(1));

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task PriorityMatchSkipsAttackEvent()
    {
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, "挑战敌人")
            .Feature("attack_event", 0.60, 0.50, 0.97)
            .RunAsync(config: Config(("任务优先级", new[] { "信用点" })));

        AssertOptionClicked(result.Input, LeftX);
    }

    [Theory]
    [InlineData(0, LeftX)]
    [InlineData(2, RightX)]
    public async Task RandomFallbackUsesTheRunRandom(int pick, double expectedX)
    {
        var result = await new EventScene()
            .Option(LeftX, "获得信用点")
            .Option(MiddleX, "恢复生命值")
            .Option(RightX, "获得稀有卡牌")
            .RunAsync(random: new FixedRandom(pick));

        AssertOptionClicked(result.Input, expectedX);
        Assert.Contains(result.Logs, log => log.Contains("从3个可选任务中随机选择", StringComparison.Ordinal));
    }

    [Fact]
    public void MustPickPriorityKeepsTheCopyDefault()
    {
        var reader = new TaskConfigReader(ChaosModeConfigSchema.Instance);
        // 用户决定保留 C# 原默认值「复制」（Python 已删除这个键）。
        Assert.Equal(new[] { "复制" }, reader.GetStringList("必选任务优先级"));
        Assert.Equal(new[] { "复制", "信用点增加", "移除" }, reader.GetStringList("任务优先级"));
        Assert.Equal(new[] { "咒术卡牌", "压力" }, reader.GetStringList("拉黑任务"));
        Assert.Empty(reader.GetStringList("命运优先级"));
        Assert.Empty(reader.GetStringList("拉黑命运"));
        // 批次 R：「刷空档」已按用户决定删除。
        Assert.False(reader.Contains("刷空档"));
        Assert.False(reader.Contains("刷初始卡牌"));
    }

    [Fact]
    public async Task ConfiguredMustPickPriorityStillBypassesTheBlacklist()
    {
        var result = await new EventScene()
            .Option(LeftX, "复制一张咒术卡牌")
            .Option(MiddleX, "获得拷问工具箱")
            .RunAsync(config: Config(
                ("必选任务优先级", new[] { "复制" }),
                ("拉黑任务", new[] { "咒术" }),
                ("装备2号位优先级", new[] { "拷问工具箱" })));

        AssertOptionClicked(result.Input, LeftX);
    }

    [Fact]
    public async Task StableModeUsesSchemaDefaultsForEventSelection()
    {
        // 稳定模式 + schema 默认值：必选任务优先级「复制」命中即选，无视拉黑「咒术卡牌」。
        var result = await new EventScene()
            .Option(LeftX, "复制一张咒术卡牌")
            .Option(MiddleX, "信用点增加80")
            .RunAsync(config: Config(("刷存档主战员", string.Empty)), stableMode: true);

        AssertOptionClicked(result.Input, LeftX);
    }

    // =====================================================================
    // h.handle_destiny_choice：拉黑命运、命运优先级
    // =====================================================================

    [Fact]
    public async Task DestinyPageIsRecognizedOnlyByThePrompt()
    {
        var result = await new DestinyScene(prompt: null)
            .Slot(1, "掌控", "攻击力提升")
            .RunAsync();

        Assert.False(result.Handled);
        Assert.Empty(result.Input.Clicks);
    }

    [Theory]
    [InlineData("请选择你的命运")]
    [InlineData("請選擇你的命運")]
    [InlineData("選擇您的命運")]
    public async Task DestinyPromptAcceptsBothClients(string prompt)
    {
        var result = await new DestinyScene(prompt)
            .Slot(2, "主宰", "领导力")
            .RunAsync(config: Config(("游戏语言", "繁体中文")));

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.500, 0.630);
    }

    [Fact]
    public async Task DestinyPriorityPicksTheMatchingSlot()
    {
        var result = await ThreeDestinies()
            .RunAsync(config: Config(("命运优先级", new[] { "共情" })));

        AssertSingleClick(result.Input, 0.750, 0.630);
        Assert.Contains(result.Logs, log => log.Contains("命运选项3命中命运优先级「共情」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DestinyPriorityFollowsKeywordOrderAmongAllowedCards()
    {
        // 主宰（2 号）被拉黑：第一个优先级「主宰」没有可选卡，第二个「掌控」选 1 号。
        var result = await ThreeDestinies()
            .RunAsync(config: Config(
                ("拉黑命运", new[] { "领导力" }),
                ("命运优先级", new[] { "主宰", "掌控" })));

        AssertSingleClick(result.Input, 0.250, 0.630);
        Assert.Contains(result.Logs, log => log.Contains("命运选项2命中拉黑命运「领导力」，排除", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DestinyKeywordsDropWhitespaceAndBlankItems()
    {
        var result = await ThreeDestinies()
            .RunAsync(config: Config(("命运优先级", new[] { "", "  ", " 中 立 " })));

        AssertSingleClick(result.Input, 0.750, 0.630);
    }

    [Fact]
    public async Task DestinyKeywordsMatchAsSubsequence()
    {
        var result = await ThreeDestinies()
            .RunAsync(config: Config(("命运优先级", new[] { "主领" })));

        AssertSingleClick(result.Input, 0.500, 0.630);
    }

    [Theory]
    [InlineData(0, 0.250)]
    [InlineData(1, 0.750)]
    public async Task DestinyWithoutPriorityMatchPicksRandomlyAmongAllowed(int pick, double expectedX)
    {
        var result = await ThreeDestinies()
            .RunAsync(config: Config(("拉黑命运", new[] { "主宰" }), ("命运优先级", new[] { "不存在" })), random: new FixedRandom(pick));

        AssertSingleClick(result.Input, expectedX, 0.630);
        Assert.Contains(result.Logs, log => log.Contains("未命中命运优先级，从安全命运中随机选择", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllDestiniesBlacklistedClicksTheSkipText()
    {
        var scene = ThreeDestinies();
        scene.Lines.Add(LineAt("跳过", 0.85, 0.93, 80));
        var result = await scene.RunAsync(config: Config(("拉黑命运", new[] { "掌控", "主宰", "共情" })));

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.85, 0.93);
        Assert.Contains(result.Logs, log => log.Contains("所有命运均命中拉黑命运，点击跳过", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllDestiniesBlacklistedWithoutSkipTextClicksTheFixedPoint()
    {
        var result = await ThreeDestinies()
            .RunAsync(config: Config(("拉黑命运", new[] { "力", "立" })));

        // 「力」命中 1、2 号（攻击力、领导力），「立」命中 3 号（中立）。
        AssertSingleClick(result.Input, 0.762, 0.931);
    }

    [Fact]
    public async Task DestinyFallbackUsesTitleRowWhenSlotsAreEmpty()
    {
        // y 0.477：在兜底标题行 (0.474–0.600) 内、但在三个命运位（y ≥ 0.480）外。
        var scene = new DestinyScene("请选择你的命运");
        scene.Lines.Add(LineAt("命运之选", 0.50, 0.477, 120, 4));
        scene.Lines.Add(LineAt("确认", 0.30, 0.477, 60, 4));
        var result = await scene.RunAsync();

        Assert.True(result.Handled);
        AssertSingleClick(result.Input, 0.50, 0.477);
    }

    [Fact]
    public async Task DestinyWithNothingReadableReturnsFalse()
    {
        var result = await new DestinyScene("请选择你的命运").RunAsync();

        // 处理器返回 False；路由已认领本帧，所以 RunOnceAsync 仍报告已处理。
        Assert.Empty(result.Input.Clicks);
        Assert.Contains(result.Logs, log => log.Contains("命运选择页面未识别到可选命运", StringComparison.Ordinal));
    }

    // =====================================================================
    // h.handle_save_target_member / h.handle_archive_target_member
    // =====================================================================

    [Theory]
    [InlineData("50/100", true)]
    [InlineData("0/100", false)]
    public async Task SaveTargetMemberRequiresNonZeroHp(string hpText, bool opensStatistics)
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var context = CreateContext(
            Ocr(LineAt(hpText, 0.209, 0.040, 60, 20)),
            input,
            Config(("刷存档主战员", "海德玛丽")),
            new ParityFeatureMatcher());

        await task.RunOnceAsync(context, CancellationToken.None);

        if (opensStatistics)
        {
            AssertSingleClick(input, 0.182, 0.081);
        }
        else
        {
            Assert.DoesNotContain(input.Clicks, click => IsNear(click, 0.182, 0.081));
        }
    }

    [Fact]
    public async Task SaveTargetMemberSkipsWhenAlreadySavedOrNotConfigured()
    {
        var saved = new ChaosModeTask();
        saved.RunState.SaveTargetMember = true;
        var savedInput = new RecordingInputSink();
        await saved.RunOnceAsync(
            CreateContext(Ocr(LineAt("50/100", 0.209, 0.040, 60, 20)), savedInput, Config(("刷存档主战员", "海德玛丽")), new ParityFeatureMatcher()),
            CancellationToken.None);
        Assert.Empty(savedInput.Clicks);

        var empty = new ChaosModeTask();
        var emptyInput = new RecordingInputSink();
        await empty.RunOnceAsync(
            CreateContext(Ocr(LineAt("50/100", 0.209, 0.040, 60, 20)), emptyInput, Config(("刷存档主战员", string.Empty)), new ParityFeatureMatcher()),
            CancellationToken.None);
        Assert.Empty(emptyInput.Clicks);
    }

    [Fact]
    public async Task ArchiveClicksTheMoreConfidentMemberInfoFeature()
    {
        var task = new ChaosModeTask();
        var config = Config(("刷存档主战员", "海德玛丽"));
        var input = new RecordingInputSink();
        await task.RunOnceAsync(
            CreateContext(Ocr(LineAt("50/100", 0.209, 0.040, 60, 20)), input, config, new ParityFeatureMatcher()),
            CancellationToken.None);
        AssertSingleClick(input, 0.182, 0.081);

        var statisticsInput = new RecordingInputSink();
        var matcher = new ParityFeatureMatcher(
            Box("memberinfo", 0.030, 0.100, 0.85),
            Box("memberinfo2", 0.040, 0.250, 0.95));
        Assert.True(await task.RunOnceAsync(CreateContext(Ocr(), statisticsInput, config, matcher), CancellationToken.None));

        Assert.Equal(2, statisticsInput.Clicks.Count);
        AssertPoint(statisticsInput.Clicks[0], 0.040, 0.250);
        AssertPoint(statisticsInput.Clicks[1], 0.201, 0.056);
    }

    [Fact]
    public async Task ArchiveWithoutMatchingMemberStillMarksTheAvatarAsTried()
    {
        var task = new ChaosModeTask();
        var config = Config(("刷存档主战员", "海德玛丽"));
        var input = new RecordingInputSink();
        await OpenMemberListAsync(task, config, input);

        var memberInput = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(
            CreateContext(MemberListOcr("菲奥娜", "琳", "茜"), memberInput, config, new ParityFeatureMatcher()),
            CancellationToken.None));

        Assert.True(task.RunState.SaveTargetMember);
        AssertSingleClick(memberInput, 0.960, 0.054);

        // 回到主界面后 #3 不会再打开信息统计页面。
        var mainInput = new RecordingInputSink();
        await task.RunOnceAsync(
            CreateContext(Ocr(LineAt("50/100", 0.209, 0.040, 60, 20)), mainInput, config, new ParityFeatureMatcher()),
            CancellationToken.None);
        Assert.DoesNotContain(mainInput.Clicks, click => IsNear(click, 0.182, 0.081));
    }

    [Fact]
    public async Task ArchiveMatchesNamesByMutualContainment()
    {
        var task = new ChaosModeTask();
        var config = Config(("刷存档主战员", "海德玛丽"));
        await OpenMemberListAsync(task, config, new RecordingInputSink());

        var matcher = new ParityFeatureMatcher();
        var memberInput = new RecordingInputSink();
        // OCR 只认出「海德」也算命中（互相包含），绑定第 3 号主战员。
        Assert.True(await task.RunOnceAsync(
            CreateContext(MemberListOcr("菲奥娜", "琳", "海德"), memberInput, config, matcher),
            CancellationToken.None));

        Assert.True(task.RunState.SaveTargetMember);
        Assert.Equal(TargetMemberAvatarCatalog.Features.Select(feature => feature.Name).Order(), matcher.Registered.Order());
        Assert.All(matcher.RegisteredSources, region => Assert.Equal(new FeatureSearchRegion(0.780, 0.151, 0.848, 0.269), region));
        AssertSingleClick(memberInput, 0.960, 0.054);
    }

    [Fact]
    public async Task ArchiveEntersFromStatisticsPageWithoutTheMainPageStep()
    {
        // Python #17 不要求先经过 #3：本次任务还没取到头像时，直接出现的信息统计页面也会处理。
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var matcher = new ParityFeatureMatcher(Box("memberinfo", 0.030, 0.100, 0.95));
        Assert.True(await task.RunOnceAsync(
            CreateContext(Ocr(), input, Config(("刷存档主战员", "海德玛丽")), matcher),
            CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(input.Clicks[0], 0.030, 0.100);
        AssertPoint(input.Clicks[1], 0.201, 0.056);
    }

    [Fact]
    public async Task FrameBusRoutesTheStatisticsPageToTheArchiveConsumer()
    {
        await using var task = new ChaosModeTask(useFrameDispatchBus: true);
        var input = new RecordingInputSink();
        var matcher = new ParityFeatureMatcher(Box("memberinfo", 0.030, 0.100, 0.95));
        Assert.True(await task.RunOnceAsync(
            CreateContext(Ocr(), input, Config(("刷存档主战员", "海德玛丽")), matcher),
            CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(input.Clicks[0], 0.030, 0.100);
        AssertPoint(input.Clicks[1], 0.201, 0.056);
    }

    [Theory]
    [InlineData("50/100", true)]
    [InlineData("0/100", false)]
    public async Task FrameBusOpensStatisticsOnlyWithNonZeroHp(string hpText, bool opensStatistics)
    {
        await using var task = new ChaosModeTask(useFrameDispatchBus: true);
        var input = new RecordingInputSink();
        await task.RunOnceAsync(
            CreateContext(Ocr(LineAt(hpText, 0.209, 0.040, 60, 20)), input, Config(("刷存档主战员", "海德玛丽")), new ParityFeatureMatcher()),
            CancellationToken.None);

        Assert.Equal(opensStatistics, input.Clicks.Any(click => IsNear(click, 0.182, 0.081)));
    }

    [Fact]
    public async Task ArchiveEntryIsSkippedOnceTheAvatarWasTaken()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        var input = new RecordingInputSink();
        var matcher = new ParityFeatureMatcher(Box("memberinfo", 0.030, 0.100, 0.95));
        await task.RunOnceAsync(
            CreateContext(Ocr(), input, Config(("刷存档主战员", "海德玛丽")), matcher),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task ArchiveWithoutConfiguredTargetOnlyClosesThePage()
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var matcher = new ParityFeatureMatcher(Box("memberinfo", 0.030, 0.100, 0.95));
        Assert.True(await task.RunOnceAsync(
            CreateContext(Ocr(), input, Config(("刷存档主战员", string.Empty)), matcher),
            CancellationToken.None));

        AssertSingleClick(input, 0.960, 0.054);
        Assert.False(task.RunState.SaveTargetMember);
    }

    [Fact]
    public async Task ArchiveMemberListTimeoutMarksTheAvatarAsTried()
    {
        var task = new ChaosModeTask(targetMemberArchiveTimeout: TimeSpan.Zero);
        var config = Config(("刷存档主战员", "海德玛丽"));
        await OpenMemberListAsync(task, config, new RecordingInputSink());

        var input = new RecordingInputSink();
        Assert.True(await task.RunOnceAsync(CreateContext(Ocr(), input, config, new ParityFeatureMatcher()), CancellationToken.None));

        Assert.True(task.RunState.SaveTargetMember);
        AssertSingleClick(input, 0.960, 0.054);
    }

    // ---------------------------------------------------------------- helpers

    private static async Task OpenMemberListAsync(
        ChaosModeTask task,
        IReadOnlyDictionary<string, object> config,
        RecordingInputSink input)
    {
        Assert.True(await task.RunOnceAsync(
            CreateContext(Ocr(LineAt("50/100", 0.209, 0.040, 60, 20)), input, config, new ParityFeatureMatcher()),
            CancellationToken.None));
        Assert.True(await task.RunOnceAsync(
            CreateContext(Ocr(), input, config, new ParityFeatureMatcher(Box("memberinfo", 0.030, 0.100, 0.95))),
            CancellationToken.None));
    }

    private static OcrFrameResult MemberListOcr(string first, string second, string third)
        => Ocr(
            LineAt(first, 0.159, 0.368, 100, 24),
            LineAt(second, 0.432, 0.368, 100, 24),
            LineAt(third, 0.705, 0.369, 100, 24));

    private static DestinyScene ThreeDestinies()
        => new DestinyScene("请选择你的命运")
            .Slot(1, "掌控", "攻击力提升")
            .Slot(2, "主宰", "领导力")
            .Slot(3, "共情", "中立");

    private static IReadOnlyDictionary<string, object> Config(params (string Key, object Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static void AssertOptionClicked(RecordingInputSink input, double iconX, double iconY = OptionY)
    {
        // 点击选项 = 描述区域 (x − 0.119, y − 0.208)-(x + 0.122, y − 0.021) 的中心；C# 连点两次（选中 + 确认）。
        var expectedX = ((iconX - 0.119) + (iconX + 0.122)) / 2;
        var expectedY = ((iconY - 0.208) + (iconY - 0.021)) / 2;
        Assert.Equal(2, input.Clicks.Count);
        Assert.All(input.Clicks, click => AssertPoint(click, expectedX, expectedY));
    }

    private static void AssertSingleClick(RecordingInputSink input, double x, double y)
    {
        var click = Assert.Single(input.Clicks);
        AssertPoint(click, x, y);
    }

    private static void AssertPoint(RelativePoint actual, double x, double y)
    {
        Assert.InRange(actual.X, x - 0.004, x + 0.004);
        Assert.InRange(actual.Y, y - 0.004, y + 0.004);
    }

    private static bool IsNear(RelativePoint actual, double x, double y)
        => Math.Abs(actual.X - x) <= 0.004 && Math.Abs(actual.Y - y) <= 0.004;

    private static FeatureBox Box(string name, double centerX, double centerY, double confidence = 0.99, int width = 40, int height = 20)
        => new(
            name,
            (int)Math.Round((centerX * FrameWidth) - (width / 2d)),
            (int)Math.Round((centerY * FrameHeight) - (height / 2d)),
            width,
            height,
            confidence);

    private static OcrTextLine LineAt(string text, double centerX, double centerY, int width = 160, int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((centerX * FrameWidth) - (width / 2d)),
                (int)Math.Round((centerY * FrameHeight) - (height / 2d)),
                width,
                height));

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), lines.Length == 0 ? 0 : 0.99, lines);

    private static TaskContext CreateContext(
        OcrFrameResult ocr,
        IInputSink input,
        IReadOnlyDictionary<string, object>? config,
        IFeatureMatcher matcher,
        bool stableMode = false)
        => new(
            "event-destiny-parity-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(CreateFrame()),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            taskConfigSchema: stableMode ? ChaosModeConfigSchema.Instance : null,
            featureMatcher: matcher);

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[FrameWidth * FrameHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(FrameWidth, FrameHeight, pixels);
    }

    private sealed record RunResult(bool Handled, RecordingInputSink Input, IReadOnlyList<string> Logs);

    /// <summary>事件任务页面：底部选项（图标 + 上方描述）、其他特征和 OCR 文字。</summary>
    private sealed class EventScene
    {
        public List<FeatureBox> Features { get; } = [];
        public List<OcrTextLine> Lines { get; } = [];

        public EventScene Option(double iconX, string description, double y = OptionY, string feature = "event1")
        {
            Features.Add(Box(feature, iconX, y, 0.96));
            Lines.Add(LineAt(description, iconX, y - 0.11));
            return this;
        }

        public EventScene Feature(string name, double x, double y, double confidence = 0.99)
        {
            Features.Add(Box(name, x, y, confidence));
            return this;
        }

        /// <summary>forbidden_event 搜索区域 (x − 0.131, y − 0.257)-(x − 0.090, y − 0.189) 的中心。</summary>
        public EventScene Forbidden(double iconX, double y = OptionY)
            => Feature("forbidden_event", iconX - 0.1105, y - 0.223);

        public async Task<RunResult> RunAsync(
            ChaosModeTask? task = null,
            IReadOnlyDictionary<string, object>? config = null,
            Random? random = null,
            RecordingInputSink? input = null,
            bool stableMode = false)
        {
            task ??= new ChaosModeTask();
            if (random is not null)
            {
                task.RunState.EventRandom = random;
            }

            input ??= new RecordingInputSink();
            var context = CreateContext(Ocr([.. Lines]), input, config, new ParityFeatureMatcher([.. Features]), stableMode);
            var handled = await task.RunOnceAsync(context, CancellationToken.None);
            return new RunResult(handled, input, context.GetRecentLogs());
        }
    }

    /// <summary>命运选择页面：底部提示 + 三个命运位的名称与效果文字。</summary>
    private sealed class DestinyScene(string? prompt)
    {
        public List<OcrTextLine> Lines { get; } = prompt is null ? [] : [LineAt(prompt, 0.499, 0.932, 220, 28)];

        public DestinyScene Slot(int slot, string name, string effect)
        {
            var x = 0.25 * slot;
            Lines.Add(LineAt(name, x, 0.55, 100));
            Lines.Add(LineAt(effect, x, 0.70, 160));
            return this;
        }

        public async Task<RunResult> RunAsync(
            IReadOnlyDictionary<string, object>? config = null,
            Random? random = null)
        {
            var task = new ChaosModeTask();
            if (random is not null)
            {
                task.RunState.EventRandom = random;
            }

            var input = new RecordingInputSink();
            var context = CreateContext(Ocr([.. Lines]), input, config, new ParityFeatureMatcher());
            var handled = await task.RunOnceAsync(context, CancellationToken.None);
            return new RunResult(handled, input, context.GetRecentLogs());
        }
    }

    /// <summary>random.choice 固定选第 N 个（超出范围时取最后一个）。</summary>
    private sealed class FixedRandom(int pick) : Random
    {
        public override int Next(int maxValue) => Math.Min(pick, maxValue - 1);
    }

    /// <summary>按搜索区域（框中心）和阈值（缺省 0.8，与 TemplateFeatureMatcher 一致）过滤的特征匹配器。</summary>
    private sealed class ParityFeatureMatcher(params FeatureBox[] boxes) : IRuntimeFeatureMatcher
    {
        public List<string> Registered { get; } = [];
        public List<FeatureSearchRegion> RegisteredSources { get; } = [];

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => boxes
                .Where(box => string.Equals(box.FeatureName, featureName, StringComparison.Ordinal))
                .Where(box => box.Confidence >= (threshold ?? 0.8))
                .Where(box => region is not { } searchRegion
                              || (box.CenterX(frame.Width) >= searchRegion.Left
                                  && box.CenterX(frame.Width) <= searchRegion.Right
                                  && box.CenterY(frame.Height) >= searchRegion.Top
                                  && box.CenterY(frame.Height) <= searchRegion.Bottom))
                .ToArray();

        public RuntimeFeatureTemplate RegisterRuntimeTemplate(
            string featureName,
            BgraFrame sourceFrame,
            FeatureSearchRegion sourceRegion,
            FeatureSearchRegion targetRegion)
        {
            Registered.Add(featureName);
            RegisteredSources.Add(sourceRegion);
            return new RuntimeFeatureTemplate(featureName, 2, 2, new byte[16]);
        }

        public void RegisterRuntimeTemplate(string featureName, RuntimeFeatureTemplate template)
        {
        }
    }

    private sealed class StaticFrameSource(BgraFrame frame) : IFrameSource
    {
        // 全局递增：同一个任务跨多个测试上下文连续运行时，帧序号不能回退（任务会丢弃旧帧）。
        private static long _sequence = 1000;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestBgraFrameLease Next() => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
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

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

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
            => ValueTask.CompletedTask;

        public ValueTask ScrollAsync(
            RelativePoint point,
            int wheelNotches,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
