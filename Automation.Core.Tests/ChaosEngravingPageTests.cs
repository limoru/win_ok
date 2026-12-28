using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 B2b：刻印分支的页面级行为——h.handle_equipment（安装/购买装备页的刻印判定、继承描述、专业模式提炼）、
/// h.handle_shop（角标预筛选、类型过滤、拒绝记录、刷新与推迟删卡、删卡门槛/上限）、h.handle_route_selection
/// （第二个Boss房间前的专业模式检查点、第一层Boss后刻印数量）、_finish_only_first_layer 与 #81。
/// 规格：Python tests/test_equipment_free_engraving.py、test_shop_engraving_badge_filter.py、
/// test_engraving_type_filter.py、test_shop_refresh_guard.py、test_shop_remove_card_limits.py、
/// test_first_layer_engraving_check.py、test_pro_mode_review_pause.py、test_unique_equipment.py（刻印部分）。
/// 不用真实截图、不用真实输入。
/// </summary>
public sealed class ChaosEngravingPageTests
{
    private const int Width = 1600;
    private const int Height = 900;
    private const string Crown = "精灵王的金冠";
    private static readonly string[] Keywords = ["己方主动生成5张", "己方主动使敌方的行动计数增加"];
    private const string TopEngravingDesc = "回合结束时，己方主动生成5张牌";
    private const string BetterEngravingDesc = "回合结束时，己方主动生成5张牌，暴击率+6%";
    private const string NoEngravingDesc = "暴击率+6%";
    private const string FreeCrownDesc = "🎆回合开始时，对持有护盾的随机敌人造成固定伤暴击率+6%害100%";

    // ================================================================ h.handle_equipment：安装/购买装备页

    // 安装装备界面右侧 3 名主战员的等级标签（20x20，左上角）。
    private static readonly int[] MemberTagTop = [330, 460, 590];
    private const int MemberTagLeft = 980;
    private static readonly RelativePoint RefinePoint = new(0.65, 0.93);
    private static readonly RelativePoint CancelPoint = new(0.35, 0.93);
    private static readonly RelativePoint PurchasePoint = new(0.65, 0.93);

