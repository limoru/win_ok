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
/// 批次 F2：卡牌奖励、选卡、闪光效果、卡牌分配、复制主战员与 Python 流程图逐节点对照
/// （h.handle_card_reward(.2)、h.handle_select_card、h.handle_view_original(.2)、h.handle_card_assign(.2)、
/// h.handle_copy_member、r.card-recognition(.2)、r.select-card(.2/.3)）。
/// 坐标都是 1600×900 画面上的相对坐标；卡牌文字按 Python 的名称 / 类型 / 描述偏移摆放。
/// </summary>
public sealed class ChaosCardFlowParityTests
{
    private const int Width = 1600;
    private const int Height = 900;

    // ------------------------------------------------------------------ 纯规则

    [Fact]
    public void RewardCardNeedsContainmentAndEditDistanceWithinOne()
    {
        var cards = new[]
        {
            Card("梦之边境之歌", 0.1),
            Card("剑雨", 0.4),
            Card("梦之边境+", 0.7)
        };

        // 优先级外层：「梦之边境」排在前面，所以先于「剑雨」；卡名多 2 个字的不算。
        var choice = ChaosCardFlowLogic.ChooseRewardCard(cards, ["", "梦之边境", "剑雨"]);
        Assert.NotNull(choice);
        Assert.Equal("梦之边境+", choice.Value.Card.Name);
        Assert.Equal("梦之边境", choice.Value.Priority);

        // 只写关键字（编辑距离 > 1）匹配不上。
        Assert.Null(ChaosCardFlowLogic.ChooseRewardCard(cards, ["边境"]));
    }

    [Theory]
    [InlineData("剑雨", "剑雨", true)]
    [InlineData("剑雨", "剑雨+", true)]
    [InlineData("剑雨", "剑", true)]
    [InlineData("剑雨", "剑雨之歌", false)]
    [InlineData("", "剑", true)]
    [InlineData("", "剑雨", false)]
    public void EditDistanceFollowsPython(string first, string second, bool expected)
        => Assert.Equal(expected, ChaosCardFlowLogic.EditDistanceWithin(first, second, 1));

    [Fact]
    public void MeditationNamesNeedContainmentAndEditDistance()
    {
        var cards = new[] { Card("剑雨+", 0.1), Card("展开极光之歌", 0.4) };

        var matched = ChaosCardFlowLogic.MatchingMeditationCardNames(["剑雨", "展开极光", "缕光芒"], cards);

        Assert.Equal(["剑雨"], matched);
    }

    [Theory]
    [InlineData("2/3", true, 2)]
    [InlineData(" 0 / 3 ", true, 0)]
    [InlineData("12/3", false, 0)]
    [InlineData("2/4", false, 0)]
    [InlineData("刷新2/3", false, 0)]
    public void RefreshCounterIsOneDigitOverThree(string text, bool expected, int remaining)
    {
        Assert.Equal(expected, ChaosCardFlowLogic.TryParseRefreshCounter(text, out var parsed));
        Assert.Equal(remaining, parsed);
    }

    [Fact]
    public void SelectCardFlashFilterOnlyTrimsKeyword()
    {
        var card = Card("剑雨", 0.1, description: "感应：生成2张极光剑");

        Assert.Equal("剑雨感应", ChaosCardFlowLogic.MatchFlashPriorityKeyword(card, [" 剑雨感应 "]));
        // select_card 只去首尾空白：中间的空格要按顺序出现在原文里，这里原文没有空格。
        Assert.Null(ChaosCardFlowLogic.MatchFlashPriorityKeyword(card, ["剑雨 感应"]));
        Assert.Null(ChaosCardFlowLogic.MatchFlashPriorityKeyword(card, ["   "]));
    }

    [Fact]
    public void BottomToTopOrdersByYThenX()
    {
        var ordered = ChaosCardFlowLogic.OrderBottomToTop(
        [
            Card("A", 0.3, y: 0.2),
            Card("B", 0.5, y: 0.6),
            Card("C", 0.7, y: 0.6)
        ]);

        Assert.Equal(["C", "B", "A"], ordered.Select(card => card.Name));
    }

    // ------------------------------------------------------------------ r.card-recognition

    [Fact]
    public void DeckRecognitionKeepsHighConfidenceHexCardWithNameOnly()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine>();
        matcher.AddRel("hex_in_deck", 0.30, 0.25, 0.95);
        lines.Add(LineRel("诅咒之痕", 0.3405, 0.223));
        matcher.AddRel("attack_in_deck", 0.50, 0.25, 0.95);
        lines.Add(LineRel("斩击", 0.5405, 0.223));
        matcher.AddRel("hex_in_deck_tw", 0.70, 0.25, 0.85);
        lines.Add(LineRel("低置信咒术", 0.7405, 0.223));

        var cards = ChaosCardRecognition.RecognizeDeck(CreateFrame(), Ocr([.. lines]), matcher);

