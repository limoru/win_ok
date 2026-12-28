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
/// 批次 F1b：路线选择（Python handle_route_selection, utils.py:4554）、休息（handle_rest, utils.py:4875）
/// 以及共用规则 r.map-connections（1/3–3/3）、r.map-route、r.credit-hp ②（血量）的行为测试。
/// 按流程图 h.handle_route_selection(.2)、h.handle_rest 的判断节点逐条断言。
/// 处理器测试的画面为 1600x900；小地图识别的单元测试用 1000x1000，相对坐标与像素一一对应。
/// </summary>
public sealed class ChaosRouteRestParityTests
{
    private const int Width = 1600;
    private const int Height = 900;

    private static readonly string[] EventThenEnemy = ["事件", "小怪"];

    // =====================================================================
    // h.handle_route_selection（1/2）：认页面、节点计数、写状态
    // =====================================================================

    [Fact]
    public async Task RoutePageIsRecognizedByThePositionFeatureAndClicksLeftOfTheNodeIcon()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var context = Context(
            [],
            Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.80 - 0.095, 0.30 - 0.0065);
        Assert.True(task.RunState.EnterNewNode);
        Assert.True(task.RunState.FlashOrRest);
        Assert.Equal("小怪", task.RunState.NodeType);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("更新 node_type 为「小怪」", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("无法接收到梦境号")]
    [InlineData("無法接收到夢境號")]
    public async Task RoutePageIsRecognizedByTheCannotReceiveDreamText(string text)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var context = Context(
            [Line(text, 0.186, 0.850, 300, 30)],
            Matcher(("enemy", Box("enemy", 0.80, 0.30))),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.705, 0.2935);
        Assert.True(task.RunState.EnterNewNode);
    }

    // 合并 B1：Python utils.py:4579 路线页上 _chaos_equipment_escape_due 为真时点右上角菜单退出重开，不点节点。
    [Theory]
    [InlineData("now", 0)]
    [InlineData("after_first_boss", 1)]
    public async Task RoutePageClicksMenuWhenChaosEquipmentEscapeIsDue(string escape, int passedBosses)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.ChaosEquipmentEscape = escape;
        task.RunState.PassFinalBossCount = passedBosses;
        var context = Context(
            [],
            Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.959, 0.053);
        Assert.False(task.RunState.EnterNewNode);
        Assert.False(task.RunState.FlashOrRest);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("刷到的混沌系列装备不是想要的", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("after_first_boss", 0, false)]
    [InlineData("now", 0, true)]
    public async Task RoutePageIgnoresChaosEquipmentEscapeWhenNotDue(string escape, int passedBosses, bool alreadyEscaped)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.ChaosEquipmentEscape = escape;
        task.RunState.PassFinalBossCount = passedBosses;
        task.RunState.IsEscaped = alreadyEscaped;
        var context = Context(
            [],
            Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.80 - 0.095, 0.30 - 0.0065);
        Assert.True(task.RunState.EnterNewNode);
    }

    [Fact]
    public async Task WithoutPositionOrCannotReceiveTextItIsNotTheRoutePage()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        // position 在识别区域外；文字不在 (0.186, 0.850)。
        var context = Context(
            [Line("无法接收到梦境号", 0.50, 0.50, 300, 30)],
            Matcher(("position", Box("position", 0.10, 0.10)), ("enemy", Box("enemy", 0.80, 0.30))),
            input);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.EnterNewNode);
        Assert.Equal(string.Empty, task.RunState.NodeType);
    }

    [Fact]
    public async Task LeavingTheRoutePageCountsExactlyOneNode()
    {
        var task = new ChaosModeTask();
        Assert.True(await task.RunOnceAsync(
            Context([], Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))), new RecordingInputSink()),
            CancellationToken.None));
        Assert.True(task.RunState.EnterNewNode);
        Assert.Equal(0, task.RunState.NodeCount);

        var leftContext = Context([Line("未知页面", 0.5, 0.5, 200, 40)], Matcher(), new RecordingInputSink());
        await task.RunOnceAsync(leftContext, CancellationToken.None);
        Assert.False(task.RunState.EnterNewNode);
        Assert.Equal(1, task.RunState.NodeCount);
        Assert.Contains(leftContext.GetRecentLogs(), log => log.Contains("离开路线选择页面，当前节点计数: 1", StringComparison.Ordinal));

        // a4 否：enter_new_node 已清，不再计数。
        await task.RunOnceAsync(
            Context([Line("未知页面", 0.5, 0.5, 200, 40)], Matcher(), new RecordingInputSink()),
            CancellationToken.None);
        Assert.Equal(1, task.RunState.NodeCount);
    }

    [Fact]
    public async Task StayingOnTheRoutePageDoesNotCountANode()
    {
        var task = new ChaosModeTask();
        task.RunState.EnterNewNode = true;

        await task.RunOnceAsync(
            Context([], Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))), new RecordingInputSink()),
            CancellationToken.None);

        Assert.Equal(0, task.RunState.NodeCount);
        Assert.True(task.RunState.EnterNewNode);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]   // 「进入商店」关闭时不改 shop（Python 只在开启时写 True）
    [InlineData(false, false, false)]
    public async Task EnterShopConfigOnlyEverSetsShopToTrue(bool enterShop, bool shopBefore, bool expectedShop)
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = shopBefore;

        await task.RunOnceAsync(
            Context(
                [],
                Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))),
                new RecordingInputSink(),
                new Dictionary<string, object> { ["进入商店"] = enterShop }),
            CancellationToken.None);

        Assert.Equal(expectedShop, task.RunState.Shop);
    }

    [Fact]
    public async Task RoutePageReopensRestForTheNextNode()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = false;
        task.RunState.RestConsumedThisNode = true;

        await task.RunOnceAsync(
            Context([], Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))), new RecordingInputSink()),
            CancellationToken.None);

        Assert.True(task.RunState.FlashOrRest);
        Assert.False(task.RunState.RestConsumedThisNode);
    }

    // ---------- 关底 boss ----------

    [Fact]
    public async Task NoOrdinaryNodeMeansTheFinalBossAndClicksTheBossNode()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var context = Context([], Matcher(("position", Box("position", 0.39, 0.65))), input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.True(task.RunState.ReachFinalBoss);
        Assert.Equal("boss", task.RunState.NodeType);
        AssertClick(Assert.Single(input.Clicks), 0.815, 0.492);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("检测到最终boss节点，点击进入", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("不暂停", 0, false)]
    [InlineData("1", 0, true)]
    [InlineData("1", 1, false)]
    [InlineData("2", 0, false)]
    [InlineData("2", 1, true)]
    [InlineData(" 2 ", 1, true)]  // Python _get_config_value 去首尾空白
    [InlineData("abc", 0, false)] // int() 失败时忽略，照常进 boss
    [InlineData("1.0", 0, false)]
    public async Task BossAutoPauseOnlyFiresOnTheConfiguredLayer(string pauseConfig, int passedBosses, bool expectPause)
    {
        var input = new RecordingInputSink();
        var pause = new RecordingPauseRequestSink();
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = passedBosses;

        Assert.True(await task.RunOnceAsync(
            Context(
                [],
                Matcher(("position", Box("position", 0.39, 0.65))),
                input,
                new Dictionary<string, object> { ["第几层boss前自动暂停"] = pauseConfig },
                pause: pause),
            CancellationToken.None));

        if (expectPause)
        {
            Assert.Single(pause.Requests);
            Assert.Empty(input.Clicks);
        }
        else
        {
            Assert.Empty(pause.Requests);
            AssertClick(Assert.Single(input.Clicks), 0.815, 0.492);
        }

        Assert.True(task.RunState.ReachFinalBoss);
    }

    // =====================================================================
    // h.handle_route_selection（2/2）：特殊标志、路线优先级、兜底排序键
    // =====================================================================

    [Fact]
    public async Task RightSideSpecialFeatureBelongsToTheNearestNodeAndShopWinsWhenNotListed()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var context = Context(
            [],
            Matcher(
                ("position", Box("position", 0.39, 0.65)),
                ("enemy", Box("enemy", 0.80, 0.30)),
                ("elite", Box("elite", 0.80, 0.60)),
                ("shop", Box("shop", 0.83, 0.57))),
            input,
            Priority("小怪", "精英"));

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal("精英", task.RunState.NodeType);
        AssertClick(Assert.Single(input.Clicks), 0.705, 0.5935);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("特殊特征「shop」分配给「精英」节点", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListedShopUsesItsOwnRank()
    {
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("enemy", Box("enemy", 0.80, 0.30)),
                    ("elite", Box("elite", 0.80, 0.60)),
                    ("shop", Box("shop", 0.80, 0.60))),
                new RecordingInputSink(),
                Priority("小怪", "精英", "商店")),
            CancellationToken.None);

        Assert.Equal("小怪", task.RunState.NodeType);
    }

    [Fact]
    public async Task SettlementSortsAfterUnlistedTypes()
    {
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("settlement", Box("settlement", 0.80, 0.20)),
                    ("elite", Box("elite", 0.80, 0.60))),
                new RecordingInputSink(),
                Priority("小怪")),
            CancellationToken.None);

        // 精英不在列表里 = 列表长度 1；结算 = 列表长度 + 1 = 2。
        Assert.Equal("精英", task.RunState.NodeType);
    }

    // 两个小怪节点 y = 0.30 / 0.60，没有特殊标志时靠上的先选。
    [Theory]
    [InlineData("kalei", 0.60)] // −1：带标志的靠下节点排到前面
    [InlineData("seal", 0.60)]
    [InlineData("hard", 0.30)]  // +1：带标志的靠上节点排到后面，改选靠下的
    public async Task SpecialPriorityBreaksTypeTies(string special, double specialY)
    {
        const double expectedY = 0.60;
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("enemy", Box("enemy", 0.80, 0.30)), ("enemy", Box("enemy", 0.80, 0.60)),
                    (special, Box(special, 0.82, specialY))),
                input,
                Priority("小怪")),
            CancellationToken.None);

        AssertClick(Assert.Single(input.Clicks), 0.705, expectedY - 0.0065);
    }

    [Fact]
    public async Task ScreenPositionBreaksRemainingTiesTopThenLeft()
    {
        var topInput = new RecordingInputSink();
        await new ChaosModeTask().RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("enemy", Box("enemy", 0.80, 0.60)), ("enemy", Box("enemy", 0.85, 0.30))),
                topInput,
                Priority("小怪")),
            CancellationToken.None);
        AssertClick(Assert.Single(topInput.Clicks), 0.85 - 0.095, 0.2935);

        var leftInput = new RecordingInputSink();
        await new ChaosModeTask().RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("enemy", Box("enemy", 0.90, 0.40)), ("enemy", Box("enemy", 0.80, 0.40))),
                leftInput,
                Priority("小怪")),
            CancellationToken.None);
        AssertClick(Assert.Single(leftInput.Clicks), 0.705, 0.3935);
    }

    [Fact]
    public async Task DuplicatePriorityEntriesUseTheLastPosition()
    {
        var task = new ChaosModeTask();

        await task.RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("enemy", Box("enemy", 0.80, 0.60)),
                    ("elite", Box("elite", 0.80, 0.30))),
                new RecordingInputSink(),
                Priority("精英", "小怪", "精英")),
            CancellationToken.None);

        // Python dict 推导式：精英 = 2，小怪 = 1。
        Assert.Equal("小怪", task.RunState.NodeType);
    }

    [Theory]
    [InlineData(0, "精英")]
    [InlineData(1, "小怪")]
    [InlineData(2, "小怪")]
    public async Task EachLayerReadsItsOwnRoutePriority(int passedBosses, string expected)
    {
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = passedBosses;
        var context = Context(
            [],
            Matcher(
                ("position", Box("position", 0.39, 0.65)),
                ("enemy", Box("enemy", 0.80, 0.30)),
                ("elite", Box("elite", 0.80, 0.60))),
            new RecordingInputSink(),
            new Dictionary<string, object>
            {
                [ChaosModeConfig.FirstLayerRoutePriorityKey] = new[] { "精英", "小怪" },
                [ChaosModeConfig.SecondLayerRoutePriorityKey] = new[] { "小怪", "精英" }
            });

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal(expected, task.RunState.NodeType);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains($"第{passedBosses + 1}层路线优先级配置", StringComparison.Ordinal));
    }

    [Fact]
    public void RoutePriorityFallsBackLayerThenLegacyThenDefaultAndTrimsEntries()
    {
        var empty = Array.Empty<string>();
        Assert.Equal(
            ["精英", "小怪"],
            Config(new() { [ChaosModeConfig.FirstLayerRoutePriorityKey] = empty, [ChaosModeConfig.SecondLayerRoutePriorityKey] = new[] { " 精英 ", "小怪" } })
                .GetRoutePriority(0));
        Assert.Equal(
            ["休息"],
            Config(new() { [ChaosModeConfig.FirstLayerRoutePriorityKey] = new[] { "休息" }, [ChaosModeConfig.SecondLayerRoutePriorityKey] = empty })
                .GetRoutePriority(1));
        Assert.Equal(
            ["精英", "商店"],
            Config(new()
                {
                    [ChaosModeConfig.FirstLayerRoutePriorityKey] = empty,
                    [ChaosModeConfig.SecondLayerRoutePriorityKey] = empty,
                    [ChaosModeConfig.LegacyRoutePriorityKey] = new[] { " boss", "shop " }
                })
                .GetRoutePriority(1));
        Assert.Equal(
            ["商店", "休息", "事件", "小怪", "精英"],
            Config(new() { [ChaosModeConfig.FirstLayerRoutePriorityKey] = empty, [ChaosModeConfig.SecondLayerRoutePriorityKey] = empty })
                .GetRoutePriority(0));
    }

    // ---------- 小地图规划与右侧核对 ----------

    [Fact]
    public async Task MinimapPlanIsFollowedWhenTheVisibleNodeMatches()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var context = Context(
            [],
            MapRouteMatcher(("enemy", Box("enemy", 0.80, 0.30)), ("event", Box("event", 0.80, 0.60))),
            input,
            Priority(EventThenEnemy),
            frame: BranchingMinimapFrame());

        await task.RunOnceAsync(context, CancellationToken.None);

        // 兜底排序会选「事件」；小地图整条路线 小怪 → 事件 → 事件 分数更高，下一步是第 1 行的小怪。
        Assert.Equal("小怪", task.RunState.NodeType);
        AssertClick(Assert.Single(input.Clicks), 0.705, 0.2935);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("小地图规划与当前节点识别一致，按规划结果进入", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MinimapPlanTypeMismatchFallsBackToThePriorityOrder()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var context = Context(
            [],
            MapRouteMatcher(("elite", Box("elite", 0.80, 0.30)), ("event", Box("event", 0.80, 0.60))),
            input,
            Priority(EventThenEnemy),
            frame: BranchingMinimapFrame());

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal("事件", task.RunState.NodeType);
        AssertClick(Assert.Single(input.Clicks), 0.705, 0.5935);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("小地图规划与当前节点识别不一致", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MinimapPlanSpecialMismatchFallsBackToThePriorityOrder()
    {
        var task = new ChaosModeTask();
        var context = Context(
            [],
            MapRouteMatcher(
                ("enemy", Box("enemy", 0.80, 0.30)),
                ("event", Box("event", 0.80, 0.60)),
                ("kalei", Box("kalei", 0.82, 0.29))),
            new RecordingInputSink(),
            Priority(EventThenEnemy),
            frame: BranchingMinimapFrame());

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal("事件", task.RunState.NodeType);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("当前节点识别=小怪+[kalei]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MinimapPlanRowBeyondTheVisibleNodesFallsBack()
    {
        var frame = Frame(Width, Height);
        var position = (X: 0.05, Y: 0.75);
        var enemy = (X: 0.12, Y: 0.70);
        var lowerEvent = (X: 0.12, Y: 0.80);
        DrawRelativeLine(frame, position, enemy);
        DrawRelativeLine(frame, position, lowerEvent);
        var matcher = Matcher(
            ("position", Box("position", 0.39, 0.65)),
            ("enemy", Box("enemy", 0.80, 0.30)),
            ("position_in_map", PositionInMapBox(position.X, position.Y)),
            ("enemy_in_map", Box("enemy_in_map", enemy.X, enemy.Y)),
            ("event_in_map", Box("event_in_map", lowerEvent.X, lowerEvent.Y)));
        var input = new RecordingInputSink();
        var context = Context([], matcher, input, Priority(EventThenEnemy), frame: frame);

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        // 规划走第 2 行的事件，但右侧只认出 1 个节点。
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("下一列第2个节点，但当前仅识别到1个节点", StringComparison.Ordinal));
        AssertClick(Assert.Single(input.Clicks), 0.705, 0.2935);
    }

    [Fact]
    public async Task MinimapWithoutCurrentPositionFallsBack()
    {
        var context = Context(
            [],
            Matcher(("position", Box("position", 0.39, 0.65)), ("enemy", Box("enemy", 0.80, 0.30))),
            new RecordingInputSink());

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        Assert.Contains(context.GetRecentLogs(), log => log.Contains("小地图路线规划失败，改用当前节点的路线优先级兜底", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecognizedRouteNodesAreLoggedWithTheirSpecialFeatures()
    {
        var task = new ChaosModeTask();
        var matcher = Matcher(
            ("position", Box("position", 0.39, 0.65)),
            ("enemy", Box("enemy", 0.80, 0.30)),
            ("kalei", Box("kalei", 0.82, 0.30)));
        var context = Context([], matcher, new RecordingInputSink());

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Single(
            context.GetRecentLogs(),
            log => log.Contains("识别到的路线节点: [(小怪, [kalei])]", StringComparison.Ordinal));
    }

    // =====================================================================
    // r.map-connections（1/3）：找节点、去掉已走过的、去重、分列编号
    // =====================================================================

    [Fact]
    public void CurrentPositionAnchorsAtTheTipOfTheDropIcon()
    {
        var map = Recognize(Matcher(("position_in_map", new FeatureBox("position_in_map", 40, 490, 20, 20, 0.99))));

        var current = Assert.Single(map.Nodes);
        Assert.Equal("当前位置", current.Type);
        Assert.Equal(0.5 + (0.02 * 0.36), current.Y, 6);
    }

    [Fact]
    public void NodesLeftOfThePassedLineAreRemoved()
    {
        var map = Recognize(Matcher(
            ("position_in_map", MapBox("position_in_map", 0.30, 0.50)),
            ("elite_in_map", MapBox("elite_in_map", 0.20, 0.30)),
            ("enemy_in_map", MapBox("enemy_in_map", 0.32, 0.30)),   // < 0.30 + 0.027
            ("event_in_map", MapBox("event_in_map", 0.35, 0.30))));

        Assert.Equal(["当前位置", "事件"], map.Nodes.Select(node => node.Type));
    }

    [Fact]
    public void OverlappingTemplateHitsKeepTheMostConfidentNodeAcrossTypes()
    {
        var map = Recognize(Matcher(
            ("enemy_in_map", MapBox("enemy_in_map", 0.50, 0.50, 0.90)),
            ("event_in_map", MapBox("event_in_map", 0.51, 0.50, 0.95)), ("event_in_map", MapBox("event_in_map", 0.54, 0.50, 0.90))));

        Assert.Equal(["事件", "事件"], map.Nodes.Select(node => node.Type));
        Assert.Equal([0.51, 0.54], map.Nodes.Select(node => Math.Round(node.X, 3)));
    }

    [Fact]
    public void NodesAreGroupedIntoColumnsAndNumberedTopToBottom()
    {
        var map = Recognize(Matcher(
            ("enemy_in_map", MapBox("enemy_in_map", 0.100, 0.60)), ("enemy_in_map", MapBox("enemy_in_map", 0.100, 0.40)),
            ("event_in_map", MapBox("event_in_map", 0.112, 0.50)),
            ("elite_in_map", MapBox("elite_in_map", 0.200, 0.50))));

        Assert.Equal([0, 1, 2, 3], map.Nodes.Select(node => node.Id));
        Assert.Equal([1, 2, 3, 1], map.Nodes.Select(node => node.Row));
        Assert.Equal(["小怪", "事件", "小怪", "精英"], map.Nodes.Select(node => node.Type));
    }

    // =====================================================================
    // r.map-connections（2/3）：特殊标志、逐对判定连线
    // =====================================================================

    [Fact]
    public void MapUsesPythonThresholdsForNodesAndSpecialMarks()
    {
        var matcher = Matcher(
            ("event_in_map", MapBox("event_in_map", 0.40, 0.50)),
            ("shop_in_map", MapBox("shop_in_map", 0.40, 0.51, 0.70)));

        var map = Recognize(matcher);

        // 0.70 的商店标志按 Python 阈值 0.65 能找到（原 C# 用 0.85 会漏掉）。
        Assert.Equal(["shop_in_map"], map.Nodes.Single().SpecialFeatures.Select(feature => feature.FeatureName));
        Assert.Contains(("event_in_map", (double?)0.85), matcher.Calls);
        Assert.Contains(("shop_in_map", (double?)0.65), matcher.Calls);
    }

    [Fact]
    public void SpecialMarksInThePassedAreaAreIgnored()
    {
        var map = Recognize(Matcher(
            ("position_in_map", MapBox("position_in_map", 0.30, 0.50)),
            ("event_in_map", MapBox("event_in_map", 0.40, 0.50)),
            ("kalei_in_map", MapBox("kalei_in_map", 0.31, 0.50)), ("kalei_in_map", MapBox("kalei_in_map", 0.40, 0.505))));

        Assert.Empty(map.Nodes.Single(node => node.Type == "当前位置").SpecialFeatures);
        Assert.Single(map.Nodes.Single(node => node.Type == "事件").SpecialFeatures);
    }

    [Fact]
    public void OverlappingSpecialMarksAreDeduplicatedAcrossKinds()
    {
        var map = Recognize(Matcher(
            ("event_in_map", MapBox("event_in_map", 0.40, 0.50)),
            ("shop_in_map", MapBox("shop_in_map", 0.40, 0.505, 0.90)), ("shop_in_map", MapBox("shop_in_map", 0.405, 0.505, 0.80)),
            ("kalei_in_map", MapBox("kalei_in_map", 0.40, 0.51, 0.70))));

        Assert.Equal(["shop_in_map"], map.Nodes.Single().SpecialFeatures.Select(feature => feature.FeatureName));
    }

    [Fact]
    public void SpecialMarkBindsOnlyWithinTheBindingDistance()
    {
        var map = Recognize(Matcher(
            ("event_in_map", MapBox("event_in_map", 0.40, 0.50)), ("event_in_map", MapBox("event_in_map", 0.60, 0.50)),
            ("seal_in_map", MapBox("seal_in_map", 0.40, 0.515)),   // 0.015
            ("hard_in_map", MapBox("hard_in_map", 0.60, 0.53))));  // 0.030：C# 上限 0.02（有意差异，Python 0.035）

        var near = map.Nodes.Single(node => Math.Abs(node.X - 0.40) < 0.001);
        var far = map.Nodes.Single(node => Math.Abs(node.X - 0.60) < 0.001);
        Assert.Equal([("seal_in_map", 1)], near.SpecialFeatures.Select(feature => (feature.FeatureName, feature.Priority)));
        Assert.Empty(far.SpecialFeatures);
    }

    [Fact]
    public void ConnectionsOnlyPointToTheNextColumn()
    {
        var frame = Frame(1000, 1000);
        DrawRelativeLine(frame, (0.10, 0.50), (0.30, 0.50));
        var map = Recognize(
            Matcher(("enemy_in_map", MapBox("enemy_in_map", 0.10, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", 0.20, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", 0.30, 0.50))),
            frame);

        Assert.Equal([1], map.Adjacency[0]);
        Assert.Equal([2], map.Adjacency[1]);
        Assert.Empty(map.Adjacency[2]);
    }

    [Theory]
    [InlineData(0.20, 0.50, true)]
    [InlineData(0.13, 0.50, false)]  // 距离 0.03 ＜ 0.035
    [InlineData(0.30, 0.65, false)]  // 距离 0.25 ＞ 0.21
    [InlineData(0.23, 0.50, false)]  // 横向差 0.13 ＞ 0.125
    public void ConnectionDistanceLimits(double secondX, double secondY, bool expected)
    {
        var frame = Frame(1000, 1000);
        DrawRelativeLine(frame, (0.10, 0.50), (secondX, secondY));
        var map = Recognize(
            Matcher(("enemy_in_map", MapBox("enemy_in_map", 0.10, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", secondX, secondY))),
            frame);

        Assert.Equal(expected, map.Adjacency[0].Contains(1));
    }

    [Theory]
    [InlineData(0.140, false)] // Δx 0.016 ＜ 0.025 且 Δy 0.05 ＞ 0.025：几乎竖直
    [InlineData(0.150, true)]
    public void NearlyVerticalPairsAreNotConnected(double secondX, bool expected)
    {
        var frame = Frame(1000, 1000);
        DrawRelativeLine(frame, (0.124, 0.60), (secondX, 0.65));
        // 0.100 和 0.124 同列（列中心 0.112），0.140 / 0.150 是下一列。
        var map = Recognize(
            Matcher(
                ("enemy_in_map", MapBox("enemy_in_map", 0.100, 0.40)),
                ("enemy_in_map", MapBox("enemy_in_map", 0.124, 0.60)),
                ("enemy_in_map", MapBox("enemy_in_map", secondX, 0.65))),
            frame);

        var from = map.Nodes.Single(node => Math.Abs(node.X - 0.124) < 0.001);
        var to = map.Nodes.Single(node => Math.Abs(node.X - secondX) < 0.001);
        Assert.Equal(expected, map.Adjacency[from.Id].Contains(to.Id));
    }

    // =====================================================================
    // r.map-connections（3/3）：中间节点、中间标志、亮线覆盖率
    // =====================================================================

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ANodeInTheMiddleBlocksTheConnection(bool withMiddleNode, bool expected)
    {
        var frame = Frame(1000, 1000);
        DrawRelativeLine(frame, (0.10, 0.70), (0.14, 0.83));
        var boxes = new List<FeatureBox> { MapBox("enemy_in_map", 0.10, 0.70), MapBox("enemy_in_map", 0.14, 0.83) };
        if (withMiddleNode)
        {
            boxes.Add(MapBox("enemy_in_map", 0.115, 0.75));
        }

        var map = Recognize(Matcher(boxes.Select(box => (box.FeatureName, box)).ToArray()), frame);

        var from = map.Nodes.Single(node => Math.Abs(node.X - 0.10) < 0.001);
        var to = map.Nodes.Single(node => Math.Abs(node.X - 0.14) < 0.001);
        Assert.Equal(expected, map.Adjacency[from.Id].Contains(to.Id));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnUnboundSpecialMarkOnTheLineBlocksTheConnection(bool withMark, bool expected)
    {
        var frame = Frame(1000, 1000);
        DrawRelativeLine(frame, (0.10, 0.50), (0.20, 0.50));
        var matcher = withMark
            ? Matcher(
                ("enemy_in_map", MapBox("enemy_in_map", 0.10, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", 0.20, 0.50)),
                ("kalei_in_map", MapBox("kalei_in_map", 0.15, 0.505)))
            : Matcher(("enemy_in_map", MapBox("enemy_in_map", 0.10, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", 0.20, 0.50)));

        var map = Recognize(matcher, frame);

        Assert.Equal(expected, map.Adjacency[0].Contains(1));
        Assert.All(map.Nodes, node => Assert.Empty(node.SpecialFeatures));
    }

    [Theory]
    [InlineData(1.00, true)]
    [InlineData(0.60, true)]   // 中段 30%–70% 里亮了约 75%
    [InlineData(0.38, false)]  // 中段里只亮约 20%，低于 0.30
    [InlineData(0.00, false)]
    public void BrightLineCoverageDecidesTheConnection(double brightFraction, bool expected)
    {
        var frame = Frame(1000, 1000);
        if (brightFraction > 0)
        {
            DrawRelativeLine(frame, (0.10, 0.50), (0.10 + (0.10 * brightFraction), 0.50));
        }

        var map = Recognize(
            Matcher(("enemy_in_map", MapBox("enemy_in_map", 0.10, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", 0.20, 0.50))),
            frame);

        Assert.Equal(expected, map.Adjacency[0].Contains(1));
    }

    [Fact]
    public void MapDetailsGoToTheDetailLog()
    {
        var frame = Frame(1000, 1000);
        DrawRelativeLine(frame, (0.10, 0.50), (0.20, 0.50));
        var details = new List<string>();

        ChaosMapRecognizer.Recognize(
            frame,
            Matcher(("enemy_in_map", MapBox("enemy_in_map", 0.10, 0.50)), ("enemy_in_map", MapBox("enemy_in_map", 0.20, 0.50))),
            region: FeatureSearchRegion.FullScreen,
            detailLog: details.Add);

        Assert.Contains(details, line => line.StartsWith("小地图节点0: 类型=小怪，第1列第1个", StringComparison.Ordinal));
        Assert.Contains(details, line => line.StartsWith("小地图连接: 节点0 -> 节点1", StringComparison.Ordinal));
        Assert.Contains("小地图有向邻接关系: {0: [1], 1: []}", details);
    }

    // =====================================================================
    // r.map-route：按路线优先级给整条路线打分
    // =====================================================================

    [Fact]
    public void PlannerAcceptsDuplicatePriorityEntriesLikePython()
    {
        var map = Map(
            [MapNode(0, "当前位置", 1), MapNode(1, "小怪", 1), MapNode(2, "精英", 2)],
            (0, [1, 2]));

        var plan = ChaosMapRoutePlanner.FindBestRouteByPriority(map, ["精英", "小怪", "精英"]);

        Assert.NotNull(plan);
        Assert.Equal(1, plan.PriorityWeights["精英"]);
        Assert.Equal(2, plan.PriorityWeights["小怪"]);
        Assert.Equal("小怪", plan.NextNodeType);
    }

    [Fact]
    public void PlannerPrefersTheUpperNextNodeOnFullTies()
    {
        var map = Map(
            [MapNode(0, "当前位置", 1), MapNode(1, "小怪", 2), MapNode(2, "小怪", 1)],
            (0, [1, 2]));

        var plan = ChaosMapRoutePlanner.FindBestRouteByPriority(map, ["小怪"]);

        Assert.NotNull(plan);
        Assert.Equal(1, plan.NextRow);
        Assert.Equal(2, plan.NextNodeId);
    }

    [Fact]
    public void PlannerComparesTypeCountsInPriorityOrderBeforeSpecialScore()
    {
        // 两条路线加权分都是 4：B+B（0,2,0）与 A+C（1,0,1）。从列表第 1 项比起，A 多的那条胜出。
        var map = Map(
            [
                MapNode(0, "当前位置", 1),
                MapNode(1, "B", 1), MapNode(2, "A", 2),
                MapNode(3, "B", 1), MapNode(4, "C", 2)
            ],
            (0, [1, 2]), (1, [3]), (2, [4]));

        var plan = ChaosMapRoutePlanner.FindBestRouteByPriority(map, ["A", "B", "C"]);

        Assert.NotNull(plan);
        Assert.Equal([0, 2, 4], plan.Route);
        Assert.Equal(2, plan.NextRow);
    }

    [Fact]
    public void PlannerAddsNonShopMarksToTheWeightedScore()
    {
        var map = Map(
            [
                MapNode(0, "当前位置", 1),
                MapNode(1, "小怪", 1, new ChaosMapSpecialFeature("hard_in_map", -1), new ChaosMapSpecialFeature("kalei_in_map", 1)),
                MapNode(2, "小怪", 2, new ChaosMapSpecialFeature("seal_in_map", 1), new ChaosMapSpecialFeature("kalei_in_map", 1), new ChaosMapSpecialFeature("hard_in_map", -1))
            ],
            (0, [1, 2]));

        var plan = ChaosMapRoutePlanner.FindBestRouteByPriority(map, ["小怪"]);

        // 节点 1 特殊分 0、节点 2 特殊分 1：加权分 1 vs 2，节点 2 胜出。
        Assert.NotNull(plan);
        Assert.Equal(2, plan.NextNodeId);
        Assert.Equal(1, plan.SpecialPriorityScore);
    }

    [Fact]
    public void PlannerCountsUnlistedShopsWhenScoresTie()
    {
        // 「商店」不在列表：商店加成 = 2 × 2 = 4。B+商店 = 1 + 4 = 5；A → A → B = 5。分数相同时商店数多的胜出。
        var map = Map(
            [
                MapNode(0, "当前位置", 1),
                MapNode(1, "A", 1), MapNode(2, "B", 2, new ChaosMapSpecialFeature("shop_in_map", 1)),
                MapNode(3, "A", 1), MapNode(4, "B", 1)
            ],
            (0, [1, 2]), (1, [3]), (3, [4]));

        var plan = ChaosMapRoutePlanner.FindBestRouteByPriority(map, ["A", "B"]);

        Assert.NotNull(plan);
        Assert.Equal(5, plan.WeightedScore);
        Assert.Equal(1, plan.ShopCount);
        Assert.Equal([0, 2], plan.Route);
        Assert.Equal(["shop_in_map"], plan.NextSpecialFeatures);
    }

    [Fact]
    public void PlannerWithoutAnyNextNodeReturnsAnEmptyNextStep()
    {
        var plan = ChaosMapRoutePlanner.FindBestRouteByPriority(
            Map([MapNode(0, "当前位置", 1), MapNode(1, "小怪", 1)]),
            ["小怪"]);

        Assert.NotNull(plan);
        Assert.Equal([0], plan.Route);
        Assert.Null(plan.NextRow);
        Assert.Null(plan.NextNodeType);
        Assert.Empty(plan.NextSpecialFeatures);
    }

    [Theory]
    [InlineData("shop_in_map", "shop")]
    [InlineData("kalei_in_map", "kalei")]
    [InlineData("seal", "seal")]
    [InlineData("in_map_hard_in_map", "in_map_hard")]
    public void InMapSuffixIsRemovedOnlyAtTheEnd(string name, string expected)
        => Assert.Equal(expected, ChaosModeTask.RemoveInMapSuffix(name));

    // =====================================================================
    // h.handle_rest
    // =====================================================================

    [Fact]
    public async Task SpecialFlashIsClickedBeforeTheRestDecision()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        var context = Context(
            RestLines(),
            Matcher(
                ("rest", RestBox()),
                ("special_flash_luosi", Box("special_flash_luosi", 0.60, 0.50, 60, 70, 0.85)),
                ("special_flash_luosi2", Box("special_flash_luosi2", 0.40, 0.45, 60, 70, 0.90))),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.40, 0.45);
        Assert.False(task.RunState.AwaitingRestConfirmation);
    }

    [Fact]
    public async Task SpecialFlashIsOnlySearchedOnTheRestPage()
    {
        // 有意差异：Python 每帧都找；C# 只在休息页判断成立时找（避免每帧多 3 次半屏模板匹配）。
        var input = new RecordingInputSink();
        var matcher = Matcher(("special_flash_luosi", Box("special_flash_luosi", 0.40, 0.45, 60, 70, 0.90)));

        await new ChaosModeTask().RunOnceAsync(
            Context([Line("未知页面", 0.5, 0.2, 200, 40)], matcher, input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.DoesNotContain(matcher.Calls, call => call.Name.StartsWith("special_flash_luosi", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SpecialFlashOutsideItsRegionIsIgnored()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;

        await task.RunOnceAsync(
            Context(
                RestLines(),
                Matcher(("rest", RestBox()), ("special_flash_luosi3", Box("special_flash_luosi3", 0.10, 0.10))),
                input),
            CancellationToken.None);

        AssertClick(Assert.Single(input.Clicks), 0.267, 0.70);
    }

    [Fact]
    public async Task FreeRestClicksTheRestIconCenter()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;

        Assert.True(await task.RunOnceAsync(Context(RestLines(), Matcher(("rest", RestBox())), input), CancellationToken.None));

        AssertClick(Assert.Single(input.Clicks), 0.267, 0.70);
        Assert.True(task.RunState.AwaitingRestConfirmation);
        Assert.True(task.RunState.FlashOrRest);
    }

    [Theory]
    [InlineData("免費")]
    [InlineData("免|费")] // 两个文字框拼起来（Python _get_region_text 拼接区域文字）
    public async Task FreeTagIsReadFromTheJoinedRegionText(string freeText)
    {
        var lines = freeText.Contains('|', StringComparison.Ordinal)
            ? new[] { Line("免", 0.24, 0.78, 30, 24), Line("费", 0.27, 0.78, 30, 24) }
            : new[] { Line(freeText, 0.25, 0.78) };
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;

        await task.RunOnceAsync(Context(lines, Matcher(("rest", RestBox())), input), CancellationToken.None);

        AssertClick(Assert.Single(input.Clicks), 0.267, 0.70);
    }

    [Fact]
    public async Task RestWithoutTheFreeTagOnlyLogs()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        var context = Context([Line("休息", 0.267, 0.80)], Matcher(("rest", RestBox())), input);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("检测到rest特征，但休息区域未找到「免费」，跳过点击休息", StringComparison.Ordinal));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("休息页当前没有可执行操作", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConsumedRestNodeIsNotReopenedByTheRestPage()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = false;
        task.RunState.RestConsumedThisNode = true;

        await task.RunOnceAsync(Context(RestLines(), Matcher(("rest", RestBox())), input), CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.FlashOrRest);
    }

    [Fact]
    public async Task TaskAttachedMidNodeStillRests()
    {
        // 有意差异（C# 既有）：任务在休息页中途接入时，没看到过路线页也补开本节点的休息。
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = false;

        await task.RunOnceAsync(Context(RestLines(), Matcher(("rest", RestBox())), input), CancellationToken.None);

        AssertClick(Assert.Single(input.Clicks), 0.267, 0.70);
    }

    [Fact]
    public async Task RestConfirmButtonClosesTheNodeForRestAndMeditation()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        Assert.True(await task.RunOnceAsync(Context(RestLines(), Matcher(("rest", RestBox())), new RecordingInputSink()), CancellationToken.None));
        Assert.True(task.RunState.AwaitingRestConfirmation);

        var confirm = Context(
            [Line("确定要休息吗", 0.50, 0.45, 300, 30), Line("确定", 0.58, 0.66), Line("取消", 0.42, 0.66)],
            Matcher(),
            new RecordingInputSink());
        await task.RunOnceAsync(confirm, CancellationToken.None);

        Assert.False(task.RunState.FlashOrRest);
        Assert.True(task.RunState.RestConsumedThisNode);
        Assert.Contains(confirm.GetRecentLogs(), log => log.Contains("flash_or_rest=False", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfirmTextOutsideTheRestConfirmRegionDoesNotCloseTheNode()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        await task.RunOnceAsync(Context(RestLines(), Matcher(("rest", RestBox())), new RecordingInputSink()), CancellationToken.None);

        await task.RunOnceAsync(
            Context([Line("确认", 0.95, 0.92)], Matcher(), new RecordingInputSink()),
            CancellationToken.None);

        Assert.True(task.RunState.FlashOrRest);
        Assert.False(task.RunState.RestConsumedThisNode);
    }

    [Fact]
    public async Task MeditationCostIsTheDigitTextNearestToTheIcon()
    {
        // 「+50」不是纯数字；「600」离图标远（像素距离），但离画面左上角更近。
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        task.RunState.MeditationCards["剑雨"] = true;
        var lines = new[]
        {
            Line("+50", 0.80, 0.62, 50, 24),
            Line("350", 0.80, 0.68, 50, 24),
            Line("600", 0.68, 0.44, 50, 24),
            Line("400", 0.743, 0.054, 50, 24)
        };

        await task.RunOnceAsync(Context(lines, Matcher(("meditate", MeditateBox())), input), CancellationToken.None);

        AssertClick(Assert.Single(input.Clicks), 0.80, 0.60);
    }

    [Theory]
    [InlineData(true, 500, 250, true, true)]
    [InlineData(false, 500, 250, true, false)] // 没有待冥想的卡
    [InlineData(true, 300, 250, true, false)]  // 信用点没超过门槛 300
    [InlineData(true, 500, 500, true, false)]  // 信用点没超过冥想费用
    [InlineData(true, 500, 250, false, false)] // 本节点已休息/冥想过
    public async Task MeditationNeedsPendingCardCreditAndAnOpenNode(
        bool pending,
        int credit,
        int cost,
        bool flashOrRest,
        bool expectMeditate)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = flashOrRest;
        task.RunState.RestConsumedThisNode = !flashOrRest;
        task.RunState.MeditationCards["剑雨"] = pending;

        await task.RunOnceAsync(
            Context(MeditationLines(credit, cost), Matcher(("meditate", MeditateBox())), input),
            CancellationToken.None);

        if (expectMeditate)
        {
            AssertClick(Assert.Single(input.Clicks), 0.80, 0.60);
            Assert.True(task.RunState.AwaitingRestConfirmation);
        }
        else
        {
            Assert.Empty(input.Clicks);
        }
    }

    [Theory]
    [InlineData("abc", 301, true)] // 转整数失败按 300
    [InlineData("abc", 300, false)]
    [InlineData(400, 401, true)]
    [InlineData(400, 400, false)]
    public async Task MeditationCreditThresholdFallsBackTo300(object threshold, int credit, bool expectMeditate)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        task.RunState.MeditationCards["剑雨"] = true;

        await task.RunOnceAsync(
            Context(
                MeditationLines(credit, 100),
                Matcher(("meditate", MeditateBox())),
                input,
                new Dictionary<string, object> { ["多少信用点以上冥想"] = threshold }),
            CancellationToken.None);

        Assert.Equal(expectMeditate ? 1 : 0, input.Clicks.Count);
    }

    [Theory]
    [InlineData("30/100", true)]
    [InlineData("49/99", true)]    // 49.49% 向下取整 49
    [InlineData("50/100", false)]
    [InlineData("0/80", true)]     // 0% 也是读到了
    [InlineData("80/100", false)]
    [InlineData("生命值", false)]  // 没有「数字/数字」：读不到血量，选冥想
    [InlineData("10/0", false)]    // 最大血量 ≤ 0：读不到
    [InlineData(null, false)]      // 这个点没有文字框
    public async Task WhenRestAndMeditationAreBothOpenLowHpRests(string? hpText, bool expectRest)
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        task.RunState.MeditationCards["剑雨"] = true;
        var lines = RestLines().Concat(MeditationLines(500, 250)).ToList();
        if (hpText is not null)
        {
            lines.Add(Line(hpText, 0.209, 0.040, 90, 24));
        }

        var context = Context(lines, Matcher(("rest", RestBox()), ("meditate", MeditateBox())), input);
        await task.RunOnceAsync(context, CancellationToken.None);

        var click = Assert.Single(input.Clicks);
        if (expectRest)
        {
            AssertClick(click, 0.267, 0.70);
        }
        else
        {
            AssertClick(click, 0.80, 0.60);
        }

        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("休息与冥想均可用", StringComparison.Ordinal)
                   && log.Contains(expectRest ? "选择休息" : "选择冥想", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(49, true)]
    [InlineData(50, false)]
    [InlineData(0, true)]
    public void RestIsChosenOnlyBelowHalfHp(int? hp, bool expected)
        => Assert.Equal(expected, ChaosModeTask.ChooseRestWhenBothAvailable(hp));

    [Fact]
    public async Task MeditationConfirmButtonClosesTheNode()
    {
        var task = new ChaosModeTask();
        task.RunState.FlashOrRest = true;
        task.RunState.MeditationCards["剑雨"] = true;
        await task.RunOnceAsync(
            Context(MeditationLines(500, 250), Matcher(("meditate", MeditateBox())), new RecordingInputSink()),
            CancellationToken.None);
        Assert.True(task.RunState.AwaitingRestConfirmation);

        await task.RunOnceAsync(
            Context([Line("確認", 0.58, 0.66), Line("取消", 0.42, 0.66)], Matcher(), new RecordingInputSink()),
            CancellationToken.None);

        Assert.False(task.RunState.FlashOrRest);
    }

    [Fact]
    public async Task DelangShopEntryNeedsTheShopFlag()
    {
        var shopLine = Line("德朗商店", 0.360, 0.138, 160, 34);

        var enterInput = new RecordingInputSink();
        var enterTask = new ChaosModeTask();
        enterTask.RunState.Shop = true;
        enterTask.RunState.ShopRestNodeStateInitialized = true;
        var enterContext = Context([shopLine], Matcher(), enterInput);
        Assert.True(await enterTask.RunOnceAsync(enterContext, CancellationToken.None));
        AssertClick(Assert.Single(enterInput.Clicks), 0.360, 0.138);
        Assert.Contains(enterContext.GetRecentLogs(), log => log.Contains("检测到德朗商店，且 node_status['shop']=True，进入商店", StringComparison.Ordinal));

        var skipInput = new RecordingInputSink();
        var skipTask = new ChaosModeTask();
        skipTask.RunState.ShopRestNodeStateInitialized = true;
        await skipTask.RunOnceAsync(Context([shopLine], Matcher(), skipInput), CancellationToken.None);
        Assert.Empty(skipInput.Clicks);
    }

    [Fact]
    public async Task ShopMarkedNodeDoesNotEnterTheShopWhenEnterShopIsOff()
    {
        // 改回 Python：原 C# 在节点带商店标记时，不看「进入商店」就点固定坐标进商店。
        var task = new ChaosModeTask();
        await task.RunOnceAsync(
            Context(
                [],
                Matcher(
                    ("position", Box("position", 0.39, 0.65)),
                    ("safezone", Box("safezone", 0.80, 0.30)),
                    ("shop", Box("shop", 0.82, 0.30))),
                new RecordingInputSink()),
            CancellationToken.None);
        Assert.Equal("休息", task.RunState.NodeType);
        Assert.False(task.RunState.Shop);

        var input = new RecordingInputSink();
        await task.RunOnceAsync(
            Context([Line("德朗商店", 0.360, 0.138, 160, 34)], Matcher(), input),
            CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    // =====================================================================
    // 辅助方法
    // =====================================================================

    private static IReadOnlyList<OcrTextLine> RestLines()
        => [Line("免费", 0.25, 0.78)];

    private static IReadOnlyList<OcrTextLine> MeditationLines(int credit, int cost)
        => [Line(cost.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.80, 0.68, 50, 24),
            Line(credit.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.743, 0.054, 50, 24)];

    private static FeatureBox RestBox() => Box("rest", 0.267, 0.70, 40, 60, 0.99);

    private static FeatureBox MeditateBox() => Box("meditate", 0.80, 0.60, 60, 70, 0.99);

    private static FeatureBox Box(string name, double centerX, double centerY, int width = 20, int height = 20, double confidence = 0.95)
        => new(
            name,
            (int)Math.Round((centerX * Width) - (width / 2d)),
            (int)Math.Round((centerY * Height) - (height / 2d)),
            width,
            height,
            confidence);

    /// <summary>position_in_map 的连接点在图标下方：按目标连接点反推图标框（Height 900、框高 20）。</summary>
    private static FeatureBox PositionInMapBox(double anchorX, double anchorY)
        => Box("position_in_map", anchorX, anchorY - ((20d / Height) * 0.36));

    /// <summary>1000x1000 画面上的小地图特征框，中心 = 相对坐标 × 1000。</summary>
    private static FeatureBox MapBox(string name, double centerX, double centerY, double confidence = 0.95)
        => new(
            name,
            (int)Math.Round(centerX * 1000) - 5,
            (int)Math.Round(centerY * 1000) - 5,
            10,
            10,
            confidence);

    private static OcrTextLine Line(string text, double centerX, double centerY, int width = 60, int height = 24)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((centerX * Width) - (width / 2d)),
                (int)Math.Round((centerY * Height) - (height / 2d)),
                width,
                height));

    private static void AssertClick(RelativePoint click, double expectedX, double expectedY)
    {
        Assert.InRange(click.X, expectedX - 0.003, expectedX + 0.003);
        Assert.InRange(click.Y, expectedY - 0.004, expectedY + 0.004);
    }

    private static Dictionary<string, object> Priority(params string[] priority)
        => new() { [ChaosModeConfig.FirstLayerRoutePriorityKey] = priority };

    private static ChaosModeConfig Config(Dictionary<string, object> values)
        => new(new TaskConfigReader(ChaosModeConfigSchema.Instance, values));

    private static RegionFeatureMatcher Matcher(params (string Name, FeatureBox Box)[] boxes)
        => new(boxes
            .GroupBy(item => item.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<FeatureBox>)group.Select(item => item.Box).ToArray(), StringComparer.Ordinal));



    /// <summary>
    /// 小地图（1600x900）：当前位置 → 第 1 行小怪 → 事件 → 事件；当前位置 → 第 2 行事件（走到头）。
    /// 只画这四条亮线。
    /// </summary>
    private static BgraFrame BranchingMinimapFrame()
    {
        var frame = Frame(Width, Height);
        DrawRelativeLine(frame, (0.05, 0.75), (0.12, 0.70));
        DrawRelativeLine(frame, (0.05, 0.75), (0.12, 0.80));
        DrawRelativeLine(frame, (0.12, 0.70), (0.19, 0.70));
        DrawRelativeLine(frame, (0.19, 0.70), (0.26, 0.70));
        return frame;
    }

    private static RegionFeatureMatcher MapRouteMatcher(params (string Name, FeatureBox Box)[] rightSide)
    {
        var boxes = new List<(string Name, FeatureBox Box)>
        {
            ("position", Box("position", 0.39, 0.65)),
            ("position_in_map", PositionInMapBox(0.05, 0.75)),
            ("enemy_in_map", Box("enemy_in_map", 0.12, 0.70)),
            ("event_in_map", Box("event_in_map", 0.12, 0.80)),
            ("event_in_map", Box("event_in_map", 0.19, 0.70)),
            ("event_in_map", Box("event_in_map", 0.26, 0.70))
        };
        boxes.AddRange(rightSide);
        return Matcher(boxes.ToArray());
    }

    private static ChaosMapInfo Recognize(IFeatureMatcher matcher, BgraFrame? frame = null)
        => ChaosMapRecognizer.Recognize(frame ?? Frame(1000, 1000), matcher, region: FeatureSearchRegion.FullScreen);

    private static ChaosMapNode MapNode(int id, string type, int row, params ChaosMapSpecialFeature[] specials)
        => new(id, type, row, 0, 0, specials);

    private static ChaosMapInfo Map(ChaosMapNode[] nodes, params (int From, int[] To)[] edges)
    {
        var adjacency = nodes.ToDictionary(node => node.Id, _ => (IReadOnlyList<int>)Array.Empty<int>());
        foreach (var (from, to) in edges)
        {
            adjacency[from] = to;
        }

        return new ChaosMapInfo(nodes, adjacency);
    }

    private static BgraFrame Frame(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 3; index < pixels.Length; index += 4)
        {
            pixels[index] = 255;
        }

        return new BgraFrame(width, height, pixels);
    }

    private static void DrawRelativeLine(BgraFrame frame, (double X, double Y) from, (double X, double Y) to)
    {
        var startX = from.X * frame.Width;
        var startY = from.Y * frame.Height;
        var endX = to.X * frame.Width;
        var endY = to.Y * frame.Height;
        var steps = (int)Math.Ceiling(Math.Max(Math.Abs(endX - startX), Math.Abs(endY - startY)));
        for (var step = 0; step <= steps; step++)
        {
            var progress = steps == 0 ? 0 : (double)step / steps;
            var x = (int)Math.Round(startX + ((endX - startX) * progress));
            var y = (int)Math.Round(startY + ((endY - startY) * progress));
            if (x < 0 || x >= frame.Width || y < 0 || y >= frame.Height)
            {
                continue;
            }

            var offset = (y * frame.Stride) + (x * 4);
            frame.Pixels[offset] = 255;
            frame.Pixels[offset + 1] = 255;
            frame.Pixels[offset + 2] = 255;
        }
    }

    private static TaskContext Context(
        IEnumerable<OcrTextLine> lines,
        IFeatureMatcher matcher,
        RecordingInputSink input,
        IReadOnlyDictionary<string, object>? config = null,
        BgraFrame? frame = null,
        ITaskPauseRequestSink? pause = null)
    {
        var ocrLines = lines.ToArray();
        var ocr = new OcrFrameResult(string.Join(" ", ocrLines.Select(line => line.Text)), ocrLines.Length == 0 ? 0 : 0.99, ocrLines);
        return new TaskContext(
            "route-rest-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(frame ?? Frame(Width, Height)),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            featureMatcher: matcher,
            pauseRequestSink: pause);
    }

    /// <summary>按搜索区域（框中心在区域内）和阈值过滤的特征替身，并记录每次调用的阈值。</summary>
    private sealed class RegionFeatureMatcher(IReadOnlyDictionary<string, IReadOnlyList<FeatureBox>> boxes) : IFeatureMatcher
    {
        public List<(string Name, double? Threshold)> Calls { get; } = [];

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            Calls.Add((featureName, threshold));
            if (!boxes.TryGetValue(featureName, out var matches))
            {
                return [];
            }

            return matches
                .Where(box => region is null || Contains(region, box, frame))
                .Where(box => threshold is null || box.Confidence >= threshold.Value)
                .ToArray();
        }

        private static bool Contains(FeatureSearchRegion region, FeatureBox box, BgraFrame frame)
        {
            var centerX = box.CenterX(frame.Width);
            var centerY = box.CenterY(frame.Height);
            return centerX >= region.Left
                   && centerX <= region.Right
                   && centerY >= region.Top
                   && centerY <= region.Bottom;
        }
    }

    private sealed class StaticFrameSource(BgraFrame frame) : IFrameSource
    {
        private static long _lastSequence = 50_000;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        private FrameLease Next()
            => new TestBgraFrameLease(frame, DateTimeOffset.Now, Interlocked.Increment(ref _lastSequence));
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, DateTimeOffset capturedAt, long sequence)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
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

    private sealed class RecordingPauseRequestSink : ITaskPauseRequestSink
    {
        public List<string> Requests { get; } = [];

        public bool RequestPause(string sessionId, string reason)
        {
            Requests.Add(reason);
            return true;
        }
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
