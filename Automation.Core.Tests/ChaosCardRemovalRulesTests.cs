using System.Text.Json;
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
/// 批次 R：删卡规则改造（用户规则，不是照搬 Python）+ 删除「刷空档」「优先移除基础牌」。
/// 「移除卡牌列表」改成「卡名 + 次数」（新旧存储格式）、按卡名记删卡次数、商店只删列表卡、
/// 事件删卡先列表后「非刷存档主战员的基础卡」、删够后事件删卡选项下调到最后。
/// 画面 1600×900，坐标都是相对坐标；卡组卡牌按 Python 的名称 / 类型 / 描述偏移摆放。
/// </summary>
public sealed class ChaosCardRemovalRulesTests
{
    private const int Width = 1600;
    private const int Height = 900;
    private const string RemovalListKey = "移除卡牌列表";

    // ================================================================ 配置：卡名 + 次数

    [Fact]
    public void SchemaDeclaresTheRemovalListAsNamePlusCountWithFiveDefaultCards()
    {
        var option = ChaosModeConfigSchema.Instance.Options.Single(item => item.Key == RemovalListKey);

        Assert.Equal(TaskConfigValueKind.CountedList, option.Kind);
        Assert.Equal(1, option.Minimum);
        Assert.Equal(9, option.Maximum);
        var reader = new TaskConfigReader(ChaosModeConfigSchema.Instance);
        Assert.Equal(
            [
                new CountedListItem("剑幕", 1),
                new CountedListItem("剑光", 1),
                new CountedListItem("水之伞", 1),
                new CountedListItem("海潮的庇护", 1),
                new CountedListItem("作战分析", 1)
            ],
            reader.GetCountedList(RemovalListKey));
    }

    [Fact]
    public void SchemaNoLongerHasTheEmptyDeckRunOrTheBaseCardPreference()
    {
        var keys = ChaosModeConfigSchema.Instance.Options.Select(option => option.Key).ToArray();

        Assert.DoesNotContain("刷空档", keys);
        Assert.DoesNotContain("优先移除基础牌", keys);
        // 用户决定删除不常用的「刷初始卡牌」「领取奖励(只使用验证卡)」选项。
        Assert.DoesNotContain("刷初始卡牌", keys);
        Assert.DoesNotContain("领取奖励(只使用验证卡)", keys);
    }

    [Fact]
    public void ReaderReadsTheNewNamePlusCountFormat()
    {
        var reader = new TaskConfigReader(
            ChaosModeConfigSchema.Instance,
            Config((RemovalListKey, new[] { new CountedListItem("剑幕", 2), new CountedListItem("剑光", 1) })));

        Assert.Equal(
            [new CountedListItem("剑幕", 2), new CountedListItem("剑光", 1)],
            reader.GetCountedList(RemovalListKey));
    }

    [Fact]
    public void ReaderReadsTheLegacyStringListAsOneRemovalEach()
    {
        var reader = new TaskConfigReader(
            ChaosModeConfigSchema.Instance,
            Config((RemovalListKey, new[] { "剑幕", "水之伞" })));

        Assert.Equal(
            [new CountedListItem("剑幕", 1), new CountedListItem("水之伞", 1)],
            reader.GetCountedList(RemovalListKey));
    }

    [Fact]
    public void ReaderReadsJsonObjectsAndLegacyJsonStrings()
    {
        using var objects = JsonDocument.Parse("""[{"name":"剑幕","count":3},{"Name":"剑光","Count":"2"},{"name":"水之伞"}]""");
        using var legacy = JsonDocument.Parse("""["剑幕","作战分析"]""");
        using var mixed = JsonDocument.Parse("""["剑幕",{"name":"剑光","count":2}]""");

        Assert.Equal(
            [new CountedListItem("剑幕", 3), new CountedListItem("剑光", 2), new CountedListItem("水之伞", 1)],
            new TaskConfigReader(null, Config((RemovalListKey, objects.RootElement.Clone()))).GetCountedList(RemovalListKey));
        Assert.Equal(
            [new CountedListItem("剑幕", 1), new CountedListItem("作战分析", 1)],
            new TaskConfigReader(null, Config((RemovalListKey, legacy.RootElement.Clone()))).GetCountedList(RemovalListKey));
        Assert.Equal(
            [new CountedListItem("剑幕", 1), new CountedListItem("剑光", 2)],
            new TaskConfigReader(null, Config((RemovalListKey, mixed.RootElement.Clone()))).GetCountedList(RemovalListKey));
    }

    [Fact]
    public void ReaderClampsCountsToTheSchemaRange()
    {
        var values = Config((RemovalListKey, new[] { new CountedListItem("剑幕", 0), new CountedListItem("剑光", 20) }));

        Assert.Equal(
            [new CountedListItem("剑幕", 1), new CountedListItem("剑光", 9)],
            new TaskConfigReader(ChaosModeConfigSchema.Instance, values).GetCountedList(RemovalListKey));
        // 没有 schema 时只有下限 1。
        Assert.Equal(
            [new CountedListItem("剑幕", 1), new CountedListItem("剑光", 20)],
            new TaskConfigReader(null, values).GetCountedList(RemovalListKey));
    }

