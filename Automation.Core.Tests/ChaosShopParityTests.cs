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
/// 批次 F1a：德朗商店（Python handle_shop, utils.py:5402）非刻印分支、通用「移除」（handle_remove,
/// utils.py:3925）、三选一移除（handle_three_choice_card_remove, utils.py:3947）以及共用规则
/// r.credit-hp（信用点）、r.neutral-cards、r.removal-records 的行为测试。按流程图判断节点逐条断言。
/// 画面 1600x900；坐标都按 Python 的相对坐标换算。
/// </summary>
public sealed class ChaosShopParityTests
{
    private const int Width = 1600;
    private const int Height = 900;

    // ---------- 页面上各元素的文字框（像素） ----------
    private static readonly OcrTextRegion RemoveEntryRegion = new(1130, 220, 90, 30); // 含 (0.729, 0.261)
    private static readonly OcrTextRegion SoldOutRegion = new(1140, 245, 80, 25);     // 含 (0.727, 0.286)
    private static readonly OcrTextRegion RemoveCostRegion = new(1135, 275, 45, 25);  // 含 (0.724, 0.319)
    private static readonly OcrTextRegion CreditRegion = new(1250, 35, 50, 25);       // 中心 (0.797, 0.053)
    private static readonly OcrTextRegion FreeRefreshRegion = new(229, 819, 67, 39);  // 中心 (0.164, 0.932)
    private static readonly OcrTextRegion RefreshCountRegion = new(108, 826, 40, 26); // 中心 (0.080, 0.932)
    private static readonly OcrTextRegion RefreshPriceRegion = new(290, 826, 28, 26); // 中心 (0.190, 0.932)

    // 两个商品：信用点图标中心 (0.119, 0.844) 和 (0.369, 0.844)。
    private static readonly FeatureBox FirstIcon = new("credit_icon", 170, 740, 40, 40, 0.99);
    private static readonly FeatureBox SecondIcon = new("credit_icon", 570, 740, 40, 40, 0.99);
    private static readonly OcrTextRegion FirstNameRegion = new(230, 580, 120, 30);
    private static readonly OcrTextRegion FirstPriceRegion = new(322, 742, 50, 25);   // 含 (icon_x+0.099, icon_y-0.001)
    private static readonly OcrTextRegion SecondNameRegion = new(630, 580, 120, 30);
    private static readonly OcrTextRegion SecondPriceRegion = new(722, 742, 50, 25);

    // =====================================================================
    // r.credit-hp ①：_get_current_credit (utils.py:331)
    // =====================================================================

    [Fact]
    public void CreditTakesTheRightmostAllDigitTextInsideTheTopBand()
    {
        var lines = new[]
        {
            Line("12", 1100, 35, 40, 25),   // x 0.700，带内但不是最右
            Line("356", 1250, 35, 50, 25),  // x 0.797，带内最右
            Line("999", 1330, 35, 40, 25),  // x 0.844，超出 0.815
            Line("777", 1250, 120, 50, 25)  // y 0.147，超出 0.085
        };

        Assert.Equal(356, ChaosShopLogic.ReadCurrentCredit(lines, Width, Height));
    }

    [Fact]
    public void CreditStripsCommasAndSurroundingBlanksButRejectsMixedText()
    {
        Assert.Equal(1200, ChaosShopLogic.ReadCurrentCredit([Line(" 1,200 ", 1250, 35, 60, 25)], Width, Height));
        Assert.Null(ChaosShopLogic.ReadCurrentCredit([Line("[ba0", 1250, 35, 50, 25)], Width, Height));
        Assert.Null(ChaosShopLogic.ReadCurrentCredit([], Width, Height));
    }

    [Fact]
    public void CreditFallsBackToTheLargestNumberAtTheFourFixedPoints()
    {
        // 两个框的中心都在带外（y ≈ 0.10），但分别盖住兜底点 (0.794, 0.054) 和 (0.697, 0.054)。
        var lines = new[]
        {
            Line("300", 1250, 20, 60, 140),
            Line("500", 1090, 20, 50, 140),
            Line("abc", 1200, 20, 40, 140)
        };

        Assert.Equal(500, ChaosShopLogic.ReadCurrentCredit(lines, Width, Height));
    }

    // =====================================================================
    // h.handle_shop.2：货架识别
    // =====================================================================