        // 只看名称名单（hex_in_deck / hex_in_deck_tw，置信度 > 0.90）里的卡缺类型、描述也保留。
        var card = Assert.Single(cards);
        Assert.Equal("诅咒之痕", card.Name);
        Assert.False(card.Selected);
    }

    [Fact]
    public void DeckRecognitionMarksGoldBorderedCardAsSelected()
    {
        var frame = CreateFrame();
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine>();
        DeckCard(matcher, lines, "attack_in_deck", 0.30, 0.25, "已选卡");
        DeckCard(matcher, lines, "attack_in_deck", 0.50, 0.25, "未选卡");
        PaintGoldBorder(frame, 0.30, 0.25);

        var cards = ChaosCardRecognition.RecognizeDeck(frame, Ocr([.. lines]), matcher);

        Assert.Equal(2, cards.Count);
        Assert.True(cards.Single(card => card.Name == "已选卡").Selected);
        Assert.True(cards.Single(card => card.Name == "已选卡").GoldBorderScore >= 0.25);
        Assert.False(cards.Single(card => card.Name == "未选卡").Selected);
    }

    [Fact]
    public void LiveRun1201DeckCardWithoutAnOcrNameIsReadAgainFromItsNameStrip()
    {
        // 实机 12-31 12:01：「主厨的御用助手」的卡名整屏 OCR 两帧都没读到，卡被丢掉，选卡页点了「取消」。
        // 卡名为空时用补读回调再读卡名那一条；补读也读不到才丢。
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine>();
        DeckCard(matcher, lines, "attack_in_deck", 0.30, 0.25, "采摘时刻");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.25, "主厨的御用助手");
        DeckCard(matcher, lines, "skill_in_deck", 0.70, 0.25, "充能特调");
        lines.RemoveAll(line => line.Text is "主厨的御用助手" or "充能特调");
        var asked = new List<FeatureSearchRegion>();

        var cards = ChaosCardRecognition.RecognizeDeck(
            CreateFrame(),
            Ocr([.. lines]),
            matcher,
            readMissingName: region =>
            {
                asked.Add(region);
                return region.Left < 0.6 ? "主厨的御用助手" : string.Empty;
            });

        Assert.Equal(["采摘时刻", "主厨的御用助手"], cards.Select(card => card.Name));
        Assert.Equal(2, asked.Count);
        Assert.InRange(asked[0].Top, 0.20, 0.21);
        Assert.Equal(
            ["采摘时刻"],
            ChaosCardRecognition.RecognizeDeck(CreateFrame(), Ocr([.. lines]), matcher).Select(card => card.Name));
    }

    // ------------------------------------------------------------------ h.handle_card_reward

    [Fact]
    public async Task CardRewardClicksTargetCardBeforePriority()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher);
        matcher.AddRel("target", 0.40, 0.25);
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.40 - 0.0975, 0.25 + 0.2460);
    }

    // 「刷初始卡牌」已删除（用户 12/28）：旧方案里还存着这个键时，第一个节点之前也只按「奖励页卡牌列表」
    // 选卡，不置顶、不打开菜单重开（由原来的刷初始卡牌测试改写）。
    [Fact]
    public async Task CardRewardIgnoresLegacyInitialCardKeyOnFirstNode()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher, "剑雨", "斩击", "梦之边境");
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("刷初始卡牌", "梦之边境"), (ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨" })),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.10 + 0.065, 0.30 - 0.0405);
        Assert.False(harness.Logged("刷初始卡牌"));
        Assert.False(harness.State.IsEscaped);
    }

    [Fact]
    public async Task CardRewardWithLegacyInitialCardKeyAndEmptyListSkipsOnFirstNode()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher, "斩击", "梦之边境+", "防御");
        lines.Add(LineRel("跳过", 0.745, 0.933));
        var harness = new Harness(CreateFrame(), matcher, Config(("刷初始卡牌", "梦之边境")), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.745, 0.933);
        Assert.True(harness.Logged("奖励页卡牌列表为空"));
        Assert.False(harness.Logged("刷初始卡牌"));
    }

    [Fact]
    public async Task CardRewardPriorityRejectsNamesLongerThanOneCharacter()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher, "梦之边境之歌", "斩击", "梦之边境+");
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "梦之边境" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.70 + 0.065, 0.30 - 0.0405);
    }

    [Fact]
    public async Task CardRewardWithThreeCardsAndNoRefreshCounterSkipsAtOnce()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher);
        lines.Add(LineRel("跳过", 0.745, 0.933));
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.745, 0.933);
    }

    [Fact]
    public async Task CardRewardWithFewerThanThreeCardsWaitsOneFrameBeforeSkipping()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { LineRel("卡牌奖励", 0.49, 0.06) };
        BigCard(matcher, lines, "attack", 0.10, 0.30, "斩击");
        BigCard(matcher, lines, "skill", 0.40, 0.30, "防御", "技能");
        lines.Add(LineRel("跳过", 0.745, 0.933));
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(1, harness.State.CardRewardRetryAttempt);

        Assert.True(await harness.RunAsync());
        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.745, 0.933);
        Assert.Equal(0, harness.State.CardRewardRetryAttempt);
    }

    [Fact]
    public async Task CardRewardWaitsForRefreshCountersThenClicksEveryRemainingOne()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher);
        lines.Add(LineRel("2/3", 0.25, 0.80));
        lines.Add(LineRel("0/3", 0.55, 0.80));
        lines.Add(LineRel("跳过", 0.745, 0.933));
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "不存在" })), Ocr([.. lines]));

        // 看到了刷新计数但可点的不到 3 个：最多再等 2 帧（Python 两次 sleep + 重新 OCR）。
        Assert.True(await harness.RunAsync());
        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);

        Assert.True(await harness.RunAsync());
        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.25, 0.80);
    }

    [Fact]
    public async Task CardRewardClicksAllThreeRefreshCountersAtOnce()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher);
        lines.Add(LineRel("1/3", 0.25, 0.80));
        lines.Add(LineRel("2/3", 0.55, 0.80));
        lines.Add(LineRel("3/3", 0.85, 0.80));
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Equal(3, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[0], 0.25, 0.80);
        AssertPoint(harness.Input.Clicks[2], 0.85, 0.80);
    }

    [Fact]
    public async Task CardRewardTitleMissIsNotHandledAsReward()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = RewardPage(matcher);
        lines.RemoveAt(0);
        lines.Add(LineRel("其他页面", 0.49, 0.06));
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨" })), Ocr([.. lines]));

        await harness.RunAsync();

        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, 0.765, 0.2595));
        Assert.False(harness.Logged("检测到卡牌奖励页面"));
    }

    // ------------------------------------------------------------------ h.handle_select_card / r.select-card

    [Fact]
    public async Task EventRemovalSkipsHexCardsAndRemovesABaseCard()
    {
        // 批次 R（用户规则）：原测试 RemovalOnSinglePageRemovesHexCardBeforeBaseCards 期望先删咒术卡；
        // 现在咒术卡不删，事件删卡列表卡不够时删基础卡（未配置刷存档主战员：谁的都可以）。
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "attack_in_deck", 0.30, 0.60, "打击");
        matcher.AddRel("hex_in_deck", 0.50, 0.25, 0.95);
        lines.Add(LineRel("诅咒之痕", 0.5405, 0.223));
        var harness = new Harness(CreateFrame(), matcher, Config(("移除卡牌列表", new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.3405, 0.573);
        Assert.Empty(harness.Input.Scrolls);
        Assert.Equal(1, harness.State.PendingRemovedCardCount);
    }

    [Fact]
    public async Task RemovalPrefersBaseCardsFromBottomToTop()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择2张移除卡牌") };
        DeckCard(matcher, lines, "attack_in_deck", 0.30, 0.25, "打击", "基础攻击");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.60, "防御", "基础技能");
        DeckCard(matcher, lines, "skill_in_deck", 0.70, 0.60, "剑雨", "技能");
        var harness = new Harness(CreateFrame(), matcher, Config(("移除卡牌列表", Array.Empty<string>())), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Equal(2, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[0], 0.5405, 0.573);
        AssertPoint(harness.Input.Clicks[1], 0.3405, 0.223);
        Assert.Equal(2, harness.State.PendingRemovedCardCount);
    }

    [Fact]
    public async Task ShopRemovalCancelsInsteadOfRemovingUnlistedBaseCards()
    {
        // 批次 R：「优先移除基础牌」已删除；商店删卡本来就不删列表外的卡（原测试去掉了这个键）。
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌"), LineRel("取消", 0.70, 0.94) };
        DeckCard(matcher, lines, "attack_in_deck", 0.30, 0.25, "打击", "基础攻击");
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("移除卡牌列表", new[] { "不存在" })),
            Ocr([.. lines]));
        harness.State.PendingShopRemoval = true;

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.Equal(0, harness.State.PendingRemovedCardCount);
        Assert.False(harness.State.PendingShopRemoval);
    }

    [Fact]
    public async Task EventRemovalWithoutSkipOrCancelWaitsOneRoundFirst()
    {
        // 用户规则：事件删卡页没有可删的卡、也没有「跳过 / 取消」时第一轮只等待；
        // 下一轮仍是这样才兜底删刷存档主战员以外主战员的卡（见 ChaosCardRemovalRulesTests）。
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.60, "水之伞", "技能");
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("移除卡牌列表", new[] { "不存在" })),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(0, harness.State.PendingRemovedCardCount);
        Assert.Equal(CardSelectPhase.Done, harness.State.CardSelectPhase);
        Assert.Equal(1, harness.State.EventRemovalNoExitStrikes);
        Assert.True(harness.Logged("下一轮仍是这样就删一张刷存档主战员以外主战员的卡牌"));
    }

    [Fact]
    public async Task RemovalScrollsUpForBaseCardsAfterReachingTheBottom()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        PaintRect(frame, 1566, 756, 10, 10, 255, 255, 255);
        var matcher = new RegionFeatureMatcher();
        var bottomPage = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, bottomPage, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var upperPage = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(new RegionFeatureMatcher(), upperPage, "skill_in_deck", 0.30, 0.25, "打击", "基础攻击");
        var harness = new Harness(frame, matcher, Config(("移除卡牌列表", Array.Empty<string>())), Ocr([.. bottomPage]), Ocr([.. upperPage]));

        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);
        var scroll = Assert.Single(harness.Input.Scrolls);
        AssertPoint(scroll.Point, 0.252, 0.179);
        // 批次 W1：向上回滚 +3 → +9。
        Assert.Equal(9, scroll.Notches);
        Assert.Equal(CardSelectPhase.Up, harness.State.CardSelectPhase);

        Assert.True(await harness.RunAsync());
        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
        Assert.Equal(1, harness.State.PendingRemovedCardCount);
    }

    [Fact]
    public async Task RemovalScrollsDownWhileThePageIsNotTheLast()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "attack_in_deck", 0.30, 0.25, "打击", "基础攻击");
        var harness = new Harness(frame, matcher, Config(("移除卡牌列表", new[] { "水之伞" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        // 不止一页、底部点不是白色：先往下翻找配置卡，基础牌要到最后一页才删。
        Assert.Empty(harness.Input.Clicks);
        var scroll = Assert.Single(harness.Input.Scrolls);
        AssertPoint(scroll.Point, 0.251, 0.735);
        // 批次 W1：卡牌列表一次滚 9 格（原 Python 3 格）。
        Assert.Equal(-9, scroll.Notches);
        Assert.Equal(1, harness.State.CardSelectDownScrolls);
    }

    [Fact]
    public async Task LegacyEmptyDeckKeyNoLongerRemovesTargetMemberRowFirst()
    {
        // 批次 R：「刷空档」已删除。原测试 RerollEmptyDeckRemovesTargetMemberRowFirst 期望先删目标主战员同排卡；
        // 旧方案里还存着「刷空档 = true」时，照样先删列表里的卡。
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.60, "剑雨", "技能");
        matcher.AddRel("target_member_in_select_card", 0.144, 0.60, 0.9);
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("移除卡牌列表", new[] { "水之伞" }), ("刷空档", true)),
            Ocr([.. lines]));
        harness.State.SaveTargetMember = true;

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
        Assert.Empty(harness.Input.Scrolls);
    }

    [Fact]
    public async Task RemovalWithoutRerollEmptyDeckIgnoresTargetMemberRow()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        DeckCard(matcher, lines, "skill_in_deck", 0.50, 0.60, "剑雨", "技能");
        matcher.AddRel("target_member_in_select_card", 0.144, 0.60, 0.9);
        var harness = new Harness(CreateFrame(), matcher, Config(("移除卡牌列表", new[] { "水之伞" })), Ocr([.. lines]));
        harness.State.SaveTargetMember = true;

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
    }

    [Fact]
    public async Task SelectCardScrollsMemberListToTargetMemberFirst()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张复制卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var harness = new Harness(frame, matcher, Config(("复制卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));
        harness.State.SaveTargetMember = true;

        Assert.True(await harness.RunAsync());

        // 已保存目标主战员头像但不在屏幕上：先向下翻，不选卡。
        // 批次 W1：改在卡牌列表已知有效的滚动点 (0.251, 0.735) 滚（原 Python 在头像列中心 (0.144, 0.384)）。
        // 批次 W5（用户 2026-12-29）：步长 3 格 → 6 格。
        Assert.Empty(harness.Input.Clicks);
        var scroll = Assert.Single(harness.Input.Scrolls);
        AssertPoint(scroll.Point, 0.251, 0.735);
        Assert.Equal(-6, scroll.Notches);
        Assert.Equal(1, harness.State.CardSelectTargetScrolls);
    }

    [Fact]
    public async Task SelectCardWithoutSavedTargetMemberDoesNotScrollMembers()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张复制卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var harness = new Harness(frame, matcher, Config(("复制卡牌列表", new[] { "剑雨" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.3405, 0.223);
        Assert.Empty(harness.Input.Scrolls);
        Assert.True(harness.State.PendingCardSelectionConfirm);
    }

    [Fact]
    public async Task GoldBorderedCardCountsAsAlreadySelected()
    {
        var frame = CreateFrame();
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        PaintGoldBorder(frame, 0.30, 0.25);
        var harness = new Harness(frame, matcher, Config(("移除卡牌列表", new[] { "水之伞" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        // Python sync_visible_selected：金边已选中的卡记入已选张数，不会再点（再点会取消选中）。
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(1, harness.State.CardSelectSelected);
        Assert.Equal(CardSelectPhase.Done, harness.State.CardSelectPhase);
    }

    [Fact]
    public async Task FlashSelectionExcludesCardsAlreadyMatchingFlashPriority()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张闪光卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能", "感应：生成2张极光剑");
        DeckCard(matcher, lines, "attack_in_deck", 0.50, 0.25, "展开极光", "攻击", "造成伤害");
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(
                ("闪光卡牌列表", new[] { "剑雨", "展开极光" }),
                ("闪光优先级", new[] { "剑雨感应" }),
                ("需要冥想的卡牌", new[] { "剑雨" })),
            Ocr([.. lines]));
        harness.State.MeditationCards["剑雨"] = true;

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.5405, 0.223);
        Assert.False(harness.State.MeditationCards["剑雨"]);
        Assert.True(harness.State.PendingCardSelectionConfirm);
    }

    [Fact]
    public async Task SelectCardContinuesWhenCardsAreMissedButTheActionButtonIsThere()
    {
        var harness = new Harness(
            CreateFrame(),
            new RegionFeatureMatcher(),
            Config(("移除卡牌列表", new[] { "水之伞" })),
            Ocr(Prompt("请选择1张移除卡牌"), LineRel("移除", 0.80, 0.94)));

        Assert.True(await harness.RunAsync());

        // 漏识别但底部有「移除」按钮：继续选卡流程（只有一页、没有卡可点、也没有跳过 / 取消）。
        Assert.True(harness.Logged("首次识别卡牌漏识别"));
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(CardSelectPhase.Done, harness.State.CardSelectPhase);
    }

    [Fact]
    public async Task SelectCardStopsWhenAScrolledPageHasNoCardsAndNoButton()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var firstPage = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, firstPage, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var emptyPage = Ocr(Prompt("请选择1张移除卡牌"));
        var harness = new Harness(frame, matcher, Config(("移除卡牌列表", new[] { "水之伞" })), Ocr([.. firstPage]), emptyPage);

        Assert.True(await harness.RunAsync());
        Assert.Single(harness.Input.Scrolls);

        await harness.RunAsync();

        Assert.True(harness.Logged("向下滚动后未识别到卡牌或操作按钮，终止选卡"));
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(CardSelectPhase.None, harness.State.CardSelectPhase);
    }

    [Fact]
    public async Task SelectCardStopsScrollingDownAfterTwentyScrolls()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌"), LineRel("取消", 0.70, 0.94) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var harness = new Harness(
            frame,
            matcher,
            Config(("移除卡牌列表", new[] { "水之伞" })),
            Ocr([.. lines]));
        // 批次 R：原测试用「优先移除基础牌 = false」让到底后直接取消；该键已删除，改用商店删卡（到底后直接取消）。
        harness.State.PendingShopRemoval = true;
        // 会话已经向下翻了 20 次（Python max_scrolls）。
        harness.State.CardSelectPhase = CardSelectPhase.Down;
        harness.State.CardSelectAction = "移除";
        harness.State.CardSelectCount = 1;
        harness.State.CardSelectDownScrolls = 20;
        harness.State.CardSelectFrameSequence = long.MaxValue / 2;

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Scrolls);
        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.True(harness.Logged("向下滚动已达到20次限制"));
    }

    [Fact]
    public async Task FlashSelectionWithoutCardsOrButtonClicksSkip()
    {
        var harness = new Harness(
            CreateFrame(),
            new RegionFeatureMatcher(),
            Config(("闪光卡牌列表", new[] { "剑雨" })),
            Ocr(Prompt("请选择1张闪光卡牌"), LineRel("跳过", 0.75, 0.93)));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.75, 0.93);
    }

    [Fact]
    public async Task FlashSelectionCancelResetsPendingMeditation()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张闪光卡牌"), LineRel("取消", 0.70, 0.94) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "水之伞", "技能");
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("闪光卡牌列表", new[] { "剑雨" }), ("需要冥想的卡牌", new[] { "剑雨" })),
            Ocr([.. lines]));
        harness.State.MeditationCards["剑雨"] = true;

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.False(harness.State.MeditationCards["剑雨"]);
    }

    [Fact]
    public async Task CopySelectionPrefersCancelOverAnyCardWhenListMisses()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张复制卡牌"), LineRel("取消", 0.70, 0.94) };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var harness = new Harness(CreateFrame(), matcher, Config(("复制卡牌列表", new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.70, 0.94);
        Assert.False(harness.State.PendingCardSelectionConfirm);
    }

    [Fact]
    public async Task AndroidProfileSwipesInsteadOfScrolling()
    {
        var frame = CreateFrame();
        PaintScrollbarThumb(frame);
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine> { Prompt("请选择1张移除卡牌") };
        DeckCard(matcher, lines, "skill_in_deck", 0.30, 0.25, "剑雨", "技能");
        var harness = new Harness(
            frame,
            matcher,
            Config(("移除卡牌列表", new[] { "水之伞" })),
            null,
            null,
            UiProfile.AndroidMobile,
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Scrolls);
        var swipe = Assert.Single(harness.Input.Swipes);
        AssertPoint(swipe.From, 0.251, 0.735);
        // 批次 W1：安卓一次拖 0.5（原 Python 0.25）。
        AssertPoint(swipe.To, 0.251, 0.735 - 0.5);
    }

    // ------------------------------------------------------------------ h.handle_view_original

    [Fact]
    public async Task FlashEffectOnProcessingMemoryTitleIsNotHandled()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        lines.Add(LineRel("加工记忆", 0.50, 0.12));
        var harness = new Harness(CreateFrame(), matcher, Config(("闪光优先级", new[] { "剑雨" })), Ocr([.. lines]));

        await harness.RunAsync();

        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, 0.165, 0.2595));
        Assert.False(harness.Logged("闪光优先选择"));
    }

    [Fact]
    public async Task FlashEffectWithoutPriorityWaitsThenPicksAndMarksMeditationPending()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("闪光优先级", new[] { "不存在" }), ("需要冥想的卡牌", new[] { "剑雨" })),
            Ocr([.. lines]));

        // 第 1 次识别不算稳定（Python 至少重试 1 次）：等下一帧。
        Assert.True(await harness.RunAsync());
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(1, harness.State.FlashEffectRetryAttempt);

        Assert.True(await harness.RunAsync());
        var click = Assert.Single(harness.Input.Clicks);
        Assert.Contains(
            new[] { (0.165, 0.2595), (0.465, 0.2595), (0.765, 0.2595) },
            point => Near(click, point.Item1, point.Item2));
        Assert.True(harness.State.MeditationCards["剑雨"]);
    }

    [Fact]
    public async Task FlashEffectPriorityHitMarksMeditationDone()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("闪光优先级", new[] { "剑雨描述二" }), ("需要冥想的卡牌", new[] { "剑雨" })),
            Ocr([.. lines]));
        harness.State.MeditationCards["剑雨"] = true;

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.465, 0.2595);
        Assert.False(harness.State.MeditationCards["剑雨"]);
        // ⚙「存档保留条件」卡牌满足：记下这次闪光命中了哪一项。
        var flash = harness.State.FlashRecords["剑雨"];
        Assert.Equal("剑雨描述二", flash.MatchedPriority);
        Assert.Equal(ChaosFlashRecord.PrioritySource, flash.Source);
        Assert.Equal("剑雨描述二", flash.Description);
    }

    [Fact]
    public async Task FlashEffectRandomPickIsRecordedAsUnwanted()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        var harness = new Harness(CreateFrame(), matcher, Config(("闪光优先级", new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());
        Assert.True(await harness.RunAsync());

        Assert.Single(harness.Input.Clicks);
        var flash = Assert.Single(harness.State.FlashRecords.Values);
        Assert.Null(flash.MatchedPriority);
        Assert.Equal(ChaosFlashRecord.RandomSource, flash.Source);
        Assert.False(flash.IsWanted);
    }

    [Fact]
    public async Task FlashEffectTargetCardMarksMeditationDone()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        matcher.AddRel("target", 0.70, 0.25);
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("闪光优先级", new[] { "不存在" }), ("需要冥想的卡牌", new[] { "剑雨" })),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());
        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.70 - 0.0975, 0.25 + 0.2460);
        Assert.False(harness.State.MeditationCards["剑雨"]);
        // target 卡（游戏里玩家定的目标闪光）记为想要的闪光。
        var flash = Assert.Single(harness.State.FlashRecords.Values);
        Assert.Equal(ChaosFlashRecord.TargetSource, flash.Source);
        Assert.True(flash.IsWanted);
    }

    [Fact]
    public async Task FlashEffectUsesFreeFlashAgainBeforeRandomPick()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        matcher.AddRel("flash_again_free_button", 0.85, 0.93);
        var harness = new Harness(CreateFrame(), matcher, Config(("闪光优先级", new[] { "不存在" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());
        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.85, 0.93);
        Assert.True(harness.Logged("检测到免费再次闪光"));
    }

    [Theory]
    [InlineData("500", "100", true)]
    [InlineData("250", "100", false)]
    [InlineData("500", "600", false)]
    public async Task FlashEffectPaidFlashAgainNeedsCreditAboveThresholdAndCost(string credit, string cost, bool paid)
    {
        var matcher = new RegionFeatureMatcher();
        var lines = FlashPage(matcher);
        matcher.AddRel("flash_again_paid_button", 0.88, 0.93);
        lines.Add(LineRel(credit, 0.743, 0.05, width: 50));
        lines.Add(LineRel(cost, 0.80, 0.93, width: 40));
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(("闪光优先级", new[] { "不存在" }), ("多少信用点以上冥想", 300)),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());
        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        if (paid)
        {
            AssertPoint(click, 0.88, 0.93);
        }
        else
        {
            Assert.InRange(click.Y, 0.25, 0.27);
        }
    }

    // ------------------------------------------------------------------ h.handle_card_assign

    [Fact]
    public async Task CardAssignIgnoresLegacyInitialCardKey()
    {
        // 「刷初始卡牌」已删除：旧方案里存着「装备包」也不再算奖励优先级，列表外的卡照样跳过（原来会分配）。
        var matcher = new RegionFeatureMatcher();
        var lines = AssignPage(matcher, "装备包");
        lines.Add(LineRel("跳过", 0.74, 0.93));
        var harness = new Harness(CreateFrame(), matcher, Config(("刷初始卡牌", "装备包")), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.74, 0.93);
    }

    [Theory]
    [InlineData(false, 0.74)]
    [InlineData(true, 0.55)]
    public async Task CardAssignRefreshesOnlyWhenRewardListHasEntries(bool rewardListHasEntries, double expectedX)
    {
        var matcher = new RegionFeatureMatcher();
        var lines = AssignPage(matcher, "装备包");
        lines.Add(LineRel("刷新", 0.55, 0.93));
        lines.Add(LineRel("2/3", 0.62, 0.93, width: 40));
        lines.Add(LineRel("跳过", 0.74, 0.93));
        var harness = new Harness(
            CreateFrame(),
            matcher,
            Config(
                (ChaosModeConfigSchema.RewardPageCardListKey, rewardListHasEntries ? new[] { "另一张卡" } : Array.Empty<string>())),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, expectedX, 0.93);
    }

    [Fact]
    public async Task CardAssignClicksWhiteSkipButtonWhenOcrMissesIt()
    {
        var frame = CreateFrame();
        PaintRect(frame, (int)(0.64 * Width), (int)(0.91 * Height), (int)(0.12 * Width) + 1, (int)(0.04 * Height) + 1, 255, 255, 255);
        var matcher = new RegionFeatureMatcher();
        var lines = AssignPage(matcher, "装备包");
        var harness = new Harness(frame, matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.703, 0.931);
        Assert.Equal(0, harness.State.NeutralCardCount);
    }

    [Fact]
    public async Task CardAssignMemoryCardWithoutSkipIsAssigned()
    {
        var frame = CreateFrame();
        PaintRect(frame, (int)(0.64 * Width), (int)(0.91 * Height), (int)(0.12 * Width) + 1, (int)(0.04 * Height) + 1, 255, 255, 255);
        var matcher = new RegionFeatureMatcher();
        var lines = AssignPage(matcher, "残缺的记忆");
        var harness = new Harness(frame, matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "剑雨" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        // Python 6449：卡名含「记忆」时不看白色跳过按钮，照样分给主战员。
        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.756, 0.344);
    }

    [Fact]
    public async Task CardAssignToTargetMemberRecordsDeckCardAcrossLayers()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = AssignPage(matcher, "装备包");
        matcher.AddRel("leveltag", 0.45, 0.55, size: 20);
        matcher.AddRel("target_member_small", 0.56, 0.52, 0.9);
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "装备包" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.756, 0.55);
        Assert.Equal("装备包描述", harness.State.MemberDeckCards["装备包"]);

        harness.State.ResetLayer();
        Assert.Equal("装备包描述", harness.State.MemberDeckCards["装备包"]);
        harness.State.ResetMission();
        Assert.Empty(harness.State.MemberDeckCards);
    }

    [Fact]
    public async Task CardAssignSkipsMembersThatCannotReceiveTheCard()
    {
        var matcher = new RegionFeatureMatcher();
        var lines = AssignPage(matcher, "装备包");
        matcher.AddRel("leveltag", 0.45, 0.55, size: 20);
        // 1 号主战员等级标签往右 0.0615、往上 0.0795 处写着「无法获得」。
        lines.Add(LineRel("无法获得", 0.45 + 0.0615, 0.344 - 0.0795));
        var harness = new Harness(CreateFrame(), matcher, Config((ChaosModeConfigSchema.RewardPageCardListKey, new[] { "装备包" })), Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, 0.756, 0.55);
        Assert.Empty(harness.State.MemberDeckCards);
    }

    // ------------------------------------------------------------------ h.handle_copy_member

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyMemberBurstCaptureOnlyRunsInFastMode(bool stableMode)
    {
        var frame = CreateFrame();
        var frames = new CountingFrameSource(frame);
        var harness = new Harness(
            frame,
            new RegionFeatureMatcher(),
            Config(
                (ChaosModeConfigSchema.StableModeKey, stableMode),
                (ChaosModeConfigSchema.StableSettleDelayKey, 200)),
            null,
            frames,
            UiProfile.WindowsPc,
            Ocr(LineRel("选择要复制卡牌的主战员", 0.502, 0.932, width: 300)));
        // 上一帧已经点过候选主战员，这一帧单帧没认出 copymemberconfirm。
        harness.State.CopyMemberAttemptIndex = 1;
        harness.State.CopyMemberCandidateClickedAt = DateTimeOffset.UtcNow;

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Clicks);
        if (stableMode)
        {
            // 稳定模式：连拍直接放弃，等下一轮用新的稳定帧判断，不另拍画面。
            Assert.Equal(0, frames.CaptureNowCalls);
            Assert.True(harness.Logged("稳定模式不连拍「copymemberconfirm」"));
        }
        else
        {
            Assert.Equal(3, frames.CaptureNowCalls);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static ChaosCardInfo Card(string name, double x, double y = 0.3, string description = "描述")
        => new(name, "攻击", description, "attack", 0.99, x, y, x * Width);

    private static Dictionary<string, object> Config(params (string Key, object Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value);

    private static OcrTextLine Prompt(string text) => LineRel(text, 0.198, 0.039, width: 220);

    /// <summary>卡牌奖励页：标题 + 三张大卡（特征中心 x = 0.10 / 0.40 / 0.70，y = 0.30）。</summary>
    private static List<OcrTextLine> RewardPage(
        RegionFeatureMatcher matcher,
        string first = "斩击",
        string second = "剑雨",
        string third = "防御")
    {
        var lines = new List<OcrTextLine> { LineRel("卡牌奖励", 0.49, 0.06) };
        BigCard(matcher, lines, "attack", 0.10, 0.30, first);
        BigCard(matcher, lines, "skill", 0.40, 0.30, second, "技能");
        BigCard(matcher, lines, "enhance", 0.70, 0.30, third, "强化");
        return lines;
    }

    /// <summary>闪光效果页：右上「查看原件」+ 三张大卡，第二张是「剑雨」。</summary>
    private static List<OcrTextLine> FlashPage(RegionFeatureMatcher matcher)
    {
        var lines = new List<OcrTextLine> { LineRel("查看原件", 0.890, 0.051) };
        BigCard(matcher, lines, "attack", 0.10, 0.30, "斩击", "攻击", "斩击描述一");
        BigCard(matcher, lines, "skill", 0.40, 0.30, "剑雨", "技能", "剑雨描述二");
        BigCard(matcher, lines, "enhance", 0.70, 0.30, "防御", "强化", "防御描述三");
        return lines;
    }

    /// <summary>卡牌分配页：提示 + 待分配卡（特征中心 (0.15, 0.30)）+ 1 号主战员等级标签 (0.45, 0.344)。</summary>
    private static List<OcrTextLine> AssignPage(RegionFeatureMatcher matcher, string cardName)
    {
        var lines = new List<OcrTextLine> { LineRel("请选择要接受卡牌的主战员", 0.863, 0.133, width: 300) };
        BigCard(matcher, lines, "skill", 0.15, 0.30, cardName, "技能", $"{cardName}描述");
        matcher.AddRel("leveltag", 0.45, 0.344, size: 20);
        return lines;
    }

    private static void BigCard(
        RegionFeatureMatcher matcher,
        List<OcrTextLine> lines,
        string feature,
        double x,
        double y,
        string name,
        string type = "攻击",
        string description = "卡牌描述")
    {
        matcher.AddRel(feature, x, y);
        lines.Add(LineRel(name, x + 0.065, y - 0.0405));
        lines.Add(LineRel(type, x + 0.0605, y + 0.002, width: 60));
        lines.Add(LineRel(description, x + 0.0465, y + 0.3045, width: 120));
    }

    /// <summary>卡组列表里的一张卡；点击点 = 名称区域中心 (x + 0.0405, y − 0.027)。</summary>
    private static void DeckCard(
        RegionFeatureMatcher matcher,
        List<OcrTextLine> lines,
        string feature,
        double x,
        double y,
        string name,
        string type = "基础攻击",
        string description = "卡牌描述")
    {
        matcher.AddRel(feature, x, y);
        lines.Add(LineRel(name, x + 0.0405, y - 0.027));
        lines.Add(LineRel(type, x + 0.0475, y, width: 60));
        lines.Add(LineRel(description, x + 0.0315, y + 0.1905, width: 120));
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

    /// <summary>滚动条区域 (0.976, 0.119)-(0.988, 0.858) 里画一段白色滑块，不碰顶部 / 底部探测点。</summary>
    private static void PaintScrollbarThumb(BgraFrame frame)
        => PaintRect(frame, 1562, 180, 18, 200, 255, 255, 255);

    /// <summary>按 Python 外框推算（中心 −0.047W..+0.103W）在左右两条竖边画金色（H≈21、S≈212、V=240）。</summary>
    private static void PaintGoldBorder(BgraFrame frame, double featureX, double featureY)
    {
        var centerX = featureX * Width;
        var centerY = featureY * Height;
        var left = (int)Math.Round(centerX - (Width * 0.047));
        var right = (int)Math.Round(centerX + (Width * 0.103));
        var top = (int)Math.Round(centerY - (Height * 0.061));
        var bottom = (int)Math.Round(centerY + (Height * 0.330));
        PaintRect(frame, left - 6, top, 12, bottom - top, 40, 180, 240);
        PaintRect(frame, right - 6, top, 12, bottom - top, 40, 180, 240);
    }

    private static void PaintRect(BgraFrame frame, int x, int y, int width, int height, byte blue, byte green, byte red)
    {
        for (var row = Math.Max(0, y); row < y + height && row < frame.Height; row++)
        {
            var offset = (row * frame.Stride) + (Math.Max(0, x) * 4);
            for (var column = Math.Max(0, x); column < x + width && column < frame.Width; column++)
            {
                frame.Pixels[offset] = blue;
                frame.Pixels[offset + 1] = green;
                frame.Pixels[offset + 2] = red;
                frame.Pixels[offset + 3] = 255;
                offset += 4;
            }
        }
    }

    private static void AssertPoint(RelativePoint point, double x, double y)
    {
        Assert.InRange(point.X, x - 0.004, x + 0.004);
        Assert.InRange(point.Y, y - 0.004, y + 0.004);
    }

    private static bool Near(RelativePoint point, double x, double y)
        => Math.Abs(point.X - x) <= 0.004 && Math.Abs(point.Y - y) <= 0.004;

    /// <summary>以像素中心 (centerX, centerY) 放一行 OCR 文字。</summary>
    private static OcrTextLine Line(string text, int centerX, int centerY, int width = 80, int height = 24)
        => new(text, 0.99, new OcrTextRegion(centerX - (width / 2), centerY - (height / 2), width, height));

    private static OcrTextLine LineRel(string text, double x, double y, int width = 80, int height = 24)
        => Line(text, (int)Math.Round(x * Width), (int)Math.Round(y * Height), width, height);

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private sealed class Harness
    {
        public Harness(
            BgraFrame frame,
            IFeatureMatcher matcher,
            IReadOnlyDictionary<string, object>? config,
            params OcrFrameResult[] ocr)
            : this(frame, matcher, config, null, null, UiProfile.WindowsPc, ocr)
        {
        }

        public Harness(
            BgraFrame frame,
            IFeatureMatcher matcher,
            IReadOnlyDictionary<string, object>? config,
            TaskConfigSchema? schema,
            IFrameSource? frames,
            UiProfile profile,
            params OcrFrameResult[] ocr)
        {
            Context = new TaskContext(
                "card-flow-parity",
                profile,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                frames ?? new CountingFrameSource(frame),
                Input,
                taskConfig: config,
                ocr: new SequencedOcr(ocr),
                taskConfigSchema: schema,
                featureMatcher: matcher);
        }

        public RecordingInput Input { get; } = new();

        public TaskContext Context { get; }

        public ChaosModeTask Task { get; } = new();

        public ChaosRunState State => Task.RunState;

        public async Task<bool> RunAsync()
            => await Task.RunOnceAsync(Context, CancellationToken.None);

        public bool Logged(string text)
            => Context.GetRecentLogs().Any(log => log.Contains(text, StringComparison.Ordinal));
    }

    private sealed class SequencedOcr(params OcrFrameResult[] results) : IOcrProvider
    {
        private int _index;

        public OcrFrameResult Recognize(BgraFrame frame)
        {
            // 小区域重识别（裁剪图）不推进序列，只有整帧识别才换下一份结果。
            if (frame.Width != Width || frame.Height != Height)
            {
                return results[Math.Min(Math.Max(0, _index - 1), results.Length - 1)];
            }

            var index = Math.Min(_index, results.Length - 1);
            _index++;
            return results[index];
        }
    }

    /// <summary>每次取帧都给新序号；支持主动抓帧并记录次数。</summary>
    private sealed class CountingFrameSource(BgraFrame frame) : IFrameSource, IFrameSourceCaptureNow
    {
        private static long _sequence = 50_000;

        public int CaptureNowCalls { get; private set; }

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease?> CaptureNowAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            CaptureNowCalls++;
            return ValueTask.FromResult<FrameLease?>(Next());
        }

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

    /// <summary>按搜索区域和阈值过滤的特征匹配器：只返回中心落在搜索区域里的框（和真实模板匹配一致）。</summary>
    private sealed class RegionFeatureMatcher : IFeatureMatcher
    {
        private readonly Dictionary<string, List<FeatureBox>> _boxes = new(StringComparer.Ordinal);

        /// <summary>以相对中心放一个 size×size 像素的特征框。</summary>
        public RegionFeatureMatcher AddRel(string name, double x, double y, double confidence = 0.99, int size = 40)
        {
            if (!_boxes.TryGetValue(name, out var list))
            {
                list = [];
                _boxes[name] = list;
            }

            var centerX = (int)Math.Round(x * Width);
            var centerY = (int)Math.Round(y * Height);
            list.Add(new FeatureBox(name, centerX - (size / 2), centerY - (size / 2), size, size, confidence));
            return this;
        }

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            if (!_boxes.TryGetValue(featureName, out var list))
            {
                return [];
            }

            return list
                .Where(box => region is null
                              || (box.CenterX(frame.Width) >= region.Left
                                  && box.CenterX(frame.Width) <= region.Right
                                  && box.CenterY(frame.Height) >= region.Top
                                  && box.CenterY(frame.Height) <= region.Bottom))
                .Where(box => threshold is null || box.Confidence >= threshold.Value)
                .ToArray();
        }
    }

    private sealed class RecordingInput : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public List<(RelativePoint Point, int Notches)> Scrolls { get; } = [];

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