    [Fact]
    public void ReaderTreatsANonListValueAsEmptyAndAMissingKeyAsTheDefault()
    {
        Assert.Empty(new TaskConfigReader(ChaosModeConfigSchema.Instance, Config((RemovalListKey, 5))).GetCountedList(RemovalListKey));
        Assert.Empty(new TaskConfigReader(ChaosModeConfigSchema.Instance, Config((RemovalListKey, "剑幕"))).GetCountedList(RemovalListKey));
        Assert.Equal(5, new TaskConfigReader(ChaosModeConfigSchema.Instance).GetCountedList(RemovalListKey).Count);
        Assert.Empty(new TaskConfigReader(null).GetCountedList(RemovalListKey));
    }

    [Fact]
    public void StringListReadersStillSeeTheCardNamesOfANamePlusCountList()
    {
        using var json = JsonDocument.Parse("""[{"name":"剑幕","count":3}]""");

        Assert.Equal(
            ["剑幕", "剑光"],
            new TaskConfigReader(null, Config((RemovalListKey, new[] { new CountedListItem("剑幕", 2), new CountedListItem("剑光", 1) })))
                .GetStringList(RemovalListKey));
        Assert.Equal(["剑幕"], new TaskConfigReader(null, Config((RemovalListKey, json.RootElement.Clone()))).GetStringList(RemovalListKey));
        Assert.Equal(5, new TaskConfigReader(ChaosModeConfigSchema.Instance).GetStringList(RemovalListKey).Count);
    }