    [Fact]
    public void NearbyPriceSearchTakesTheRightmostParsableTextInsideTheWindow()
    {
        const double iconX = 0.119;
        const double iconY = 0.844;
        var lines = new[]
        {
            Line("150", 260, 748, 30, 20),  // 中心 x 0.172（icon_x+0.053），原价
            Line("120", 300, 748, 30, 20),  // 中心 x 0.197（icon_x+0.078），折后价，最右
            Line("售价", 330, 748, 30, 20), // 解析不出价格
            Line("999", 440, 748, 30, 20),  // 中心 x 0.284，超出 icon_x+0.155
            Line("888", 300, 800, 30, 20)   // 中心 y 0.900，超出 icon_y+0.025
        };

        var found = ChaosShopLogic.FindNearbyPriceLine(lines, Width, Height, iconX, iconY);

        Assert.NotNull(found);
        Assert.Equal("120", found.Text);
        Assert.Null(ChaosShopLogic.FindNearbyPriceLine([lines[2], lines[3]], Width, Height, iconX, iconY));
    }

    [Fact]
    public void CardTypeFeaturesBindToTheNearestIconByPixelDistance()
    {
        // 特征中心 (100,100)：A 图标纵向差 90px，B 图标横向差 100px。像素距离选 A；
        // 用相对坐标比（90/900=0.1 > 100/1600=0.0625）会错选 B。
        var iconA = new FeatureBox("credit_icon", 90, 180, 20, 20, 0.99);
        var iconB = new FeatureBox("credit_icon", 190, 90, 20, 20, 0.99);
        var feature = new FeatureBox("attack_in_shop", 90, 90, 20, 20, 0.99);

        var indexes = ChaosShopLogic.BindCardTypeIndexes([iconA, iconB], [feature], Width, Height);

        Assert.Equal(new[] { 0 }, indexes.Order().ToArray());
        Assert.Empty(ChaosShopLogic.BindCardTypeIndexes([], [feature], Width, Height));
    }

    [Fact]
    public void ShelfSignatureKeepsOnlyHanziLettersAndDigitsOfNames()
    {
        var signature = ChaosShopLogic.BuildShelfSignature(
        [
            (0, "蚀化·臂铠!", 100),
            (1, " 剑 雨 ", null)
        ]);

        Assert.Equal(new[] { "0|蚀化臂铠|100", "1|剑雨|None" }, signature.ToArray());
    }

    [Fact]
    public void ShelfCountsAsChangedOnlyWithoutHistoryOrOnCountChangeOrTwoDifferences()
    {
        string[] previous = ["0|A|10", "1|B|20", "2|C|30"];

        Assert.True(ChaosShopLogic.IsShelfChanged(null, previous));
        Assert.True(ChaosShopLogic.IsShelfChanged(previous, ["0|A|10", "1|B|20"]));
        Assert.False(ChaosShopLogic.IsShelfChanged(previous, ["0|A|10", "1|B|20", "2|C|30"]));
        // Python 原样行为：只差 1 个商品（例如买走一件）不算换了货架。
        Assert.False(ChaosShopLogic.IsShelfChanged(previous, ["0|A|10", "1|B|20", "2|X|30"]));
        Assert.True(ChaosShopLogic.IsShelfChanged(previous, ["0|A|10", "1|Y|20", "2|X|30"]));
    }

    // =====================================================================
    // h.handle_shop.3 ①：独特装备限制 (_shop_unique_block_reason, _equipment_priority)
    // =====================================================================

    private static readonly ChaosEquipmentCatalog UniqueCatalog = ChaosEquipmentCatalog.FromDefinitions(
    [
        new ChaosEquipmentDefinition(1, "独特臂铠", 0, "独特"),
        new ChaosEquipmentDefinition(2, "普通臂铠", 0, "稀有"),
        new ChaosEquipmentDefinition(3, "独特工具箱", 1, "独特"),
        new ChaosEquipmentDefinition(4, "普通工具箱", 1, "传说")
    ]);

    [Fact]
    public void UniqueEquipmentUsesDictionaryRarityThenQualityColor()
    {
        Assert.True(ChaosShopLogic.IsUniqueEquipment("独特臂铠", null, UniqueCatalog));
        Assert.False(ChaosShopLogic.IsUniqueEquipment("普通工具箱", "传说", UniqueCatalog));
        // 词典查不到时按品质颜色兜底：「传说」色 = 独特装备。
        Assert.True(ChaosShopLogic.IsUniqueEquipment("未收录", "传说", UniqueCatalog));
        Assert.False(ChaosShopLogic.IsUniqueEquipment("", "", UniqueCatalog));
    }