    private static Dictionary<string, object> EngravingConfig(bool pro = true, bool engraving = true) => new()
    {
        ["刷装备刻印"] = engraving,
        ["装备刻印优先级"] = Keywords,
        ["刷装备刻印信用点下限"] = 150,
        ["刻印专业模式"] = pro,
        ["装备1号位优先级"] = new[] { "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { Crown },
        ["装备3号位优先级"] = new[] { "魔力蓝宝石" },
        ["刷存档主战员"] = "海德玛丽"
    };

    private sealed record InstallPage(string Name, string Description)
    {
        public bool Purchase { get; init; }
        public string Price { get; init; } = "50";
        public string Credit { get; init; } = "500";
        public string[] BottomButtons { get; init; } = ["提炼", "安装"];

        public OcrTextLine[] Extra { get; init; } = [];
    }

    private static (ChaosModeTask Task, TaskContext Context, RecordingInputSink Input) SetupInstall(
        InstallPage page,
        IReadOnlyDictionary<string, object> config,
        params (int Slot, string Name, string Description)[] held)
    {
        var frame = CreateFrame();
        SetQuality(frame, 0.117, 0.409, "史诗");
        var task = new ChaosModeTask();
        task.RunState.EquipmentRandom = new FirstChoiceRandom();
        foreach (var (slot, name, description) in held)
        {
            task.RunState.EquipmentNames[slot] = name;
            task.RunState.EquipmentDescriptions[slot] = description;
            task.RunState.EquipmentQualities[slot] = "史诗";
            // 刷存档主战员（第 1 号）这一位按实时颜色有装备，否则装备页会先把记录清空。
            PaintMemberSlot(frame, 0, slot, "史诗");
        }

        var lines = new List<OcrTextLine>
        {
            LineAt("装备", 0.499, 0.126, 84, 40),
            LineAt("请选择主战员", 0.921, 0.135, 170, 28),
            LineAt(page.Name, 0.343, 0.407, 200, 36),
            LineAt(page.Description, 0.36, 0.58, 300, 30)
        };
        lines.AddRange(page.Extra);
        if (page.Purchase)
        {
            lines.Add(LineAt("取消", CancelPoint.X, CancelPoint.Y, 80));
            lines.Add(LineAt("购买", PurchasePoint.X, PurchasePoint.Y, 80));
            lines.Add(LineAt(page.Price, 0.50, 0.93, 60));
            lines.Add(LineAt(page.Credit, 0.743, 0.05, 60));
        }
        else
        {
            for (var index = 0; index < page.BottomButtons.Length; index++)
            {
                lines.Add(LineAt(page.BottomButtons[index], 0.65 + (0.2 * index), 0.93, 80));
            }
        }

        var features = new Dictionary<string, List<FeatureBox>>
        {
            ["leveltag"] = MemberTagTop
                .Select((top, index) => new FeatureBox("leveltag", MemberTagLeft, top, 20, 20, 0.99 - (index * 0.01)))
                .ToList(),
            ["target_member_tiny"] = [new FeatureBox("target_member_tiny", 1040, MemberTagTop[0] + 3, 20, 20, 0.99)]
        };
        var input = new RecordingInputSink();
        var context = CreateContext(new ClockFrameSource(frame), new SwitchableOcr(Ocr([.. lines])), input, config, new RegionMatcher(features));
        return (task, context, input);
    }

    [Fact]
    public async Task FreeEquipmentWithEngravingIconIsRejectedAndRefinedInProMode()
    {
        var (task, context, input) = SetupInstall(new InstallPage(Crown + "🎆", FreeCrownDesc), EngravingConfig());

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("检测到刻印图标", StringComparison.Ordinal) && log.Contains("角标信息=None", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("非目标刻印", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("刻印专业模式: 免费获得的2号位装备", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, log => log.Contains("优于当前装备", StringComparison.Ordinal));
        AssertSingleClick(input, RefinePoint);
        Assert.Equal(["", "", ""], task.RunState.EquipmentNames);
    }

    [Fact]
    public async Task FreeEquipmentWithoutIconInheritsTheSlotEngraving()
    {
        var (task, context, input) = SetupInstall(
            new InstallPage(Crown, NoEngravingDesc),
            EngravingConfig(),
            (1, "旧装备", TopEngravingDesc));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("通过继承机制安全替换", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("槽位描述继续记录为「" + TopEngravingDesc + "」", StringComparison.Ordinal));
        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal(Crown, task.RunState.EquipmentNames[1]);
        Assert.Equal(TopEngravingDesc, task.RunState.EquipmentDescriptions[1]);
        // 选人确认失败回退时，恢复的是安装前的记录。
        Assert.Equal(TopEngravingDesc, task.RunState.PendingEquipmentInstall!.PreviousDescription);
        Assert.Equal(TopEngravingDesc, task.RunState.PendingEquipmentInstall.Description);
    }

    [Fact]
    public async Task PurchaseWithMissedBadgeButIconIsCancelledAndRemembered()
    {
        var (task, context, input) = SetupInstall(
            new InstallPage(Crown + "🎆", FreeCrownDesc) { Purchase = true },
            EngravingConfig());
        task.RunState.ShopOpenedHasEngraving = false;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("检测到刻印图标", StringComparison.Ordinal) && log.Contains("角标信息=False", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("不满足刻印进展", StringComparison.Ordinal) && log.Contains("放弃购买", StringComparison.Ordinal));
        AssertSingleClick(input, CancelPoint);
        Assert.Equal([Crown], task.RunState.ShopEngravingRejectedNames);
    }

    [Fact]
    public async Task PurchaseWithBadgeAndBetterEngravingIsBoughtAndRecordsTheCandidateDescription()
    {
        var (task, context, input) = SetupInstall(
            new InstallPage(Crown, BetterEngravingDesc) { Purchase = true },
            EngravingConfig());
        task.RunState.ShopOpenedHasEngraving = true;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("检测到刻印图标", StringComparison.Ordinal));
        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(MemberClickPoint(0), input.Clicks[0]);
        AssertPoint(PurchasePoint, input.Clicks[1]);
        Assert.Equal(Crown, task.RunState.EquipmentNames[1]);
        Assert.Equal(BetterEngravingDesc, task.RunState.EquipmentDescriptions[1]);
    }

    [Fact]
    public async Task PurchaseWithoutBadgeOrIconKeepsInheritance()
    {
        var (task, context, input) = SetupInstall(
            new InstallPage(Crown, NoEngravingDesc) { Purchase = true },
            EngravingConfig(),
            (1, "旧装备", TopEngravingDesc));
        task.RunState.ShopOpenedHasEngraving = false;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Contains(context.GetRecentLogs(), log => log.Contains("通过继承机制安全替换", StringComparison.Ordinal));
        AssertPoint(PurchasePoint, input.Clicks[^1]);
        Assert.Equal(TopEngravingDesc, task.RunState.EquipmentDescriptions[1]);
    }

    [Fact]
    public async Task PurchaseBelowTheEngravingCreditFloorIsCancelledWithoutEvaluation()
    {
        var (task, context, input) = SetupInstall(
            new InstallPage(Crown, BetterEngravingDesc) { Purchase = true, Price = "50", Credit = "100" },
            EngravingConfig());
        task.RunState.ShopOpenedHasEngraving = true;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, CancelPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("当前信用点100低于下限150，跳过本次购买评估", StringComparison.Ordinal));
        Assert.Empty(task.RunState.ShopEngravingRejectedNames);
    }

    [Fact]
    public async Task EngravingNormalModeGivesUnwantedFreeEquipmentToAnotherMember()
    {
        // 专业模式关闭：不能推进刻印进展的免费装备按原逻辑给其他主战员（不像未开刷装备刻印时那样直接提炼）。
        var (task, context, input) = SetupInstall(new InstallPage("突击护手", NoEngravingDesc), EngravingConfig(pro: false));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(1));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("随机安装给其他主战员", StringComparison.Ordinal));
        Assert.Equal(["", "", ""], task.RunState.EquipmentNames);
    }

    [Fact]
    public async Task ProModeWithoutRefineButtonFallsBackToTheOriginalAllocation()
    {
        var (task, context, input) = SetupInstall(
            new InstallPage("突击护手", NoEngravingDesc) { BottomButtons = ["安装"] },
            EngravingConfig());

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Contains(context.GetRecentLogs(), log => log.Contains("刻印专业模式: 未找到提炼按钮，回退到原分配逻辑", StringComparison.Ordinal));
        AssertSingleClick(input, MemberClickPoint(1));
    }

    [Fact]
    public async Task NonEngravingInstallAlsoKeepsTheInheritedDescription()
    {
        // Python 在所有模式下都用 resolve_slot_description_after_install 记描述。
        var config = EngravingConfig(pro: false, engraving: false);
        var (task, context, input) = SetupInstall(new InstallPage(Crown, NoEngravingDesc), config, (1, "", "旧描述"));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal(Crown, task.RunState.EquipmentNames[1]);
        Assert.Equal("旧描述", task.RunState.EquipmentDescriptions[1]);
    }

    [Fact]
    public async Task EngravingModeUniqueLimitStillRejectsAndRemembersThePurchase()
    {
        // test_unique_equipment.py::test_second_unique_rejected_in_engraving_mode_purchase：1 号位已是独特装备，
        // 2 号位的独特装备哪怕带目标刻印也不装，并记进刻印拒绝记录。
        var config = EngravingConfig();
        config["装备1号位优先级"] = new[] { "乱世之触" };
        config["装备2号位优先级"] = new[] { "火花面具" };
        var (task, context, input) = SetupInstall(
            new InstallPage("火花面具", "效果 " + TopEngravingDesc) { Purchase = true },
            config,
            (0, "乱世之触", ""));
        task.RunState.EquipmentQualities[0] = "传说";
        task.RunState.ShopOpenedHasEngraving = true;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, CancelPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("独特装备限制", StringComparison.Ordinal));
        Assert.Contains("火花面具", task.RunState.ShopEngravingRejectedNames);
    }

    // ================================================================ h.handle_shop：刻印角标与预筛选

    private static readonly OcrTextRegion RemoveEntryRegion = new(1130, 220, 90, 30); // 含 (0.729, 0.261)
    private static readonly OcrTextRegion SoldOutRegion = new(1140, 245, 80, 25);     // 含 (0.727, 0.286)
    private static readonly OcrTextRegion RemoveCostRegion = new(1135, 275, 45, 25);  // 含 (0.724, 0.319)
    private static readonly OcrTextRegion CreditRegion = new(1250, 35, 50, 25);       // 中心 (0.797, 0.053)
    private static readonly OcrTextRegion FreeRefreshRegion = new(229, 819, 67, 39);  // 中心 (0.164, 0.932)
    private static readonly OcrTextRegion RefreshCountRegion = new(108, 826, 40, 26); // 中心 (0.080, 0.932)
    private static readonly OcrTextRegion RefreshCostRegion = new(290, 826, 28, 26);  // 中心 (0.190, 0.932)
    private static readonly FeatureBox FirstIcon = new("credit_icon", 170, 740, 40, 40, 0.99);
    private static readonly FeatureBox SecondIcon = new("credit_icon", 570, 740, 40, 40, 0.99);
    private static readonly OcrTextRegion FirstNameRegion = new(230, 580, 120, 30);
    private static readonly OcrTextRegion FirstPriceRegion = new(322, 742, 50, 25);
    private static readonly OcrTextRegion SecondNameRegion = new(630, 580, 120, 30);
    private static readonly OcrTextRegion SecondPriceRegion = new(722, 742, 50, 25);

    /// <summary>落在第 <paramref name="icon"/> 个商品格子里的角标匹配框（左上角在格子内）。</summary>
    private static FeatureBox Badge(string type, FeatureBox icon, double confidence)
        => new($"engraving_badge_{type}", icon.X + 20, 600, 42, 43, confidence);

    private static Dictionary<string, object> ShopConfig(params (string Key, object Value)[] extra)
    {
        var config = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["刷装备刻印"] = true,
            ["装备刻印优先级"] = Keywords,
            ["刷装备刻印信用点下限"] = 150,
            ["装备1号位优先级"] = new[] { "蚀化臂铠" },
            ["装备2号位优先级"] = new[] { Crown },
            ["装备3号位优先级"] = new[] { "魔力蓝宝石" },
            ["移除卡牌列表"] = new[] { "a", "b", "c", "d", "e", "f" }
        };
        foreach (var (key, value) in extra)
        {
            config[key] = value;
        }

        return config;
    }

    private static (ChaosModeTask Task, TaskContext Context, RecordingInputSink Input) SetupShop(
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyDictionary<string, object> config,
        IReadOnlyList<FeatureBox>? icons = null,
        params FeatureBox[] badges)
    {
        var features = new Dictionary<string, List<FeatureBox>>(StringComparer.Ordinal)
        {
            ["credit_icon"] = [.. icons ?? []]
        };
        foreach (var badge in badges)
        {
            if (!features.TryGetValue(badge.FeatureName, out var list))
            {
                list = [];
                features[badge.FeatureName] = list;
            }

            list.Add(badge);
        }

        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var input = new RecordingInputSink();
        var context = CreateContext(
            new ClockFrameSource(CreateFrame()),
            new SwitchableOcr(Ocr([.. lines])),
            input,
            config,
            new RegionMatcher(features));
        return (task, context, input);
    }

    private static OcrTextLine[] TwoItemShelf(string first = Crown, string second = "魔力蓝宝石", string credit = "500")
    => [
        Line("售罄", SoldOutRegion),
        Line(credit, CreditRegion),
        Line(first, FirstNameRegion),
        Line("100", FirstPriceRegion),
        Line(second, SecondNameRegion),
        Line("120", SecondPriceRegion)
    ];

    [Fact]
    public async Task ShelfWithoutBadgesOpensNothingAndEndsTheShopVisit()
    {
        var (task, context, input) = SetupShop(TwoItemShelf(), ShopConfig(), [FirstIcon, SecondIcon]);

        // 商店没有可做的事时 HandleShopAsync 返回 false（帧总线可能另有消费者），这里只看动作与状态。
        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("未发现任何角标，本货架没有刻印装备", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains($"装备「{Crown}」未检测到刻印角标，不是刻印装备，跳过", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("本次商店流程结束", StringComparison.Ordinal));
        Assert.False(task.RunState.Shop);
    }

    [Fact]
    public async Task OnlyTheBadgedItemIsOpenedAndTheBadgeIsRemembered()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(),
            [FirstIcon, SecondIcon],
            Badge("light", SecondIcon, 0.93));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, SecondIcon);
        Assert.True(task.RunState.ShopOpenedHasEngraving);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("发现1个角标，关联到商品索引=[2]（第2个=光之刻印）", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("刷装备刻印模式，不按名字过滤", StringComparison.Ordinal));
        Assert.Equal(ChaosRunState.ShopItemKey(1, "魔力蓝宝石"), task.RunState.ShopPendingItem);
    }

    [Fact]
    public async Task BadgedItemIsOpenedEvenWhenItsNameIsNotConfigured()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf("突击护手", "魔力蓝宝石"),
            ShopConfig(),
            [FirstIcon, SecondIcon],
            Badge("dark", FirstIcon, 0.93));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        Assert.True(task.RunState.ShopOpenedHasEngraving);
    }

    [Fact]
    public async Task BorderlineBadgeScoreIsOpenedForTheDescriptionCheck()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(),
            [FirstIcon, SecondIcon],
            Badge("light", FirstIcon, 0.83));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        Assert.False(task.RunState.ShopOpenedHasEngraving);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("有1件落在边界区间（0.80~0.85）", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("角标置信度=0.83 落在边界区间", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NameOnlyItemIsOpenedWhenTheSlotOnlyMissesTheTargetName()
    {
        var (task, context, input) = SetupShop(TwoItemShelf(), ShopConfig(), [FirstIcon, SecondIcon]);
        task.RunState.EquipmentNames[1] = "侦察兵的军靴";
        task.RunState.EquipmentDescriptions[1] = TopEngravingDesc;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        Assert.False(task.RunState.ShopOpenedHasEngraving);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("2号位刻印已达标、只差目标名，点开详情页确认", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("侦察兵的军靴", "")]
    [InlineData(Crown, TopEngravingDesc)]
    public async Task NameOnlyItemIsSkippedWithoutInheritableEngravingOrWhenTheNameAlreadyMatches(string heldName, string heldDescription)
    {
        var (task, context, input) = SetupShop(TwoItemShelf(), ShopConfig(), [FirstIcon, SecondIcon]);
        task.RunState.EquipmentNames[1] = heldName;
        task.RunState.EquipmentDescriptions[1] = heldDescription;

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task OpenedNameOnlyItemIsAcceptedByThePurchasePage()
    {
        // 整链：预筛选放行 → 角标记 False → 购买页按「继承换名」买下，描述保留原刻印。
        var (shopTask, shopContext, shopInput) = SetupShop(TwoItemShelf(), ShopConfig(), [FirstIcon, SecondIcon]);
        shopTask.RunState.EquipmentNames[1] = "侦察兵的军靴";
        shopTask.RunState.EquipmentDescriptions[1] = TopEngravingDesc;
        Assert.True(await shopTask.RunOnceAsync(shopContext, CancellationToken.None));
        AssertClickedIcon(shopInput, FirstIcon);

        var decision = ChaosEngravingLogic.ShouldAssignToTargetMember(
            "侦察兵的军靴",
            TopEngravingDesc,
            Crown,
            NoEngravingDesc,
            [Crown],
            Keywords,
            ChaosEngravingLogic.ResolveCandidateEngravingFlag(shopTask.RunState.ShopOpenedHasEngraving, NoEngravingDesc));
        Assert.True(decision.ShouldInstall, decision.Reason);
        Assert.Contains("继承机制", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LightOnlyTargetSkipsDarkBadgeAndOpensLightBadge()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(("装备刻印优先级", new[] { "友军以能力生成5张" })),
            [FirstIcon, SecondIcon],
            Badge("dark", FirstIcon, 0.95),
            Badge("light", SecondIcon, 0.95));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, SecondIcon);
        Assert.True(task.RunState.ShopOpenedHasEngraving);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains("角标是「暗之刻印」", StringComparison.Ordinal) && log.Contains("不会出目标刻印，跳过", StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("只点开该类型的角标装备", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DarkOnlyTargetSkipsLightBadge()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(("装备刻印优先级", new[] { "自身的安息卡牌伤害量增加25%" })),
            [FirstIcon, SecondIcon],
            Badge("light", FirstIcon, 0.95),
            Badge("dark", SecondIcon, 0.95));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, SecondIcon);
    }

    [Fact]
    public async Task UncertainBadgeTypeIsOpenedForTheDescriptionCheck()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(("装备刻印优先级", new[] { "友军以能力生成5张" })),
            [FirstIcon, SecondIcon],
            Badge("light", FirstIcon, 0.93),
            Badge("dark", FirstIcon, 0.91),
            Badge("light", SecondIcon, 0.95));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("无法确定角标类型", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("尚未收录的新词条", "无法归类到光/暗刻印")]
    [InlineData("光之刻印+1", "光/暗刻印都可能出现")]
    public async Task UndecidedTargetTypeKeepsOpeningAnyBadge(string keyword, string expectedLog)
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(("装备刻印优先级", new[] { keyword })),
            [FirstIcon, SecondIcon],
            Badge("dark", FirstIcon, 0.95),
            Badge("light", SecondIcon, 0.95));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains(expectedLog, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RejectedItemIsSkippedForTheRestOfTheShelfCycle()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(),
            [FirstIcon, SecondIcon],
            Badge("light", FirstIcon, 0.95),
            Badge("light", SecondIcon, 0.95));
        task.RunState.ShopEngravingRejectedNames.Add(Crown);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, SecondIcon);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains($"装备「{Crown}」本次货架周期内已判定不满足刻印进展", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ItemsAreSkippedWhenTheCreditIsBelowTheEngravingFloor()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(credit: "140"),
            ShopConfig(),
            [FirstIcon],
            Badge("light", FirstIcon, 0.95));

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未达到刷装备刻印下限150，购买必被取消，跳过该装备", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShopCardsAreNotFilteredByBadges()
    {
        var cardFeature = new FeatureBox("attack_in_shop", 180, 690, 20, 20, 0.95);
        var (task, context, input) = SetupShop(
            TwoItemShelf("梦之边境", "魔力蓝宝石"),
            ShopConfig(("奖励页卡牌列表", new[] { "梦之边境" })),
            [FirstIcon, SecondIcon]);
        var features = (RegionMatcher)context.FeatureMatcher!;
        features.Add(cardFeature);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        // 卡牌也记录角标结论（没有角标 = False）。
        Assert.False(task.RunState.ShopOpenedHasEngraving);
    }

    [Fact]
    public async Task EngravingOffLeavesTheBadgeConclusionUnknown()
    {
        var (task, context, input) = SetupShop(
            TwoItemShelf(),
            ShopConfig(("刷装备刻印", false)),
            [FirstIcon, SecondIcon],
            Badge("light", SecondIcon, 0.95));
        task.RunState.ShopOpenedHasEngraving = true;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 不按角标：按名字命中 2 号位优先级的「精灵王的金冠」。
        AssertClickedIcon(input, FirstIcon);
        Assert.Null(task.RunState.ShopOpenedHasEngraving);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("刻印角标检测", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreeRefreshClearsTheRejectedNames()
    {
        var (task, context, input) = SetupShop(
            [Line("售罄", SoldOutRegion), Line("500", CreditRegion), Line("免费", FreeRefreshRegion)],
            ShopConfig());
        task.RunState.ShopEngravingRejectedNames.Add(Crown);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.Empty(task.RunState.ShopEngravingRejectedNames);
    }

    // ---------------------------------------------------------------- 刻印模式的付费刷新（test_shop_refresh_guard.py）

    [Theory]
    [InlineData("0/3")]
    [InlineData("U0/3")]
    [InlineData("U 0/3")]
    public async Task ExhaustedRefreshIsNotClickedAndTheVisitEnds(string count)
    {
        var (task, context, input) = SetupShop(
            [Line("售罄", SoldOutRegion), Line("500", CreditRegion), Line(count, RefreshCountRegion), Line("30", RefreshCostRegion)],
            ShopConfig());

        // 商店没有可做的事时 HandleShopAsync 返回 false（帧总线可能另有消费者），这里只看动作与状态。
        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.Shop);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("刷新按钮已变灰，不刷新商店", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AvailableRefreshClicksTheCounterAndUsesTheRealCost()
    {
        var (task, context, input) = SetupShop(
            [Line("售罄", SoldOutRegion), Line("400", CreditRegion), Line("2/3", RefreshCountRegion), Line("30", RefreshCostRegion)],
            ShopConfig());
        task.RunState.ShopEngravingRejectedNames.Add(Crown);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RefreshCountRegion);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("当前信用点400高于下限150，花费30信用点刷新商店", StringComparison.Ordinal));
        Assert.Empty(task.RunState.ShopEngravingRejectedNames);
        Assert.Null(task.RunState.ShopPageSignature);
        Assert.Equal(1, task.RunState.ShopPaidRefreshCount);
    }

    [Fact]
    public async Task CreditNotAboveTheFloorDoesNotRefresh()
    {
        var (task, context, input) = SetupShop(
            [Line("售罄", SoldOutRegion), Line("150", CreditRegion), Line("2/3", RefreshCountRegion), Line("30", RefreshCostRegion)],
            ShopConfig());

        // 商店没有可做的事时 HandleShopAsync 返回 false（帧总线可能另有消费者），这里只看动作与状态。
        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("不满足花费刷新条件（需求下限150，刷新费用30）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingCounterFallsBackToTheCostBox()
    {
        var (task, context, input) = SetupShop(
            [Line("售罄", SoldOutRegion), Line("400", CreditRegion), Line("30", RefreshCostRegion)],
            ShopConfig());

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RefreshCostRegion);
    }

    // ---------------------------------------------------------------- 删卡：推迟、门槛、上限（test_shop_remove_card_limits.py）

    private static OcrTextLine[] RemovalOnly(string? credit = "800", string? cost = "80")
    {
        var lines = new List<OcrTextLine> { Line("移除卡牌", RemoveEntryRegion) };
        if (credit is not null)
        {
            lines.Add(Line(credit, CreditRegion));
        }

        if (cost is not null)
        {
            lines.Add(Line(cost, RemoveCostRegion));
        }

        return [.. lines];
    }

    [Fact]
    public async Task EngravingModeLooksForBadgedEquipmentBeforeRemovingACard()
    {
        var lines = RemovalOnly().Concat([Line(Crown, FirstNameRegion), Line("100", FirstPriceRegion)]).ToArray();
        var (task, context, input) = SetupShop(lines, ShopConfig(), [FirstIcon], Badge("light", FirstIcon, 0.95));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedIcon(input, FirstIcon);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.True(task.RunState.Shop);
    }

    [Fact]
    public async Task DeferredRemovalRunsWhenNothingElseIsLeft()
    {
        var (task, context, input) = SetupShop(RemovalOnly(), ShopConfig());

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RemoveEntryRegion);
        Assert.True(task.RunState.PendingShopRemoval);
    }

    [Theory]
    [InlineData(0, "999", "未配置「商店删卡信用点下限」")]
    [InlineData(500, "500", "未超过「商店删卡信用点下限」500")]
    [InlineData(500, "300", "未超过「商店删卡信用点下限」500")]
    public async Task ProModeCreditFloorBlocksTheRemoval(int floor, string credit, string expectedLog)
    {
        var (task, context, input) = SetupShop(
            RemovalOnly(credit),
            ShopConfig(("刻印专业模式", true), ("商店删卡信用点下限", floor)));

        // 商店没有可做的事时 HandleShopAsync 返回 false（帧总线可能另有消费者），这里只看动作与状态。
        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains(expectedLog, StringComparison.Ordinal) && log.Contains("跳过「移除卡牌」", StringComparison.Ordinal));
        Assert.False(task.RunState.PendingShopRemoval);
    }

    [Fact]
    public async Task ProModeWithoutReadableCreditDoesNotRemove()
    {
        var (task, context, input) = SetupShop(
            RemovalOnly(credit: null),
            ShopConfig(("刻印专业模式", true), ("商店删卡信用点下限", 300)));

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task ProModeCreditAboveTheFloorRemovesACard()
    {
        var (task, context, input) = SetupShop(
            RemovalOnly("800", "80"),
            ShopConfig(("刻印专业模式", true), ("商店删卡信用点下限", 500)));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RemoveEntryRegion);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("足够，点击移除", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CreditFloorOnlyAppliesWhenBothSwitchesAreOn(bool engraving, bool pro)
    {
        var (task, context, input) = SetupShop(
            RemovalOnly("800", "80"),
            ShopConfig(("刷装备刻印", engraving), ("刻印专业模式", pro), ("商店删卡信用点下限", 99999)));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RemoveEntryRegion);
    }

    [Theory]
    [InlineData(null, 2, false)]
    [InlineData(null, 1, true)]
    [InlineData(0, 0, false)]
    [InlineData(-1, 0, false)]
    [InlineData(4, 3, true)]
    public async Task ProModeRemovalLimitComesFromTheConfig(int? limit, int shopRemoved, bool expectRemoval)
    {
        var config = ShopConfig(("刻印专业模式", true), ("商店删卡信用点下限", 100));
        if (limit is int value)
        {
            config["商店删卡次数上限"] = value;
        }

        var (task, context, input) = SetupShop(RemovalOnly("800", "80"), config);
        task.RunState.ShopRemovedCardCount = shopRemoved;
        // 事件/三选一里删掉的卡只算总数，不占商店额度。
        task.RunState.RemovedCardCount = shopRemoved + 3;

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Equal(expectRemoval, task.RunState.PendingShopRemoval);
        if (!expectRemoval)
        {
            Assert.Empty(input.Clicks);
            Assert.Contains(context.GetRecentLogs(), log => log.Contains($"达到商店删卡上限{Math.Max(0, limit ?? 2)}", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task NonProModeKeepsTheFixedLimitOfFive()
    {
        var (task, context, _) = SetupShop(RemovalOnly("800", "80"), ShopConfig(("商店删卡次数上限", 1)));
        task.RunState.ShopRemovedCardCount = 4;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.True(task.RunState.PendingShopRemoval);
    }

    // ================================================================ h.handle_route_selection：第二个Boss房间前（r.pro-mode）

    private static readonly RelativePoint BossPoint = new(0.815, 0.492);
    private static readonly RelativePoint ExitFallbackPoint = new(0.959, 0.050);
    private const string CheckPoint = "第二个Boss房间前@第2层";

    private static Dictionary<string, object> ProModeConfig(bool pro = true) => new()
    {
        ["刷装备刻印"] = true,
        ["刻印专业模式"] = pro,
        ["装备刻印优先级"] = Keywords,
        ["装备1号位优先级"] = new[] { "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { Crown },
        ["装备3号位优先级"] = new[] { "魔力蓝宝石" }
    };

    private sealed class RouteHarness
    {
        public required ChaosModeTask Task { get; init; }
        public required ClockFrameSource Frames { get; init; }
        public required SwitchableOcr Ocr { get; init; }
        public required RecordingInputSink Input { get; init; }
        public required RecordingStopSink Stops { get; init; }
        public required RecordingPauseSink Pauses { get; init; }
        public required IReadOnlyDictionary<string, object> Config { get; init; }
        public List<string> Logs { get; } = [];

        public async Task<bool> FrameAsync(double atSeconds)
        {
            Frames.Offset = TimeSpan.FromSeconds(atSeconds);
            var context = CreateContext(
                Frames,
                Ocr,
                Input,
                Config,
                new RegionMatcher(new Dictionary<string, List<FeatureBox>>
                {
                    ["position"] = [new FeatureBox("position", 624 - 10, 585 - 10, 20, 20, 0.95)]
                }),
                Stops,
                Pauses);
            var handled = await Task.RunOnceAsync(context, CancellationToken.None);
            Logs.AddRange(context.GetRecentLogs());
            return handled;
        }

        /// <summary>
        /// 同一时刻连送 <paramref name="count"/> 帧：C# 帧总线在动作发出后、页面没变化时至少等 5 帧才重新交给处理器
        /// （Python 没有这层等待，逐帧调用 handle_route_selection）。
        /// </summary>
        public async Task FramesAsync(double atSeconds, int count = 6)
        {
            for (var index = 0; index < count; index++)
            {
                await FrameAsync(atSeconds);
            }
        }

        public bool HasLog(string text) => Logs.Any(log => log.Contains(text, StringComparison.Ordinal));
    }

    private static RouteHarness Route(bool qualified, bool exitText = true, int layer = 1, IReadOnlyDictionary<string, object>? config = null)
    {
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = layer;
        string[] names = ["蚀化臂铠", Crown, "魔力蓝宝石"];
        for (var slot = 0; slot < 3; slot++)
        {
            task.RunState.EquipmentQualities[slot] = "史诗";
            if (qualified)
            {
                task.RunState.EquipmentNames[slot] = names[slot];
                task.RunState.EquipmentDescriptions[slot] = TopEngravingDesc;
            }
        }

        var lines = new List<OcrTextLine>();
        if (exitText)
        {
            lines.Add(LineAt("退出", 0.959, 0.050, 60, 26));
        }

        return new RouteHarness
        {
            Task = task,
            Frames = new ClockFrameSource(CreateFrame()),
            Ocr = new SwitchableOcr(Ocr([.. lines])),
            Input = new RecordingInputSink(),
            Stops = new RecordingStopSink(),
            Pauses = new RecordingPauseSink(),
            Config = config ?? ProModeConfig()
        };
    }

    [Fact]
    public async Task QualifiedRunStopsBeforeTheSecondBossAndNeverClicks()
    {
        var route = Route(qualified: true);

        Assert.True(await route.FrameAsync(0));

        Assert.Empty(route.Input.Clicks);
        var stop = Assert.Single(route.Stops.Requests);
        Assert.Contains($"检查点[{CheckPoint}]三个装备位均已达标，已刷出指定存档，停止程序", stop, StringComparison.Ordinal);
        Assert.False(route.HasLog("检测到最终boss节点，点击进入"));
        Assert.True(route.Task.RunState.ReachFinalBoss);
        Assert.Equal(ChaosProModeCheckPointAction.StopForReview, route.Task.RunState.ProModeCheckAction);

        // 之后的帧继续占住路线页：不点 Boss、不重复停止。
        await route.FramesAsync(10);
        Assert.Empty(route.Input.Clicks);
        Assert.Single(route.Stops.Requests);
        Assert.Empty(route.Pauses.Requests);
    }

    [Fact]
    public async Task UnqualifiedRunClicksExitAndDispatchesTheEscape()
    {
        var route = Route(qualified: false);

        Assert.True(await route.FrameAsync(0));

        AssertPoint(ExitFallbackPoint, Assert.Single(route.Input.Clicks));
        Assert.True(route.HasLog($"检查点[{CheckPoint}]未达标（1号位装备名「空」不在目标名列表（蚀化臂铠）里；"));
        Assert.True(route.HasLog("点击退出并逃脱，重开一局"));
        Assert.False(route.HasLog("回退到固定坐标"));
        Assert.Equal(1, route.Task.RunState.ProModeExitClicks);
        Assert.Equal(CheckPoint, route.Task.RunState.ProModeEscapeChecked);
        Assert.Empty(route.Stops.Requests);
    }

    [Fact]
    public async Task UnqualifiedRunWithoutExitTextUsesTheFixedCoordinate()
    {
        var route = Route(qualified: false, exitText: false);

        Assert.True(await route.FrameAsync(0));

        AssertPoint(ExitFallbackPoint, Assert.Single(route.Input.Clicks));
        Assert.True(route.HasLog("右上角未识别到「退出」文本，回退到固定坐标(0.959, 0.050)点击「退出」"));
        Assert.DoesNotContain(route.Input.Clicks, click => IsNear(click, BossPoint));
    }

    [Fact]
    public async Task UnqualifiedRunRetriesExitThenPauses()
    {
        var route = Route(qualified: false);

        Assert.True(await route.FrameAsync(0));
        foreach (var at in new[] { 1.0, 4.0, 8.0, 12.0, 16.0 })
        {
            await route.FramesAsync(at);
        }

        Assert.True(route.Input.Clicks.Count == 3, string.Join("\n", route.Logs));
        Assert.All(route.Input.Clicks, click => AssertPoint(ExitFallbackPoint, click));
        Assert.True(route.HasLog("第2次补点「退出」"));
        Assert.True(route.HasLog("第3次补点「退出」"));
        Assert.True(route.HasLog("已点击「退出」3次仍未离开最终Boss前的路线页面，暂停程序等待人工处理"));
        Assert.Single(route.Pauses.Requests);
        Assert.Equal(CheckPoint, route.Task.RunState.ProModeReviewPaused);
        Assert.False(route.HasLog("检测到最终boss节点，点击进入"));
    }

    [Fact]
    public async Task EscapeConfirmIsClickedWhileTheRoutePageIsStillVisible()
    {
        var route = Route(qualified: false);
        Assert.True(await route.FrameAsync(0));

        route.Ocr.Result = Ocr(LineAt("退出", 0.959, 0.050, 60, 26), LineAt("逃脱", 0.952, 0.928, 90, 26), LineAt("取消", 0.70, 0.928, 90, 26));
        await route.FramesAsync(1);

        Assert.True(route.Input.Clicks.Count == 2, string.Join("\n", route.Logs));
        AssertPoint(new RelativePoint(0.952, 0.928), route.Input.Clicks[1]);
        Assert.True(route.Task.RunState.IsEscaped);
        Assert.Empty(route.Pauses.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task OtherLayersAreNotACheckPoint(int layer)
    {
        var route = Route(qualified: true, layer: layer);

        Assert.True(await route.FrameAsync(0));

        AssertPoint(BossPoint, Assert.Single(route.Input.Clicks));
        Assert.Empty(route.Stops.Requests);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CheckPointNeedsBothSwitches(bool engraving, bool pro)
    {
        var config = ProModeConfig(pro);
        config["刷装备刻印"] = engraving;
        var route = Route(qualified: false, config: config);

        Assert.True(await route.FrameAsync(0));

        AssertPoint(BossPoint, Assert.Single(route.Input.Clicks));
    }

    [Fact]
    public async Task AnyNameSlotOnlyNeedsTheEngravingAtTheCheckPoint()
    {
        var config = ProModeConfig();
        config["装备2号位优先级"] = Array.Empty<string>();
        var route = Route(qualified: true, config: config);
        route.Task.RunState.EquipmentNames[1] = "随便一件";

        Assert.True(await route.FrameAsync(0));

        Assert.Single(route.Stops.Requests);
        Assert.Empty(route.Input.Clicks);
    }

    // ================================================================ r.first-layer-engraving

    private static Dictionary<string, object> FirstLayerConfig(int required = 1, bool enabled = true) => new()
    {
        ["刷装备刻印"] = enabled,
        ["装备刻印优先级"] = Keywords,
        ["第一层Boss后最少刻印数"] = required,
        ["刷存档主战员"] = string.Empty
    };

    [Fact]
    public async Task RoutePageExitsWhenTheFirstLayerEngravingIsShort()
    {
        var route = Route(qualified: false, exitText: false, config: FirstLayerConfig());
        route.Task.RunState.EquipmentDescriptions[1] = "暴击率+6%";

        Assert.True(await route.FrameAsync(0));

        AssertPoint(new RelativePoint(0.959, 0.053), Assert.Single(route.Input.Clicks));
        Assert.Equal(ChaosEngravingLogic.FirstLayerCheckFailed, route.Task.RunState.FirstLayerEngravingCheck);
        Assert.True(route.HasLog("第一层Boss后刻印数量校验: 当前 0 条，要求至少 1 条，不达标，打完第一层Boss后退出重开"));
        Assert.True(route.HasLog("路线选择页面：第一层Boss后刻印数量不达标"));

        // 结果缓存：之后的帧仍退出，但校验日志只写一次。
        await route.FramesAsync(5);
        Assert.True(route.Input.Clicks.Count >= 2);
        Assert.Single(route.Logs, log => log.Contains("第一层Boss后刻印数量校验", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RoutePageKeepsPlayingWhenTheRequirementIsMet()
    {
        var route = Route(qualified: false, exitText: false, config: FirstLayerConfig());
        route.Task.RunState.EquipmentDescriptions[0] = TopEngravingDesc;

        Assert.True(await route.FrameAsync(0));

        AssertPoint(BossPoint, Assert.Single(route.Input.Clicks));
        Assert.Equal(ChaosEngravingLogic.FirstLayerCheckPassed, route.Task.RunState.FirstLayerEngravingCheck);
        Assert.True(route.HasLog("当前 1 条，要求至少 1 条，通过"));
    }

    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(2, 2, false)]
    [InlineData(3, 2, true)]
    [InlineData(3, 3, false)]
    [InlineData(9, 2, true)]   // 配置夹到 3
    public async Task RequirementCountsEveryKeywordHit(int required, int engraved, bool expectExit)
    {
        var route = Route(qualified: false, exitText: false, config: FirstLayerConfig(required));
        string[] descriptions = [TopEngravingDesc, "己方主动使敌方的行动计数增加1点", TopEngravingDesc];
        for (var slot = 0; slot < engraved; slot++)
        {
            route.Task.RunState.EquipmentDescriptions[slot] = descriptions[slot];
        }

        Assert.True(await route.FrameAsync(0));

        AssertPoint(expectExit ? new RelativePoint(0.959, 0.053) : BossPoint, Assert.Single(route.Input.Clicks));
    }

    [Theory]
    [InlineData(1, false, 1, false)] // 没开刷装备刻印
    [InlineData(0, true, 1, false)]  // 配置为 0
    [InlineData(1, true, 0, false)]  // 第一层Boss前
    [InlineData(1, true, 2, false)]  // 第二层Boss后
    [InlineData(1, true, 1, true)]   // 已逃脱
    public async Task FirstLayerCheckDoesNotFire(int required, bool enabled, int layer, bool escaped)
    {
        var route = Route(qualified: false, exitText: false, layer: layer, config: FirstLayerConfig(required, enabled));
        route.Task.RunState.IsEscaped = escaped;

        Assert.True(await route.FrameAsync(0));

        Assert.DoesNotContain(route.Input.Clicks, click => IsNear(click, new RelativePoint(0.959, 0.053)));
        Assert.False(route.HasLog("第一层Boss后刻印数量不达标"));
        var expected = layer == 1 && !escaped ? ChaosEngravingLogic.FirstLayerCheckPassed : string.Empty;
        Assert.Equal(expected, route.Task.RunState.FirstLayerEngravingCheck);
    }

    [Fact]
    public async Task RouteConditionsDoNotFixTheFirstLayerResultBeforeTheBossRewardIsInstalled()
    {
        // C# 每帧都会算 #81 的路由条件；第一层Boss奖励装备页上不能提前把「不达标」缓存下来。
        var config = EngravingConfig();
        config["第一层Boss后最少刻印数"] = 1;
        var (task, context, input) = SetupInstall(
            new InstallPage(Crown, TopEngravingDesc) { Extra = [LineAt("1195/2165", 0.209, 0.040)] },
            config);
        task.RunState.PassFinalBossCount = 1;
        // 头像已保存：不让 Python #3 handle_save_target_member 因为顶部生命值可读先点开信息统计页。
        task.RunState.SaveTargetMember = true;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal(TopEngravingDesc, task.RunState.EquipmentDescriptions[1]);
        Assert.Equal(string.Empty, task.RunState.FirstLayerEngravingCheck);

        // 装上之后回到普通画面：件数已够，不触发退出。
        var plain = CreateContext(
            new ClockFrameSource(CreateFrame()),
            new SwitchableOcr(Ocr(LineAt("1195/2165", 0.209, 0.040))),
            input,
            config,
            new RegionMatcher([]));
        await task.RunOnceAsync(plain, CancellationToken.None);
        Assert.DoesNotContain(input.Clicks, click => IsNear(click, new RelativePoint(0.959, 0.053)));
    }

    [Fact]
    public async Task FirstLayerSettlementExitsOnShortfall()
    {
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = 1;
        var input = new RecordingInputSink();
        var context = CreateContext(
            new ClockFrameSource(CreateFrame()),
            new SwitchableOcr(Ocr(LineAt("结算", 0.552, 0.067, 80))),
            input,
            FirstLayerConfig(),
            new RegionMatcher([]));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertPoint(new RelativePoint(0.959, 0.051), Assert.Single(input.Clicks));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("第一层Boss后刻印数量不达标: 已通关第一层，退出结算页面重开", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FirstLayerSettlementDoesNotExitWhenSatisfied()
    {
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = 1;
        task.RunState.EquipmentDescriptions[2] = TopEngravingDesc;
        var input = new RecordingInputSink();
        var context = CreateContext(
            new ClockFrameSource(CreateFrame()),
            new SwitchableOcr(Ocr(LineAt("结算", 0.552, 0.067, 80))),
            input,
            FirstLayerConfig(),
            new RegionMatcher([]));

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(input.Clicks, click => IsNear(click, new RelativePoint(0.959, 0.051)));
    }

    [Fact]
    public async Task PendingEscapeHandlerExitsOnShortfallThenTheEscapeRouteEscapes()
    {
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = 1;
        var input = new RecordingInputSink();
        var frames = new ClockFrameSource(CreateFrame());
        var ocr = new SwitchableOcr(Ocr(LineAt("1195/2165", 0.209, 0.040)));
        var context = CreateContext(frames, ocr, input, FirstLayerConfig(), new RegionMatcher([]));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        AssertPoint(new RelativePoint(0.959, 0.053), Assert.Single(input.Clicks));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("第一层Boss后刻印数量不达标，触发退出重开", StringComparison.Ordinal));

        ocr.Result = Ocr(LineAt("逃脱", 0.952, 0.928, 100));
        var menu = CreateContext(frames, ocr, input, FirstLayerConfig(), new RegionMatcher([]));
        Assert.True(await task.RunOnceAsync(menu, CancellationToken.None));
        AssertPoint(new RelativePoint(0.952, 0.928), input.Clicks[1]);
        Assert.True(task.RunState.IsEscaped);
    }

    // ================================================================ 状态重置

    [Fact]
    public void EngravingStateIsClearedOnLayerAndMissionReset()
    {
        var state = new ChaosRunState
        {
            FirstLayerEngravingCheck = ChaosEngravingLogic.FirstLayerCheckFailed,
            ShopOpenedHasEngraving = true,
            ProModeEscapeChecked = CheckPoint,
            ProModeReviewPaused = CheckPoint,
            ProModeCheckAction = ChaosProModeCheckPointAction.Escape,
            ProModeExitClicks = 2,
            ProModeExitClickedAt = DateTimeOffset.UtcNow
        };
        state.ShopEngravingRejectedNames.Add(Crown);

        // Python reset_layer_status 不保留任何刻印键。
        state.ResetLayer();

        Assert.Equal(string.Empty, state.FirstLayerEngravingCheck);
        Assert.Null(state.ShopOpenedHasEngraving);
        Assert.Empty(state.ShopEngravingRejectedNames);
        Assert.Equal(string.Empty, state.ProModeEscapeChecked);
        Assert.Equal(string.Empty, state.ProModeReviewPaused);
        Assert.Equal(ChaosProModeCheckPointAction.None, state.ProModeCheckAction);
        Assert.Equal(0, state.ProModeExitClicks);
        Assert.Equal(default, state.ProModeExitClickedAt);

        state.ShopEngravingRejectedNames.Add(Crown);
        state.FirstLayerEngravingCheck = ChaosEngravingLogic.FirstLayerCheckPassed;
        state.ResetMission();
        Assert.Empty(state.ShopEngravingRejectedNames);
        Assert.Equal(string.Empty, state.FirstLayerEngravingCheck);
    }

    // ================================================================ r.shop-badges：真实模板匹配（合成画面）

    [Fact]
    public async Task RealTemplateMatcherFindsThePastedLightBadgeInItsCell()
    {
        // 用 Automation.Vision.Onnx 的 OpenCV 匹配器：PNG 模板经运行时注册，在合成画面（伪随机噪声背景）里找角标。
        var frame = CreateNoiseFrame();
        var light = ChaosEngravingBadgeTemplates.Load(ChaosFeatureAssets.GetDefaultPath())
            .Single(template => template.FeatureName == ChaosEngravingBadgeTemplates.LightFeatureName);
        PasteTemplate(frame, light, SecondIcon.X + 30, 610);
        var inner = new Automation.Vision.Onnx.TemplateFeatureMatcher(Automation.Vision.Onnx.FeatureTemplateCatalog.FromTemplates([]));
        var matcher = new CompositeMatcher(inner, [FirstIcon, SecondIcon]);
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var input = new RecordingInputSink();
        // 真实匹配在机器很忙时可能超过 0.5 秒，点击前的帧龄校验在测试里没法重新截图；把拍摄时间往后放，只测识别结论。
        var context = CreateContext(
            new ClockFrameSource(frame) { Offset = TimeSpan.FromSeconds(30) },
            new SwitchableOcr(Ocr([.. TwoItemShelf()])),
            input,
            ShopConfig(("装备刻印优先级", new[] { "友军以能力生成5张" })),
            matcher);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.True(input.Clicks.Count == 1, string.Join("\n", context.GetRecentLogs()));
        AssertClickedIcon(input, SecondIcon);
        Assert.True(task.RunState.ShopOpenedHasEngraving);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("关联到商品索引=[2]（第2个=光之刻印）", StringComparison.Ordinal));
    }

    // ================================================================ 辅助


    private static void AssertClickedIcon(RecordingInputSink input, FeatureBox icon)
    {
        var click = Assert.Single(input.Clicks);
        AssertPoint(new RelativePoint(icon.CenterX(Width), icon.CenterY(Height)), click);
    }

    private static void AssertClickedCenterOf(RecordingInputSink input, OcrTextRegion region)
    {
        var click = Assert.Single(input.Clicks);
        AssertPoint(new RelativePoint((region.X + (region.Width / 2d)) / Width, (region.Y + (region.Height / 2d)) / Height), click);
    }

    private static (double X, double Y) MemberTagCenter(int member)
        => ((MemberTagLeft + 10) / (double)Width, (MemberTagTop[member] + 10) / (double)Height);

    private static RelativePoint MemberClickPoint(int member) => new(0.756, MemberTagCenter(member).Y);

    private static void PaintMemberSlot(BgraFrame frame, int member, int slot, string quality)
    {
        var (centerX, centerY) = MemberTagCenter(member);
        var probe = ChaosEquipmentLogic.MemberSlotProbePoints(centerX, centerY)[slot];
        SetPixel(frame, probe.EmptyX, probe.EmptyY, 100, 100, 100);
        SetQuality(frame, probe.QualityX, probe.QualityY, quality);
    }

    private static void SetQuality(BgraFrame frame, double x, double y, string quality)
    {
        var (red, green, blue) = quality switch
        {
            "普通" => ((byte)61, (byte)76, (byte)138),
            "史诗" => ((byte)160, (byte)88, (byte)69),
            "传说" => ((byte)200, (byte)200, (byte)200),
            _ => ((byte)15, (byte)15, (byte)15)
        };
        SetPixel(frame, x, y, red, green, blue);
    }

    private static void SetPixel(BgraFrame frame, double x, double y, byte red, byte green, byte blue)
    {
        var px = Math.Clamp((int)Math.Round(x * frame.Width), 0, frame.Width - 1);
        var py = Math.Clamp((int)Math.Round(y * frame.Height), 0, frame.Height - 1);
        var offset = (py * frame.Stride) + (px * 4);
        frame.Pixels[offset] = blue;
        frame.Pixels[offset + 1] = green;
        frame.Pixels[offset + 2] = red;
    }

    private static void AssertSingleClick(RecordingInputSink input, RelativePoint expected)
        => AssertPoint(expected, Assert.Single(input.Clicks));

    private static void AssertPoint(RelativePoint expected, RelativePoint actual)
        => Assert.True(
            IsNear(actual, expected),
            $"点击 ({actual.X:0.000}, {actual.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})。");

    private static bool IsNear(RelativePoint actual, RelativePoint expected)
        => Math.Abs(actual.X - expected.X) <= 0.006 && Math.Abs(actual.Y - expected.Y) <= 0.006;

    private static TaskContext CreateContext(
        IFrameSource frames,
        IOcrProvider ocr,
        IInputSink input,
        IReadOnlyDictionary<string, object>? config,
        IFeatureMatcher matcher,
        ITaskStopRequestSink? stops = null,
        ITaskPauseRequestSink? pauses = null)
        => new(
            "engraving-page-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            frames,
            input,
            taskConfig: config,
            ocr: ocr,
            featureMatcher: matcher,
            stopRequestSink: stops,
            pauseRequestSink: pauses);

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private static OcrTextLine Line(string text, OcrTextRegion region) => new(text, 0.99, region);

    private static OcrTextLine LineAt(string text, double relativeX, double relativeY, int width = 160, int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((relativeX * Width) - (width / 2d)),
                (int)Math.Round((relativeY * Height) - (height / 2d)),
                width,
                height));

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[Width * Height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(Width, Height, pixels);
    }

    private static BgraFrame CreateNoiseFrame()
    {
        var random = new Random(20261224);
        var pixels = new byte[Width * Height * 4];
        random.NextBytes(pixels);
        for (var index = 3; index < pixels.Length; index += 4)
        {
            pixels[index] = 255;
        }

        return new BgraFrame(Width, Height, pixels);
    }

    private static void PasteTemplate(BgraFrame frame, RuntimeFeatureTemplate template, int left, int top)
    {
        for (var y = 0; y < template.Height; y++)
        {
            Array.Copy(
                template.Pixels,
                y * template.Width * 4,
                frame.Pixels,
                ((top + y) * frame.Stride) + (left * 4),
                template.Width * 4);
        }
    }

    /// <summary>装备页的 random.choice 固定选第一个。</summary>
    private sealed class FirstChoiceRandom : Random
    {
        public override int Next(int maxValue) => 0;
    }

    /// <summary>帧拍摄时间 = 现在 + Offset：模拟「过了几秒」又不让点击被判成旧帧。</summary>
    private sealed class ClockFrameSource(BgraFrame frame) : IFrameSource
    {
        private static long _lastSequence = 90_000;

        public TimeSpan Offset { get; set; }

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        private FrameLease Next()
            => new TestLease(frame, DateTimeOffset.Now + Offset, Interlocked.Increment(ref _lastSequence));
    }

    private sealed class TestLease(BgraFrame frame, DateTimeOffset capturedAt, long sequence)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class SwitchableOcr(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Result { get; set; } = result;

        public OcrFrameResult Recognize(BgraFrame frame) => Result;
    }

    /// <summary>
    /// 刻印角标按搜索区域和阈值过滤（左上角在区域内、分数 ≥ 阈值），其余特征原样返回。
    /// </summary>
    private sealed class RegionMatcher(Dictionary<string, List<FeatureBox>> boxes) : IFeatureMatcher
    {
        public void Add(FeatureBox box)
        {
            if (!boxes.TryGetValue(box.FeatureName, out var list))
            {
                list = [];
                boxes[box.FeatureName] = list;
            }

            list.Add(box);
        }

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            if (!boxes.TryGetValue(featureName, out var matches))
            {
                return [];
            }

            if (!featureName.StartsWith("engraving_badge_", StringComparison.Ordinal))
            {
                return matches;
            }

            var area = region ?? FeatureSearchRegion.FullScreen;
            return matches
                .Where(box => box.Confidence >= (threshold ?? 0)
                              && box.X >= Math.Floor(area.Left * frame.Width)
                              && box.X <= Math.Ceiling(area.Right * frame.Width)
                              && box.Y >= Math.Floor(area.Top * frame.Height)
                              && box.Y <= Math.Ceiling(area.Bottom * frame.Height))
                .ToArray();
        }
    }

    /// <summary>信用点图标用固定框，刻印角标交给真实的 OpenCV 模板匹配器（支持运行时注册）。</summary>
    private sealed class CompositeMatcher(
        Automation.Vision.Onnx.TemplateFeatureMatcher inner,
        IReadOnlyList<FeatureBox> creditIcons) : IRuntimeFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => Find(frame, featureName, region, threshold, new FeatureScaleRange(1, 1, 1));

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region,
            double? threshold,
            FeatureScaleRange scales)
            => featureName == "credit_icon"
                ? creditIcons
                : featureName.StartsWith("engraving_badge_", StringComparison.Ordinal)
                    ? inner.Find(frame, featureName, region, threshold, scales)
                    : [];

        public RuntimeFeatureTemplate RegisterRuntimeTemplate(
            string featureName,
            BgraFrame sourceFrame,
            FeatureSearchRegion sourceRegion,
            FeatureSearchRegion targetRegion)
            => inner.RegisterRuntimeTemplate(featureName, sourceFrame, sourceRegion, targetRegion);

        public void RegisterRuntimeTemplate(string featureName, RuntimeFeatureTemplate template)
            => inner.RegisterRuntimeTemplate(featureName, template);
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

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