    [Fact]
    public void ProfileStoreSavesObjectsAndLoadsBothTheNewAndTheLegacyFormat()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "TestOutput", "removal-list-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "profiles.json");
        try
        {
            var store = new TaskConfigProfileStore(path);
            store.Save(
                "ChaosMode",
                "方案 A",
                Config((RemovalListKey, new[] { new CountedListItem("剑幕", 2), new CountedListItem("剑光", 1) })));

            // 方案文件里存成对象数组 [{"name":"剑幕","count":2}, ...]。
            using (var saved = JsonDocument.Parse(File.ReadAllText(path)))
            {
                var stored = saved.RootElement.GetProperty("profiles")[0].GetProperty("values").GetProperty(RemovalListKey);
                Assert.Equal(JsonValueKind.Array, stored.ValueKind);
                Assert.Equal("剑幕", stored[0].GetProperty("name").GetString());
                Assert.Equal(2, stored[0].GetProperty("count").GetInt32());
                Assert.Equal("剑光", stored[1].GetProperty("name").GetString());
                Assert.Equal(1, stored[1].GetProperty("count").GetInt32());
            }

            var reloaded = new TaskConfigProfileStore(path);
            reloaded.Load();
            Assert.Null(reloaded.LastError);
            var values = Assert.Single(reloaded.Profiles).Values;
            Assert.Equal(
                [new CountedListItem("剑幕", 2), new CountedListItem("剑光", 1)],
                Assert.IsType<CountedListItem[]>(values[RemovalListKey]));

            // 旧方案文件：字符串数组。照旧读成字符串数组，读取方按每项 1 次兼容。
            File.WriteAllText(
                path,
                """
                {"schemaVersion":1,"profiles":[{"id":"old","name":"旧方案","moduleId":"ChaosMode",
                "values":{"移除卡牌列表":["剑幕","水之伞"],"刷空档":true,"优先移除基础牌":false},
                "runtimeTemplates":{},"updatedAt":"2026-01-01T00:00:00+08:00"}]}
                """);
            var legacy = new TaskConfigProfileStore(path);
            legacy.Load();
            Assert.Null(legacy.LastError);
            var legacyValues = Assert.Single(legacy.Profiles).Values;
            Assert.Equal(
                [new CountedListItem("剑幕", 1), new CountedListItem("水之伞", 1)],
                new TaskConfigReader(ChaosModeConfigSchema.Instance, legacyValues).GetCountedList(RemovalListKey));
            Assert.True(CountedListValue.TryRead(legacyValues[RemovalListKey], out var forEditor));
            Assert.Equal(2, forEditor.Count);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    // ================================================================ 配额计算

    [Fact]
    public void QuotaMergesDuplicateNamesAndIgnoresBlankNames()
    {
        var quota = ChaosCardRemovalLogic.BuildQuota(
        [
            new CountedListItem(" 剑幕 ", 1),
            new CountedListItem("", 3),
            new CountedListItem("剑光", 2),
            new CountedListItem("剑幕", 2)
        ]);

        Assert.Equal([new CountedListItem("剑幕", 3), new CountedListItem("剑光", 2)], quota);
        Assert.Equal(5, ChaosCardRemovalLogic.TotalCount(quota));
    }

    [Fact]
    public void RemainingSubtractsRemovedAndPendingCards()
    {
        IReadOnlyList<CountedListItem> quota = [new("剑幕", 2), new("剑光", 1), new("水之伞", 1)];
        var removed = new Dictionary<string, int> { ["剑幕"] = 1, ["剑光"] = 1 };

        Assert.Equal(
            [new CountedListItem("剑幕", 1), new CountedListItem("水之伞", 1)],
            ChaosCardRemovalLogic.Remaining(quota, removed, []));
        Assert.Equal(
            [new CountedListItem("水之伞", 1)],
            ChaosCardRemovalLogic.Remaining(quota, removed, [new PendingRemovedCard("剑幕+", "剑幕"), new PendingRemovedCard("打击", "")]));
    }

    [Fact]
    public void MatchListNameUsesTheSelectCardNameRuleAndPrefersEntriesWithCountLeft()
    {
        IReadOnlyList<CountedListItem> quota = [new("剑幕", 1), new("剑幕 强化", 1)];
        var removed = new Dictionary<string, int> { ["剑幕"] = 1 };

        Assert.Equal("剑幕 强化", ChaosCardRemovalLogic.MatchListName(quota, removed, "剑幕+"));
        Assert.Equal("剑幕", ChaosCardRemovalLogic.MatchListName(quota, new Dictionary<string, int>(), "剑幕+"));
        // 整词规则：只读出一个字不算。
        Assert.Null(ChaosCardRemovalLogic.MatchListName(quota, removed, "幕"));
    }

    // ================================================================ 商店：进店删卡前看列表

    private static readonly OcrTextRegion RemoveEntryRegion = new(1130, 220, 90, 30);
    private static readonly OcrTextRegion RemoveCostRegion = new(1135, 275, 45, 25);
    private static readonly OcrTextRegion CreditRegion = new(1250, 35, 50, 25);
    private static readonly OcrTextRegion FreeRefreshRegion = new(229, 819, 67, 39);
    private static readonly OcrTextRegion RemoveButtonRegion = new(1485, 810, 60, 30);
    private static readonly OcrTextRegion ThreeChoiceRemoveRegion = new(900, 820, 100, 30);

    private static Scene ShopPage(IReadOnlyDictionary<string, object> config)
        => new Scene(config)
            .Text("移除卡牌", RemoveEntryRegion)
            .Text("80", RemoveCostRegion)
            .Text("356", CreditRegion)
            .Text("免费", FreeRefreshRegion);

    [Fact]
    public async Task ShopSkipsRemovalWhenEventRemovalsAlreadyUsedUpTheList()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        // 商店还一张没删，但事件里已经删掉了「剑幕」：列表都删够，不花信用点。
        task.RunState.RemovedListCardCounts["剑幕"] = 1;

        var result = await ShopPage(Config((RemovalListKey, new[] { "剑幕" }))).RunAsync(task);

        AssertSingleClickCenterOf(result.Input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.Contains(result.Logs, log => log.Contains("都已删够（合计1次）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShopKeepsRemovingWhileACardStillHasCountLeft()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        task.RunState.ShopRemovedCardCount = 1;
        task.RunState.RemovedListCardCounts["剑幕"] = 1;

        var result = await ShopPage(Config((RemovalListKey, new[] { new CountedListItem("剑幕", 2) }))).RunAsync(task);

        AssertSingleClickCenterOf(result.Input, RemoveEntryRegion);
        Assert.True(task.RunState.PendingShopRemoval);
    }

    [Fact]
    public async Task ShopRemovalLimitStillAppliesWhenTheListHasCountLeft()
    {
        var task = new ChaosModeTask();
        task.RunState.Shop = true;
        task.RunState.ShopRemovedCardCount = ChaosShopLogic.ShopRemovalLimit;

        var result = await ShopPage(Config((RemovalListKey, new[] { new CountedListItem("剑幕", 9) }))).RunAsync(task);

        // 两个上限取更严格的：列表还能删 9 次，但商店固定上限 5 已到。
        AssertSingleClickCenterOf(result.Input, FreeRefreshRegion);
        Assert.False(task.RunState.PendingShopRemoval);
        Assert.Contains(result.Logs, log => log.Contains("达到商店删卡上限5", StringComparison.Ordinal));
    }

    // ================================================================ 商店打开的选卡移除页

    [Fact]
    public async Task ShopRemovalPageOnlyClicksListedCardsWithCountLeft()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingShopRemoval = true;
        var scene = RemovalPage(1, Config((RemovalListKey, new[] { "剑幕" })))
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .HexCard(0.50, 0.25, "诅咒之痕")
            .DeckCard("skill_in_deck", 0.70, 0.60, "剑幕", "技能");

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.7405, 0.573);
        Assert.Equal([new PendingRemovedCard("剑幕", "剑幕")], task.RunState.PendingRemovedCards);
        Assert.Equal(1, task.RunState.PendingRemovedCardCount);
    }

    [Fact]
    public async Task ShopRemovalPageStopsAtTheRemainingCountAndCancelsWithoutCrediting()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingShopRemoval = true;
        // 要删 2 张，列表「剑幕」只剩 1 次：点 1 张后找不到更多可删的卡，点「取消」，这次不记账。
        var scene = RemovalPage(2, Config((RemovalListKey, new[] { "剑幕" })))
            .DeckCard("skill_in_deck", 0.30, 0.25, "剑幕", "技能")
            .DeckCard("skill_in_deck", 0.50, 0.25, "剑幕", "技能")
            .DeckCard("attack_in_deck", 0.70, 0.25, "打击", "基础攻击")
            .Text("取消", 0.70, 0.94);

        Assert.True((await scene.RunAsync(task)).Handled);

        Assert.Equal(2, scene.Input.Clicks.Count);
        AssertPoint(scene.Input.Clicks[0], 0.3405, 0.223);
        AssertPoint(scene.Input.Clicks[1], 0.70, 0.94);
        Assert.Empty(task.RunState.PendingRemovedCards);
        Assert.Equal(0, task.RunState.PendingRemovedCardCount);
        Assert.Empty(task.RunState.RemovedListCardCounts);
        Assert.False(task.RunState.PendingShopRemoval);
    }