    [Fact]
    public void EquipmentPrioritySkipsUniqueItemsOnlyWhenAnotherSlotHoldsAUnique()
    {
        IReadOnlyList<IReadOnlyList<string>> priorities =
        [
            ["独特臂铠", "普通臂铠"],
            ["独特工具箱", "普通工具箱"],
            []
        ];

        // 没有装独特装备：原样。
        Assert.Equal(
            new[] { "独特臂铠", "普通臂铠" },
            ChaosShopLogic.EffectiveEquipmentPriority(0, priorities, ["", "", ""], ["", "", ""], UniqueCatalog).ToArray());
        // 2 号位装着独特装备：1 号位优先级去掉独特装备，2 号位本身不受影响。
        string[] held = ["", "独特工具箱", ""];
        Assert.Equal(
            new[] { "普通臂铠" },
            ChaosShopLogic.EffectiveEquipmentPriority(0, priorities, held, ["", "", ""], UniqueCatalog).ToArray());
        Assert.Equal(
            new[] { "独特工具箱", "普通工具箱" },
            ChaosShopLogic.EffectiveEquipmentPriority(1, priorities, held, ["", "", ""], UniqueCatalog).ToArray());
    }

    [Fact]
    public void ShopUniqueBlockReasonFollowsPythonRules()
    {
        IReadOnlyList<IReadOnlyList<string>> priorities = [["普通臂铠"], ["独特工具箱"], []];

        // 不是独特装备：不限制。
        Assert.Equal(string.Empty, ChaosShopLogic.ShopUniqueBlockReason(
            "普通臂铠", priorities, ["", "", ""], ["", "", ""], UniqueCatalog));
        // 其他装备位已有独特装备。
        Assert.Contains(
            "2号位已装备独特装备「独特工具箱」",
            ChaosShopLogic.ShopUniqueBlockReason("独特臂铠", priorities, ["", "独特工具箱", ""], ["", "", ""], UniqueCatalog),
            StringComparison.Ordinal);
        // 名字没记录时写「未记录名称」（按品质颜色认出的独特装备）。
        Assert.Contains(
            "「未记录名称」",
            ChaosShopLogic.ShopUniqueBlockReason("独特臂铠", priorities, ["", "", ""], ["", "传说", ""], UniqueCatalog),
            StringComparison.Ordinal);
        // 没配置这件、优先级里配置了别的独特装备：名额留给配置的。
        Assert.Contains(
            "独特装备名额留给配置的「独特工具箱」",
            ChaosShopLogic.ShopUniqueBlockReason("独特臂铠", priorities, ["", "", ""], ["", "", ""], UniqueCatalog),
            StringComparison.Ordinal);
        // 配置了这件：可以装。
        IReadOnlyList<IReadOnlyList<string>> configured = [["独特臂铠"], [], []];
        Assert.Equal(string.Empty, ChaosShopLogic.ShopUniqueBlockReason(
            "独特臂铠", configured, ["", "", ""], ["", "", ""], UniqueCatalog));
    }

    // =====================================================================
    // h.handle_shop：页面识别、售罄、删卡入口 (1/4)
    // =====================================================================

    [Fact]
    public async Task ShopIsNotDetectedWithoutRemovalEntryOrSoldOutMark()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var (context, input) = Create(
        [
            // 「移除卡牌」不在 (0.729, 0.261) 上。
            new OcrTextLine("移除卡牌", 0.99, new OcrTextRegion(600, 400, 90, 30)),
            Line("356", CreditRegion)
        ]);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.True(task.RunState.Shop);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("检测到德朗商店页面", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShopRemovesACardFirstWhenCostIsReadableAndAffordable()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line("80", RemoveCostRegion),
                Line("356", CreditRegion),
                Line("蚀化臂铠", FirstNameRegion),
                Line("100", FirstPriceRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "剑幕" }), ("装备1号位优先级", new[] { "蚀化臂铠" })),
            icons: [FirstIcon]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 先删卡：点「移除卡牌」，而不是货架商品或免费刷新。
        AssertClickedCenterOf(input, RemoveEntryRegion);
        Assert.True(task.RunState.PendingShopRemoval);
        Assert.False(task.RunState.Shop);
        Assert.Equal(80, task.RunState.LastShopRemovalCost);
        Assert.Equal(0, task.RunState.ShopRemovedCardCount);
    }

    [Fact]
    public async Task SoldOutMarkClearsShopAndDropsTheRemovalEntry()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line("售罄", SoldOutRegion),
                Line("80", RemoveCostRegion),
                Line("356", CreditRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "剑幕" })));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.False(task.RunState.Shop);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("移除卡牌已售罄", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("80信用点")]
    [InlineData("8 0")]
    [InlineData("移除")]
    public async Task UnreadableRemovalCostSkipsTheRemovalAndContinuesShopping(string costText)
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line(costText, RemoveCostRegion),
                Line("356", CreditRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "剑幕" })));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.False(task.RunState.Shop);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("移除卡牌费用读取失败", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemovalStopsAtTheFixedShopLimitOfFive()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        task.RunState.ShopRemovedCardCount = ChaosShopLogic.ShopRemovalLimit;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line("80", RemoveCostRegion),
                Line("356", CreditRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "a", "b", "c", "d", "e", "f" })));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.False(task.RunState.Shop);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("达到商店删卡上限5", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemovalStopsWhenEveryListedCardIsRemovedEnough()
    {
        // 批次 R（用户规则）：原测试 RemovalStopsWhenTheRemovalListQuotaIsUsed 按「商店删卡数不超过列表卡名数」；
        // 现在按卡名记次数：「剑幕」×1 已删 1 次 → 列表都删够，商店不再删卡。
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        task.RunState.ShopRemovedCardCount = 1;
        task.RunState.RemovedListCardCounts["剑幕"] = 1;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line("80", RemoveCostRegion),
                Line("356", CreditRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "剑幕" })));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("都已删够（合计1次）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemovalIsSkippedWhenTheCostExceedsTheCredit()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line("400", RemoveCostRegion),
                Line("356", CreditRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "剑幕" })));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.False(task.RunState.Shop);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("移除卡牌需400信用点，当前356，不足", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemovalIsOnlyTriedOncePerShopVisit()
    {
        // node_status.shop 为 False（本次进店已试过删卡）时费用够也不点。
        var task = new ChaosModeTask();
        task.RunState.Shop = false;
        task.RunState.ShopRestNodeStateInitialized = true;
        var (context, input) = Create(
            [
                Line("移除卡牌", RemoveEntryRegion),
                Line("80", RemoveCostRegion),
                Line("356", CreditRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("移除卡牌列表", new[] { "剑幕" })));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("本次进店已尝试过删卡", StringComparison.Ordinal));
    }

    // =====================================================================
    // h.handle_shop.3：逐个商品判断
    // =====================================================================

    [Fact]
    public async Task MatchedEquipmentClicksItsCreditIconAndRecordsTheClickAttempt()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                Line("拷问工具箱", FirstNameRegion),
                Line("100", FirstPriceRegion),
                Line("蚀化臂铠", SecondNameRegion),
                Line("120", SecondPriceRegion)
            ],
            Config(("装备1号位优先级", new[] { "蚀化臂铠" })),
            icons: [SecondIcon, FirstIcon]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 图标按 x 排序：第 1 个「拷问工具箱」没命中配置，点第 2 个的信用点图标。
        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.367, 0.371);
        Assert.InRange(click.Y, 0.842, 0.847);
        var key = ChaosRunState.ShopItemKey(1, "蚀化臂铠");
        Assert.Equal(key, task.RunState.ShopPendingItem);
        Assert.Equal(1, task.RunState.ShopClickAttempts[key]);
        Assert.NotNull(task.RunState.ShopPageSignature);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("装备「拷问工具箱」未命中配置，跳过", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EquipmentAlreadyInspectedOrOpenedTwiceIsNotClickedAgain()
    {
        var lines = new[]
        {
            Line("售罄", SoldOutRegion),
            Line("356", CreditRegion),
            Line("蚀化臂铠", FirstNameRegion),
            Line("100", FirstPriceRegion),
            Line("免费", FreeRefreshRegion)
        };
        var config = Config(("装备1号位优先级", new[] { "蚀化臂铠" }));
        var key = ChaosRunState.ShopItemKey(0, "蚀化臂铠");
        var signature = ChaosShopLogic.BuildShelfSignature([(0, "蚀化臂铠", 100)]);

        // 本页已检查。
        var inspected = new ChaosModeTask();
        inspected.RunState.ResetShopShelf(signature);
        inspected.RunState.ShopInspectedItems.Add(key);
        var (inspectedContext, inspectedInput) = Create(lines, config, icons: [FirstIcon]);
        Assert.True(await inspected.RunOnceAsync(inspectedContext, CancellationToken.None));
        AssertClickedCenterOf(inspectedInput, FreeRefreshRegion);
        Assert.Contains(inspectedContext.GetRecentLogs(), log => log.Contains("本页已检查并跳过", StringComparison.Ordinal));

        // 已点开 2 次。
        var openedTwice = new ChaosModeTask();
        openedTwice.RunState.ResetShopShelf(signature);
        openedTwice.RunState.ShopClickAttempts[key] = 2;
        var (twiceContext, twiceInput) = Create(lines, config, icons: [FirstIcon]);
        Assert.True(await openedTwice.RunOnceAsync(twiceContext, CancellationToken.None));
        AssertClickedCenterOf(twiceInput, FreeRefreshRegion);

        // 只点开过 1 次：照常点。
        var openedOnce = new ChaosModeTask();
        openedOnce.RunState.ResetShopShelf(signature);
        openedOnce.RunState.ShopClickAttempts[key] = 1;
        var (onceContext, onceInput) = Create(lines, config, icons: [FirstIcon]);
        Assert.True(await openedOnce.RunOnceAsync(onceContext, CancellationToken.None));
        var click = Assert.Single(onceInput.Clicks);
        Assert.InRange(click.X, 0.117, 0.121);
        Assert.Equal(2, openedOnce.RunState.ShopClickAttempts[key]);
    }

    [Fact]
    public async Task ShelfRecordsResetWhenTwoItemsChangeButNotWhenOneChanges()
    {
        var lines = new[]
        {
            Line("售罄", SoldOutRegion),
            Line("356", CreditRegion),
            Line("蚀化臂铠", FirstNameRegion),
            Line("100", FirstPriceRegion),
            Line("剑雨", SecondNameRegion),
            Line("50", SecondPriceRegion),
            Line("免费", FreeRefreshRegion)
        };
        var config = Config(("装备1号位优先级", new[] { "蚀化臂铠" }));
        var key = ChaosRunState.ShopItemKey(0, "蚀化臂铠");

        // 上次签名只差 1 个商品：不重置，「本页已检查」仍生效 → 不点装备，走免费刷新。
        var oneDiff = new ChaosModeTask();
        oneDiff.RunState.ResetShopShelf(ChaosShopLogic.BuildShelfSignature([(0, "蚀化臂铠", 100), (1, "别的", 50)]));
        oneDiff.RunState.ShopInspectedItems.Add(key);
        var (oneContext, oneInput) = Create(lines, config, icons: [FirstIcon, SecondIcon]);
        Assert.True(await oneDiff.RunOnceAsync(oneContext, CancellationToken.None));
        AssertClickedCenterOf(oneInput, FreeRefreshRegion);

        // 差 2 个商品：重置记录 → 装备照常点开。
        var twoDiff = new ChaosModeTask();
        twoDiff.RunState.ResetShopShelf(ChaosShopLogic.BuildShelfSignature([(0, "旧装备", 100), (1, "别的", 50)]));
        twoDiff.RunState.ShopInspectedItems.Add(key);
        var (twoContext, twoInput) = Create(lines, config, icons: [FirstIcon, SecondIcon]);
        Assert.True(await twoDiff.RunOnceAsync(twoContext, CancellationToken.None));
        var click = Assert.Single(twoInput.Clicks);
        Assert.InRange(click.X, 0.117, 0.121);
        Assert.Equal(
            ChaosShopLogic.BuildShelfSignature([(0, "蚀化臂铠", 100), (1, "剑雨", 50)]).ToArray(),
            twoDiff.RunState.ShopPageSignature!.ToArray());
    }

    [Fact]
    public async Task UniqueEquipmentThatCannotBeEquippedIsSkipped()
    {
        // 「变异的权能」：词典 1 号位独特装备；2 号位装着按颜色认出的独特装备。
        var task = new ChaosModeTask();
        task.RunState.EquipmentQualities[1] = "传说";
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                Line("变异的权能", FirstNameRegion),
                Line("100", FirstPriceRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("装备1号位优先级", new[] { "变异的权能" })),
            icons: [FirstIcon]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("是独特装备，2号位已装备独特装备「未记录名称」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MatchedCardIsClickedWithoutTouchingEquipmentRecords()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                Line("梦之边境", SecondNameRegion),
                Line("90", SecondPriceRegion)
            ],
            Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "梦之边境" })),
            icons: [FirstIcon, SecondIcon],
            cardFeatures: [new FeatureBox("attack_in_shop", 560, 680, 60, 30, 0.99)]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.367, 0.371);
        Assert.Null(task.RunState.ShopPendingItem);
        Assert.Empty(task.RunState.ShopClickAttempts);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("类型=卡牌，名称=「梦之边境」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShopCardsAreSkippedOnceThreeNeutralCardsWereTaken()
    {
        var task = new ChaosModeTask();
        task.RunState.NeutralCardCount = ChaosShopLogic.NeutralCardLimit;
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                Line("梦之边境", SecondNameRegion),
                Line("90", SecondPriceRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "梦之边境" })),
            icons: [FirstIcon, SecondIcon],
            cardFeatures: [new FeatureBox("attack_in_shop", 560, 680, 60, 30, 0.99)]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("本局已获得3张中立牌，达到固定上限3张，跳过商店卡牌", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("356", "余额等于价格，当前购买规则要求余额大于价格")]
    [InlineData("400", "余额不足")]
    public async Task ItemsPricedAtOrAboveTheCreditAreListedInTheFreeRefreshLog(string price, string reason)
    {
        var task = new ChaosModeTask();
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                Line("蚀化臂铠", FirstNameRegion),
                Line(price, FirstPriceRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("装备1号位优先级", new[] { "蚀化臂铠" })),
            icons: [FirstIcon]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.Empty(task.RunState.ShopClickAttempts);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains(reason, StringComparison.Ordinal));
        Assert.Contains(
            logs,
            log => log.Contains("找到配置商品[蚀化臂铠]，但余额未满足购买条件，点击「免费」刷新", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ItemsWithoutNameOrPriceAreSkipped()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                // 第 1 个没有名称，第 2 个价格读不出。
                Line("100", FirstPriceRegion),
                Line("蚀化臂铠", SecondNameRegion),
                Line("价格", SecondPriceRegion),
                Line("免费", FreeRefreshRegion)
            ],
            Config(("装备1号位优先级", new[] { "蚀化臂铠" })),
            icons: [FirstIcon, SecondIcon]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("德朗商店没有符合要求的商品，点击「免费」刷新", StringComparison.Ordinal));
    }

    // =====================================================================
    // h.handle_shop.4：免费刷新与付费刷新（未开启刷装备刻印）
    // =====================================================================

    [Fact]
    public async Task FreeRefreshClearsInspectedItemsAndTheShelfSignature()
    {
        var task = new ChaosModeTask();
        task.RunState.ResetShopShelf(["0|旧|1"]);
        task.RunState.ShopInspectedItems.Add("0|旧");
        var (context, input) = Create(
        [
            Line("售罄", SoldOutRegion),
            Line("356", CreditRegion),
            Line("免费", FreeRefreshRegion)
        ]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, FreeRefreshRegion);
        Assert.Null(task.RunState.ShopPageSignature);
        Assert.Empty(task.RunState.ShopInspectedItems);
    }

    [Theory]
    [InlineData("2/3")]
    [InlineData("1／3")]
    public async Task PaidRefreshClicksThePriceWhenCreditExceedsTheDefaultThreshold(string count)
    {
        var task = new ChaosModeTask();
        task.RunState.ResetShopShelf(["0|旧|1"]);
        task.RunState.ShopInspectedItems.Add("0|旧");
        var (context, input) = Create(
        [
            Line("售罄", SoldOutRegion),
            Line("356", CreditRegion),
            Line(count, RefreshCountRegion),
            Line("30", RefreshPriceRegion)
        ]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 默认阈值 300（Python「商店刷新信用点阈值」默认值），356 > 300 且 30 ≤ 356。
        AssertClickedCenterOf(input, RefreshPriceRegion);
        Assert.Equal(1, task.RunState.ShopPaidRefreshCount);
        Assert.Null(task.RunState.ShopPageSignature);
        Assert.Empty(task.RunState.ShopInspectedItems);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("当前信用点356超过阈值300，付费刷新需30信用点，点击刷新", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PaidRefreshUsesTheConfiguredCSharpKey()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line("356", CreditRegion),
                Line("2/3", RefreshCountRegion),
                Line("30", RefreshPriceRegion)
            ],
            Config((ChaosShopLogic.PaidRefreshCreditThresholdKey, 100)));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RefreshPriceRegion);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("超过阈值100", StringComparison.Ordinal));
    }

    public static TheoryData<string?, string?, object?, string> PaidRefreshRefusals => new()
    {
        // utils.py:5904 认不出刷新次数
        { null, "30", null, "未识别到刷新次数" },
        // utils.py:5910 剩余次数 ≤ 0
        { "0/3", "30", null, "付费刷新次数已用完（0/3）" },
        // utils.py:5921 信用点没超过阈值（356 ≤ 356）
        { "2/3", "30", 356, "当前信用点356未超过阈值356，不付费刷新" },
        // 有意差异：0 = 只用免费刷新
        { "2/3", "30", 0, "只使用免费刷新" },
        // utils.py:5935 认不出刷新价格（不是整段数字）
        { "2/3", "30信用点", 100, "未识别到刷新价格" },
        // utils.py:5940 刷新价格 > 当前信用点
        { "2/3", "400", 100, "付费刷新需400信用点，当前356，不足" }
    };

    [Theory]
    [MemberData(nameof(PaidRefreshRefusals))]
    public async Task PaidRefreshIsRefusedLikePython(string? count, string? price, object? threshold, string expectedLog)
    {
        var task = new ChaosModeTask();
        var lines = new List<OcrTextLine>
        {
            Line("售罄", SoldOutRegion),
            Line("356", CreditRegion)
        };
        if (count is not null)
        {
            lines.Add(Line(count, RefreshCountRegion));
        }

        if (price is not null)
        {
            lines.Add(Line(price, RefreshPriceRegion));
        }

        var config = threshold is null ? null : Config((ChaosShopLogic.PaidRefreshCreditThresholdKey, threshold));
        var (context, input) = Create(lines, config);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Equal(0, task.RunState.ShopPaidRefreshCount);
        Assert.False(task.RunState.Shop);
        var logs = context.GetRecentLogs();
        Assert.Contains(logs, log => log.Contains(expectedLog, StringComparison.Ordinal));
        Assert.Contains(logs, log => log.Contains("德朗商店已无可执行操作", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PaidRefreshStopsAtTheSafetyCapPerNode()
    {
        var task = new ChaosModeTask();
        task.RunState.ShopRestNodeStateInitialized = true;
        task.RunState.ShopPaidRefreshCount = 20;
        var (context, input) = Create(
        [
            Line("售罄", SoldOutRegion),
            Line("356", CreditRegion),
            Line("2/3", RefreshCountRegion),
            Line("30", RefreshPriceRegion)
        ]);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("达到安全上限20次", StringComparison.Ordinal));
    }

    [Fact]
    public void PaidRefreshKeyHasPythonDefaultInTheSchema()
    {
        var field = ChaosModeConfigSchema.Instance.Options
            .Single(item => item.Key == ChaosShopLogic.PaidRefreshCreditThresholdKey);

        Assert.Equal(300, Convert.ToInt32(field.DefaultValue, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("356", true)]
    [InlineData("300", false)]
    public async Task StableModePaidRefreshReadsTheSchemaDefaultThreshold(string credit, bool expectRefresh)
    {
        var task = new ChaosModeTask();
        var (context, input) = Create(
            [
                Line("售罄", SoldOutRegion),
                Line(credit, CreditRegion),
                Line("2/3", RefreshCountRegion),
                Line("30", RefreshPriceRegion)
            ],
            Config((ChaosModeConfigSchema.StableSettleDelayKey, 10)),
            schema: ChaosModeConfigSchema.Instance);
        Assert.True(ChaosModeTask.IsStableMode(context));

        await task.RunOnceAsync(context, CancellationToken.None);

        if (expectRefresh)
        {
            AssertClickedCenterOf(input, RefreshPriceRegion);
        }
        else
        {
            Assert.Empty(input.Clicks);
            Assert.Contains(context.GetRecentLogs(), log => log.Contains("未超过阈值300", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void RefreshCountParsesHalfAndFullWidthSlashes()
    {
        Assert.True(ChaosShopLogic.TryParseRefreshCount("剩余2 / 3次", out var remaining, out var total));
        Assert.Equal((2, 3), (remaining, total));
        Assert.True(ChaosShopLogic.TryParseRefreshCount("0／3", out remaining, out _));
        Assert.Equal(0, remaining);
        Assert.False(ChaosShopLogic.TryParseRefreshCount("免费", out _, out _));
        Assert.False(ChaosShopLogic.TryParseRefreshCount(null, out _, out _));
    }

    // =====================================================================
    // h.handle_remove / h.handle_three_choice_card_remove / r.removal-records
    // =====================================================================

    private static readonly OcrTextRegion RemoveButtonRegion = new(1485, 810, 60, 30);      // 含 (0.945, 0.918)
    private static readonly OcrTextRegion ThreeChoiceRemoveRegion = new(900, 820, 100, 30); // 中心 (0.594, 0.928)

    [Fact]
    public async Task RemoveButtonRecordsPendingCountAndShopSource()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingRemovedCardCount = 2;
        task.RunState.PendingShopRemoval = true;
        var (context, input) = Create([Line("移除", RemoveButtonRegion)]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RemoveButtonRegion);
        Assert.Equal(2, task.RunState.RemovedCardCount);
        Assert.Equal(2, task.RunState.ShopRemovedCardCount);
        Assert.Equal(0, task.RunState.PendingRemovedCardCount);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("本局移除卡牌数量增加2，当前共2张（其中商店删卡2张）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemoveButtonCountsAtLeastOneCardAndNotAsShopWithoutTheMark()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create([Line("移除", RemoveButtonRegion)]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, RemoveButtonRegion);
        Assert.Equal(1, task.RunState.RemovedCardCount);
        Assert.Equal(0, task.RunState.ShopRemovedCardCount);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("其中商店删卡", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InactiveRemoveButtonIsNotClicked()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingRemovedCardCount = 1;
        task.RunState.PendingShopRemoval = true;
        var (context, input) = Create([Line("移除", RemoveButtonRegion)], frameValue: 150);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Equal(0, task.RunState.RemovedCardCount);
        Assert.Equal(1, task.RunState.PendingRemovedCardCount);
        Assert.True(task.RunState.PendingShopRemoval);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("移除按钮未激活（灰色）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemoveButtonRequiresTheCleanedTextToEqualRemove()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create([Line("移除卡", RemoveButtonRegion)]);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Equal(0, task.RunState.RemovedCardCount);
    }

    [Fact]
    public async Task ThreeChoiceRemoveRecordsExactlyOneCard()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingRemovedCardCount = 3;
        task.RunState.PendingShopRemoval = true;
        var (context, input) = Create([Line("移除", ThreeChoiceRemoveRegion)]);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertClickedCenterOf(input, ThreeChoiceRemoveRegion);
        Assert.Equal(1, task.RunState.RemovedCardCount);
        Assert.Equal(1, task.RunState.ShopRemovedCardCount);
        Assert.Equal(0, task.RunState.PendingRemovedCardCount);
        Assert.False(task.RunState.PendingShopRemoval);
    }

    [Theory]
    [InlineData("移除卡牌")]
    [InlineData("移除 ")]
    public async Task ThreeChoiceRemoveNeedsTheExactRemoveText(string text)
    {
        var task = new ChaosModeTask();
        var (context, input) = Create([Line(text, ThreeChoiceRemoveRegion)]);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Equal(0, task.RunState.RemovedCardCount);
    }

    [Fact]
    public async Task InactiveThreeChoiceRemoveIsNotClicked()
    {
        var task = new ChaosModeTask();
        var (context, input) = Create([Line("移除", ThreeChoiceRemoveRegion)], frameValue: 150);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Equal(0, task.RunState.RemovedCardCount);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("三选一卡牌移除页面的移除按钮未激活（灰色）", StringComparison.Ordinal));
    }

    // =====================================================================
    // 状态重置：reset_layer_status 保留货架记录，reset_mission_status 清掉
    // =====================================================================

    [Fact]
    public void ResetLayerKeepsShopShelfRecordsAndResetMissionClearsThem()
    {
        var state = new ChaosRunState();
        state.ResetShopShelf(["0|A|10"]);
        state.ShopInspectedItems.Add("0|A");
        state.ShopClickAttempts["0|A"] = 1;
        state.ShopPendingItem = "0|A";

        state.ResetLayer();

        Assert.Equal(new[] { "0|A|10" }, state.ShopPageSignature!.ToArray());
        Assert.Contains("0|A", state.ShopInspectedItems);
        Assert.Equal(1, state.ShopClickAttempts["0|A"]);
        Assert.Equal("0|A", state.ShopPendingItem);

        state.ResetMission();

        Assert.Null(state.ShopPageSignature);
        Assert.Empty(state.ShopInspectedItems);
        Assert.Empty(state.ShopClickAttempts);
        Assert.Null(state.ShopPendingItem);
    }

    [Fact]
    public void MarkShopPendingItemInspectedMovesThePendingItem()
    {
        var state = new ChaosRunState { ShopPendingItem = "1|B" };

        state.MarkShopPendingItemInspected();
        state.MarkShopPendingItemInspected();

        Assert.Contains("1|B", state.ShopInspectedItems);
        Assert.Null(state.ShopPendingItem);
    }

    // =====================================================================
    // 辅助方法
    // =====================================================================

    private static OcrTextLine Line(string text, int x, int y, int width, int height)
        => new(text, 0.99, new OcrTextRegion(x, y, width, height));

    private static OcrTextLine Line(string text, OcrTextRegion region)
        => new(text, 0.99, region);

    private static Dictionary<string, object> Config(params (string Key, object Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static void AssertClickedCenterOf(RecordingInputSink input, OcrTextRegion region)
    {
        var click = Assert.Single(input.Clicks);
        var expectedX = (region.X + (region.Width / 2d)) / Width;
        var expectedY = (region.Y + (region.Height / 2d)) / Height;
        Assert.InRange(click.X, expectedX - 0.002, expectedX + 0.002);
        Assert.InRange(click.Y, expectedY - 0.002, expectedY + 0.002);
    }

    private static (TaskContext Context, RecordingInputSink Input) Create(
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyDictionary<string, object>? config = null,
        IReadOnlyList<FeatureBox>? icons = null,
        IReadOnlyList<FeatureBox>? cardFeatures = null,
        byte frameValue = 0,
        TaskConfigSchema? schema = null)
    {
        var features = new Dictionary<string, IReadOnlyList<FeatureBox>>(StringComparer.Ordinal);
        if (icons is not null)
        {
            features["credit_icon"] = icons;
        }

        if (cardFeatures is not null)
        {
            features["attack_in_shop"] = cardFeatures;
        }

        var input = new RecordingInputSink();
        var ocr = new OcrFrameResult(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines.ToArray());
        var context = new TaskContext(
            "shop-parity-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(CreateFrame(frameValue)),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            featureMatcher: new StaticFeatureMatcher(features),
            taskConfigSchema: schema);
        return (context, input);
    }

    private static BgraFrame CreateFrame(byte value)
    {
        var pixels = new byte[Width * Height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = value;
            pixels[index + 1] = value;
            pixels[index + 2] = value;
            pixels[index + 3] = 255;
        }

        return new BgraFrame(Width, Height, pixels);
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