    [Fact]
    public async Task ShopRemovalPageWithoutListedCardsCancelsAndNeverTouchesHexOrBaseCards()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingShopRemoval = true;
        var scene = RemovalPage(1, Config((RemovalListKey, new[] { "剑幕" })))
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .HexCard(0.50, 0.25, "诅咒之痕")
            .Text("取消", 0.70, 0.94);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.Equal(0, task.RunState.PendingRemovedCardCount);
    }

    [Fact]
    public async Task ShopRemovalPageSkipsListedCardsThatAreAlreadyRemovedEnough()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingShopRemoval = true;
        task.RunState.RemovedListCardCounts["剑幕"] = 1;
        var scene = RemovalPage(1, Config((RemovalListKey, new[] { "剑幕", "水之伞" })))
            .DeckCard("skill_in_deck", 0.30, 0.25, "剑幕", "技能")
            .Text("跳过", 0.75, 0.93);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.75, 0.93);
    }

    // ================================================================ 事件删卡页

    [Fact]
    public async Task EventRemovalPrefersListedCardsOverBaseCards()
    {
        var task = new ChaosModeTask();
        var scene = RemovalPage(1, Config((RemovalListKey, new[] { "水之伞" })))
            .DeckCard("attack_in_deck", 0.30, 0.60, "打击", "基础攻击")
            .DeckCard("skill_in_deck", 0.50, 0.25, "水之伞", "技能");

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.5405, 0.223);
        Assert.Equal([new PendingRemovedCard("水之伞", "水之伞")], task.RunState.PendingRemovedCards);
    }

    [Fact]
    public async Task EventRemovalFallsBackToBaseCardsOutsideTheArchivedMembersRow()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        task.RunState.RemovedListCardCounts["剑幕"] = 1;
        // 列表都删够（「事件删卡过多」）：刷存档主战员头像在 y 0.25，同排的「打击」不删，另一排的「防御」删。
        var scene = RemovalPage(1, Config((RemovalListKey, new[] { "剑幕" }), ("刷存档主战员", "海德玛丽")))
            .Avatar(0.25)
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .DeckCard("skill_in_deck", 0.50, 0.25, "剑幕", "技能")
            .DeckCard("skill_in_deck", 0.50, 0.60, "防御", "基础技能");

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.5405, 0.573);
        Assert.Equal([new PendingRemovedCard("防御", "")], task.RunState.PendingRemovedCards);
    }

    [Fact]
    public async Task EventRemovalKeepsBaseCardsInTheArchivedMembersRow()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("刷存档主战员", "海德玛丽")))
            .Avatar(0.25)
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .Text("取消", 0.70, 0.94);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.Contains(scene.Logs, log => log.Contains("找到刷存档主战员「海德玛丽」头像", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EventRemovalKeepsEveryBaseCardOnAPageWithoutTheArchivedMembersAvatar()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("刷存档主战员", "海德玛丽")))
            .DeckCard("attack_in_deck", 0.30, 0.60, "打击", "基础攻击")
            .Text("取消", 0.70, 0.94);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.Contains(scene.Logs, log => log.Contains("本页未找到刷存档主战员「海德玛丽」的头像", StringComparison.Ordinal));
    }

    // 用户决定：事件删卡页没有可删的卡、也没有「跳过 / 取消」时，先等一轮；仍是这样就删一张
    // 刷存档主战员以外主战员的任意卡，避免一直卡在这一页。

    [Fact]
    public async Task EventRemovalWithoutAnExitButtonWaitsOnceFirst()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        var scene = NoExitRemovalPage();

        Assert.True((await scene.RunAsync(task)).Handled);

        Assert.Empty(scene.Input.Clicks);
        Assert.Equal(1, task.RunState.EventRemovalNoExitStrikes);
        Assert.Contains(scene.Logs, log => log.Contains("下一轮仍是这样就删一张刷存档主战员以外主战员的卡牌", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EventRemovalWithoutAnExitButtonThenRemovesANonArchivedMembersCard()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        task.RunState.EventRemovalNoExitStrikes = 1;
        var scene = NoExitRemovalPage();

        Assert.True((await scene.RunAsync(task)).Handled);

        // 刷存档主战员（头像 y 0.25）那一排的「打击」不删，删另一排的「剑雨」（不是基础卡也可以）。
        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.5405, 0.573);
        Assert.Equal([new PendingRemovedCard("剑雨", "")], task.RunState.PendingRemovedCards);
        Assert.Equal(0, task.RunState.EventRemovalNoExitStrikes);
    }

    [Fact]
    public async Task EventRemovalFallbackStillKeepsTheArchivedMembersCards()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        task.RunState.EventRemovalNoExitStrikes = 1;
        // 本页只有刷存档主战员那一排的卡：兜底也不删，继续等待。
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("刷存档主战员", "海德玛丽")))
            .Avatar(0.25)
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .DeckCard("skill_in_deck", 0.50, 0.30, "剑雨", "技能");

        Assert.True((await scene.RunAsync(task)).Handled);

        Assert.Empty(scene.Input.Clicks);
        Assert.Equal(2, task.RunState.EventRemovalNoExitStrikes);
    }

    [Fact]
    public async Task ShopRemovalWithoutAnExitButtonNeverFallsBack()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        task.RunState.PendingShopRemoval = true;
        task.RunState.EventRemovalNoExitStrikes = 1;
        var scene = NoExitRemovalPage();

        Assert.True((await scene.RunAsync(task)).Handled);

        Assert.Empty(scene.Input.Clicks);
        Assert.Contains(scene.Logs, log => log.Contains("商店删卡未找到列表里的卡", StringComparison.Ordinal));
    }

    private static Scene NoExitRemovalPage()
        => RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("刷存档主战员", "海德玛丽")))
            .Avatar(0.25)
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .DeckCard("skill_in_deck", 0.50, 0.60, "剑雨", "技能");

    [Fact]
    public async Task EventRemovalKeepsEveryBaseCardWithoutASavedAvatar()
    {
        var task = new ChaosModeTask();
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("刷存档主战员", "海德玛丽")))
            .Avatar(0.25)
            .DeckCard("attack_in_deck", 0.30, 0.60, "打击", "基础攻击")
            .Text("取消", 0.70, 0.94);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
    }

    [Fact]
    public async Task EventRemovalWithoutAnArchivedMemberRemovesAnyMembersBaseCard()
    {
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        // 未配置刷存档主战员：头像同排的基础卡也可以删。
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("刷存档主战员", "")))
            .Avatar(0.25)
            .DeckCard("attack_in_deck", 0.30, 0.25, "打击", "基础攻击")
            .Text("取消", 0.70, 0.94);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
    }

    [Fact]
    public async Task EventRemovalReadsTraditionalBaseCardType()
    {
        var task = new ChaosModeTask();
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>()), ("游戏语言", "繁体中文")), prompt: "請選擇1張移除卡牌")
            .DeckCard("attack_in_deck", 0.30, 0.25, "打擊", "基本攻擊");

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
    }

    [Fact]
    public async Task EventRemovalNeverRemovesHexCards()
    {
        var task = new ChaosModeTask();
        var scene = RemovalPage(1, Config((RemovalListKey, Array.Empty<string>())))
            .HexCard(0.30, 0.25, "诅咒之痕")
            .Text("跳过", 0.75, 0.93);

        Assert.True((await scene.RunAsync(task)).Handled);

        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.75, 0.93);
        Assert.Equal(0, task.RunState.PendingRemovedCardCount);
    }

    [Fact]
    public async Task RemovalNoLongerScrollsTheMemberListToTheArchivedMemberFirst()
    {
        // 原来（Python _scroll_to_target_member_for_card_removal）移除前先把成员列表翻到目标主战员；
        // 现在移除不翻，从当前页（顶部）开始向下找列表卡，复制 / 闪光照旧翻（ChaosCardFlowParityTests）。
        var task = new ChaosModeTask();
        task.RunState.SaveTargetMember = true;
        var scene = RemovalPage(1, Config((RemovalListKey, new[] { "剑幕" }), ("刷存档主战员", "海德玛丽")), multiPage: true)
            .DeckCard("skill_in_deck", 0.30, 0.25, "剑幕", "技能");

        Assert.True((await scene.RunAsync(task)).Handled);

        Assert.Empty(scene.Input.Scrolls);
        var click = Assert.Single(scene.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
        Assert.Equal(0, task.RunState.CardSelectTargetScrolls);
    }

    // ================================================================ 删除确认时记账

    [Fact]
    public async Task ConfirmingAnEventRemovalCreditsTheClickedListCard()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingRemovedCardCount = 1;
        task.RunState.PendingRemovedCards.Add(new PendingRemovedCard("剑幕+", "剑幕"));

        var result = await new Scene(Config((RemovalListKey, new[] { "剑幕" })))
            .Text("移除", RemoveButtonRegion)
            .RunAsync(task);

        AssertSingleClickCenterOf(result.Input, RemoveButtonRegion);
        Assert.Equal(1, task.RunState.RemovedListCardCounts["剑幕"]);
        Assert.Equal(0, task.RunState.ShopRemovedCardCount);
        Assert.Empty(task.RunState.PendingRemovedCards);
        Assert.Contains(result.Logs, log => log.Contains("移除卡牌列表「剑幕」本局已删1/1次", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.Contains("「移除卡牌列表」本局都已删够（合计1次）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfirmingAShopRemovalCreditsBothTheShopAndTheListCard()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingShopRemoval = true;
        task.RunState.PendingRemovedCardCount = 1;
        task.RunState.PendingRemovedCards.Add(new PendingRemovedCard("水之伞", "水之伞"));

        await new Scene(Config((RemovalListKey, new[] { new CountedListItem("水之伞", 2) })))
            .Text("移除", RemoveButtonRegion)
            .RunAsync(task);

        Assert.Equal(1, task.RunState.ShopRemovedCardCount);
        Assert.Equal(1, task.RunState.RemovedListCardCounts["水之伞"]);
        Assert.False(task.RunState.RemovalListExhaustedLogged);
    }

    [Fact]
    public async Task ConfirmingAThreeChoiceRemovalCreditsThePendingListCard()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingRemovedCardCount = 1;
        task.RunState.PendingRemovedCards.Add(new PendingRemovedCard("作战分析", "作战分析"));

        var result = await new Scene(Config((RemovalListKey, new[] { "作战分析" })))
            .Text("移除", ThreeChoiceRemoveRegion)
            .RunAsync(task);

        AssertSingleClickCenterOf(result.Input, ThreeChoiceRemoveRegion);
        Assert.Equal(1, task.RunState.RemovedListCardCounts["作战分析"]);
        Assert.Empty(task.RunState.PendingRemovedCards);
    }

    [Fact]
    public async Task RemovingABaseCardDoesNotCountTowardTheList()
    {
        var task = new ChaosModeTask();
        task.RunState.PendingRemovedCardCount = 1;
        task.RunState.PendingRemovedCards.Add(new PendingRemovedCard("打击", string.Empty));

        await new Scene(Config((RemovalListKey, new[] { "剑幕" })))
            .Text("移除", RemoveButtonRegion)
            .RunAsync(task);

        Assert.Equal(1, task.RunState.RemovedCardCount);
        Assert.Empty(task.RunState.RemovedListCardCounts);
    }

    [Fact]
    public void ResetLayerKeepsRemovalCountsAndResetMissionClearsThem()
    {
        var state = new ChaosRunState();
        state.RemovedListCardCounts["剑幕"] = 1;
        state.PendingRemovedCardCount = 1;
        state.PendingRemovedCards.Add(new PendingRemovedCard("剑光", "剑光"));

        state.ResetLayer();

        Assert.Equal(1, state.RemovedListCardCounts["剑幕"]);
        Assert.Equal([new PendingRemovedCard("剑光", "剑光")], state.PendingRemovedCards);

        state.ResetMission();

        Assert.Empty(state.RemovedListCardCounts);
        Assert.Empty(state.PendingRemovedCards);
        Assert.Equal(0, state.PendingRemovedCardCount);
    }

    // ================================================================ 事件选项：删够后删卡选项下调到最后

    private const double LeftX = 0.25;
    private const double MiddleX = 0.50;
    private const double OptionY = 0.95;

    private static IReadOnlyDictionary<string, object> UsedUpList(params (string Key, object Value)[] extra)
        => Config([(RemovalListKey, new[] { "剑幕" }), .. extra]);

    private static ChaosModeTask TaskWithUsedUpList()
    {
        var task = new ChaosModeTask();
        task.RunState.RemovedListCardCounts["剑幕"] = 1;
        return task;
    }

    [Fact]
    public async Task UsedUpListDemotesRemovalOptionsBelowTheTaskPriority()
    {
        var result = await new Scene(UsedUpList(("任务优先级", new[] { "移除", "信用点" })))
            .EventOption(LeftX, "获得信用点")
            .EventOption(MiddleX, "移除1张卡牌")
            .RunAsync(TaskWithUsedUpList());

        AssertOptionClicked(result.Input, LeftX);
        Assert.Contains(result.Logs, log => log.Contains("含删除/移除的事件选项排到最后", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsedUpListKeepsRemovalOptionsOutOfTheRandomPick()
    {
        var task = TaskWithUsedUpList();
        task.RunState.EventRandom = new FixedRandom(0);

        var result = await new Scene(UsedUpList())
            .EventOption(LeftX, "删除一张卡牌")
            .EventOption(MiddleX, "恢复生命值")
            .RunAsync(task);

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task RemovalOptionIsStillChosenWhenNothingElseIsSelectable()
    {
        var result = await new Scene(UsedUpList())
            .EventOption(MiddleX, "移除1张卡牌")
            .RunAsync(TaskWithUsedUpList());

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task RemovalOptionsKeepTheirPriorityUntilTheListIsUsedUp()
    {
        var task = new ChaosModeTask();
        task.RunState.RemovedListCardCounts["剑幕"] = 1;

        var result = await new Scene(Config(
                (RemovalListKey, new[] { new CountedListItem("剑幕", 2) }),
                ("任务优先级", new[] { "移除", "信用点" })))
            .EventOption(LeftX, "获得信用点")
            .EventOption(MiddleX, "移除1张卡牌")
            .RunAsync(task);

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task MustPickPriorityStillPicksARemovalOptionAfterTheListIsUsedUp()
    {
        var result = await new Scene(UsedUpList(("必选任务优先级", new[] { "移除" })))
            .EventOption(LeftX, "获得信用点")
            .EventOption(MiddleX, "移除1张卡牌")
            .RunAsync(TaskWithUsedUpList());

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task UpperRemovalOptionIsNotPickedImmediatelyAfterTheListIsUsedUp()
    {
        var task = TaskWithUsedUpList();
        task.RunState.EventRandom = new FixedRandom(0);

        var result = await new Scene(UsedUpList())
            .EventOption(LeftX, "移除1张卡牌", y: 0.90)
            .EventOption(MiddleX, "获得信用点")
            .RunAsync(task);

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task EmptyRemovalListCountsAsUsedUp()
    {
        var task = new ChaosModeTask();
        task.RunState.EventRandom = new FixedRandom(0);

        var result = await new Scene(Config((RemovalListKey, Array.Empty<string>()), ("任务优先级", new[] { "移除" })))
            .EventOption(LeftX, "移除1张卡牌")
            .EventOption(MiddleX, "获得信用点")
            .RunAsync(task);

        AssertOptionClicked(result.Input, MiddleX);
    }

    [Fact]
    public async Task EventRemovalCountsTowardTheListBeforeTheNextEventDecision()
    {
        // 事件删卡页删掉列表里的卡 → 点「移除」记账 → 下一个事件里删卡选项已经排到最后。
        var task = new ChaosModeTask();
        var config = Config((RemovalListKey, new[] { "剑幕" }), ("任务优先级", new[] { "移除" }));
        var selectPage = RemovalPage(1, config).DeckCard("skill_in_deck", 0.30, 0.25, "剑幕", "技能");
        await selectPage.RunAsync(task);
        Assert.Single(task.RunState.PendingRemovedCards);

        await new Scene(config).Text("移除", RemoveButtonRegion).RunAsync(task);
        Assert.Equal(1, task.RunState.RemovedListCardCounts["剑幕"]);

        task.RunState.EventRandom = new FixedRandom(0);
        var result = await new Scene(config)
            .EventOption(LeftX, "移除1张卡牌")
            .EventOption(MiddleX, "获得信用点")
            .RunAsync(task);

        AssertOptionClicked(result.Input, MiddleX);
    }

    // ================================================================ 刷空档已删除

    [Fact]
    public void AdaptationDistortionRouteIsNoLongerRegistered()
    {
        var routes = ChaosModeTask.GetFrameRoutePriorities();

        Assert.DoesNotContain(routes, route => route.Id == "disable-adaptation-distortion");
    }

    // ================================================================ 辅助方法

    private static Dictionary<string, object> Config(params (string Key, object Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static Scene RemovalPage(
        int count,
        IReadOnlyDictionary<string, object> config,
        bool multiPage = false,
        string? prompt = null)
    {
        var scene = new Scene(config, multiPage);
        scene.Lines.Add(LineRel(prompt ?? $"请选择{count}张移除卡牌", 0.198, 0.039, width: 220));
        return scene;
    }

    private static void AssertPoint(RelativePoint point, double x, double y)
    {
        Assert.InRange(point.X, x - 0.004, x + 0.004);
        Assert.InRange(point.Y, y - 0.004, y + 0.004);
    }

    private static void AssertSingleClickCenterOf(RecordingInput input, OcrTextRegion region)
    {
        var click = Assert.Single(input.Clicks);
        AssertPoint(click, (region.X + (region.Width / 2d)) / Width, (region.Y + (region.Height / 2d)) / Height);
    }

    /// <summary>事件选项：点击点 = 描述区域 (x − 0.119, y − 0.208)-(x + 0.122, y − 0.021) 的中心，连点两次。</summary>
    private static void AssertOptionClicked(RecordingInput input, double iconX, double iconY = OptionY)
    {
        Assert.Equal(2, input.Clicks.Count);
        Assert.All(input.Clicks, click => AssertPoint(
            click,
            ((iconX - 0.119) + (iconX + 0.122)) / 2,
            ((iconY - 0.208) + (iconY - 0.021)) / 2));
    }

    private static OcrTextLine LineRel(string text, double x, double y, int width = 80, int height = 24)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((x * Width) - (width / 2d)),
                (int)Math.Round((y * Height) - (height / 2d)),
                width,
                height));

    private sealed record RunResult(bool Handled, RecordingInput Input, IReadOnlyList<string> Logs);

    /// <summary>一帧画面：OCR 文字 + 特征框 + 配置。同一个任务可以连续跑多个 Scene（帧序号全局递增）。</summary>
    private sealed class Scene(IReadOnlyDictionary<string, object> config, bool multiPage = false)
    {
        public List<OcrTextLine> Lines { get; } = [];

        public RegionMatcher Matcher { get; } = new();

        public RecordingInput Input { get; } = new();

        public IReadOnlyList<string> Logs { get; private set; } = [];

        public Scene Text(string text, OcrTextRegion region)
        {
            Lines.Add(new OcrTextLine(text, 0.99, region));
            return this;
        }

        public Scene Text(string text, double x, double y)
        {
            Lines.Add(LineRel(text, x, y));
            return this;
        }

        /// <summary>卡组里的一张卡；点击点 = 名称中心 (x + 0.0405, y − 0.027)。</summary>
        public Scene DeckCard(string feature, double x, double y, string name, string type, string description = "卡牌描述")
        {
            Matcher.Add(feature, x, y);
            Lines.Add(LineRel(name, x + 0.0405, y - 0.027));
            Lines.Add(LineRel(type, x + 0.0475, y, width: 60));
            Lines.Add(LineRel(description, x + 0.0315, y + 0.1905, width: 120));
            return this;
        }

        /// <summary>咒术卡：hex_in_deck 高置信度，只有名称。</summary>
        public Scene HexCard(double x, double y, string name)
        {
            Matcher.Add("hex_in_deck", x, y, 0.95);
            Lines.Add(LineRel(name, x + 0.0405, y - 0.027));
            return this;
        }

        /// <summary>选卡页左侧的刷存档主战员头像（target_member_in_select_card），中心 x 0.144。</summary>
        public Scene Avatar(double y)
        {
            Matcher.Add("target_member_in_select_card", 0.144, y, 0.9);
            return this;
        }

        /// <summary>事件选项：event1 图标 + 上方描述文字。</summary>
        public Scene EventOption(double iconX, string description, double y = OptionY)
        {
            Matcher.Add("event1", iconX, y, 0.96, width: 40, height: 20);
            Lines.Add(LineRel(description, iconX, y - 0.11, width: 160, height: 30));
            return this;
        }

        public async Task<RunResult> RunAsync(ChaosModeTask task)
        {
            var frame = CreateFrame();
            if (multiPage)
            {
                // 滚动条区域画一段白色滑块（不碰顶部 / 底部探测点）：卡组不止一页。
                PaintRect(frame, 1562, 180, 18, 200);
            }

            var context = new TaskContext(
                "card-removal-rules",
                UiProfile.WindowsPc,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                new FrameSource(frame),
                Input,
                taskConfig: config,
                ocr: new StaticOcr(new OcrFrameResult(string.Join(" ", Lines.Select(line => line.Text)), 0.99, [.. Lines])),
                featureMatcher: Matcher);
            var handled = await task.RunOnceAsync(context, CancellationToken.None);
            Logs = context.GetRecentLogs();
            return new RunResult(handled, Input, Logs);
        }
    }

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[Width * Height * 4];
        for (var index = 3; index < pixels.Length; index += 4)
        {
            pixels[index] = 255;
        }

        return new BgraFrame(Width, Height, pixels);
    }

    private static void PaintRect(BgraFrame frame, int x, int y, int width, int height)
    {
        for (var row = y; row < y + height && row < frame.Height; row++)
        {
            var offset = (row * frame.Stride) + (x * 4);
            for (var column = x; column < x + width && column < frame.Width; column++)
            {
                frame.Pixels[offset] = 255;
                frame.Pixels[offset + 1] = 255;
                frame.Pixels[offset + 2] = 255;
                offset += 4;
            }
        }
    }

    /// <summary>random.choice 固定选第 N 个。</summary>
    private sealed class FixedRandom(int pick) : Random
    {
        public override int Next(int maxValue) => Math.Min(pick, maxValue - 1);
    }

    /// <summary>按搜索区域（框中心）和阈值（缺省 0.8）过滤的特征匹配器。</summary>
    private sealed class RegionMatcher : IFeatureMatcher
    {
        private readonly List<FeatureBox> _boxes = [];

        public void Add(string name, double x, double y, double confidence = 0.99, int width = 40, int height = 40)
            => _boxes.Add(new FeatureBox(
                name,
                (int)Math.Round((x * Width) - (width / 2d)),
                (int)Math.Round((y * Height) - (height / 2d)),
                width,
                height,
                confidence));

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => _boxes
                .Where(box => string.Equals(box.FeatureName, featureName, StringComparison.Ordinal))
                .Where(box => box.Confidence >= (threshold ?? 0.8))
                .Where(box => region is null
                              || (box.CenterX(frame.Width) >= region.Left
                                  && box.CenterX(frame.Width) <= region.Right
                                  && box.CenterY(frame.Height) >= region.Top
                                  && box.CenterY(frame.Height) <= region.Bottom))
                .ToArray();
    }

    private sealed class FrameSource(BgraFrame frame) : IFrameSource
    {
        private static long _sequence = 900_000;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private Lease Next() => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class Lease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class StaticOcr(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class RecordingInput : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public List<(RelativePoint Point, int Notches)> Scrolls { get; } = [];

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
        {
            Scrolls.Add((point, wheelNotches));
            return ValueTask.CompletedTask;
        }

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
