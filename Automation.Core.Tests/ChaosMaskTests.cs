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
/// 批次 B2a：Python #18 handle_chaos_mask_engraving（面具卡牌刻印获取页面）与
/// #23 handle_mask_card + _click_mask_card_skip（面具卡牌获得页面）。
/// 测试按流程图 h.handle_chaos_mask_engraving / h.handle_mask_card 的判断节点组织（节点名写在注释里）。
/// </summary>
public sealed class ChaosMaskTests
{
    private const int Width = 1600;
    private const int Height = 900;

    private const string Spec = "自身攻击卡牌伤害总量提升30%";
    private const string MatchedDesc = "1回合内，" + Spec;
    private const string UnmatchedDesc = "每有1层光之刻印，即可赋予全体敌人痛苦1";

    private static readonly (double X, double Y) EngravingRefresh = (0.913, 0.667);
    private static readonly (double X, double Y) ReplaceRefresh = (0.916, 0.810);
    private static readonly (double X, double Y) EngravingSkip = (0.747, 0.932);
    private static readonly (double X, double Y) Slot1 = (0.399, 0.472);
    private static readonly (double X, double Y) Slot2 = (0.399, 0.610);
    private static readonly (double X, double Y) FooterConfirm = (0.921, 0.931);
    private static readonly (double X, double Y) DetailClose = (0.513, 0.931);
    private static readonly (double X, double Y) MaskCardRefresh = (0.220, 0.931);
    private static readonly (double X, double Y) MaskCardSkip = (0.762, 0.931);

    /// <summary>三张面具卡的特征中心 x；点击点是名称区域中心 (x + 0.065, 0.30 − 0.0405)。</summary>
    private static readonly double[] CardX = [0.10, 0.40, 0.70];

    // ════════════════════════ 配置、路由、状态 ════════════════════════

    [Fact]
    public void MaskConfigKeysUsePythonDefaultsInTheGalaxySeasonGroup()
    {
        var group = ChaosModeConfigSchema.Instance.Groups.Single(item =>
            item.DisplayName == ChaosModeConfigSchema.EngravingGroupName);
        var options = group.Options.ToDictionary(option => option.Key, StringComparer.Ordinal);

        // Python ChaosMode.py:100-101。
        Assert.Equal(TaskConfigValueKind.Text, options["指定面具卡牌"].Kind);
        Assert.Equal("丢弃最多2张卡牌", options["指定面具卡牌"].DefaultValue);
        Assert.Equal(TaskConfigValueKind.Text, options["面具卡牌刻印"].Kind);
        Assert.Equal("自身攻击卡牌伤害总量提升30%", options["面具卡牌刻印"].DefaultValue);
        Assert.Contains(
            ChaosModeConfigSchema.EngravingGroupName,
            ChaosModeConfigSchema.SeasonContextGroupNames(ChaosModeConfigSchema.SongInGalaxySeason));
    }

    [Fact]
    public void MaskRoutesSitBetweenTheirPythonNeighbours()
    {
        var priorities = ChaosModeTask.GetFrameRoutePriorities()
            .ToDictionary(route => route.Id, route => route.Priority, StringComparer.Ordinal);

        // #18 在 #16 center_confirm 与 #19 equipment 之间：50–54 已占满，取 49，
        // 判定里让出中心确认弹窗（见 CenterConfirmDialogIsLeftToSharedConfirmation），效果等同排在 50 之后。
        Assert.Equal(priorities["shared-confirmation"] - 1, priorities["mask-engraving"]);
        Assert.True(priorities["mask-engraving"] > priorities["event-task"]);
        Assert.True(priorities["mask-engraving"] < priorities["copy-member"]);
        Assert.True(priorities["mask-engraving"] < priorities["main-member-flash"]);
        Assert.True(priorities["mask-engraving"] < priorities["boss-equipment-reward"]);
        Assert.True(priorities["mask-engraving"] < priorities["equipment"]);

        // #20 card_assign < #23 mask_card < #24 convert。
        Assert.True(priorities["mask-card"] > priorities["card-assign"]);
        Assert.True(priorities["mask-card"] < priorities["convert"]);
        Assert.True(priorities["mask-card"] > priorities["shared-confirmation"]);

        // 长按后的详情页：排在优先浮层 close-page 之后、其他路由之前。
        Assert.True(priorities["mask-card-owner-check"] > priorities["close-page"]);
        Assert.True(priorities["mask-card-owner-check"] < priorities["route-selection"]);
        Assert.True(priorities["mask-card-owner-check"] < priorities["memory-escape-route-page"]);

        var fallback = ChaosModeTask.GetFrameRouteFallbackContracts()
            .ToDictionary(route => route.Id, route => route.AllowFallbackWhenUnhandled, StringComparer.Ordinal);
        Assert.True(fallback["mask-engraving"]);
        Assert.True(fallback["mask-card"]);
    }

    [Fact]
    public void ReplaceWordIsRegisteredInTheFeatureTable()
        => Assert.Contains("替换", ChaosModeTask.GetRegisteredGameTextKeys());

    [Fact]
    public void ResetLayerKeepsMaskPositionAndClearsMaskFlow()
    {
        var state = PopulatedMaskState();

        state.ResetLayer();

        // Python reset_layer_status 保留 target_mask_card_position。
        Assert.Equal(1, state.TargetMaskCardPosition);
        AssertMaskFlowCleared(state);
    }

    [Fact]
    public void ResetMissionClearsMaskPositionAndMaskFlow()
    {
        var state = PopulatedMaskState();

        state.ResetMission();

        // Python reset_mission_status 把 target_mask_card_position 恢复为初始值 -1。
        Assert.Equal(-1, state.TargetMaskCardPosition);
        AssertMaskFlowCleared(state);
    }

    // ════════════════════════ #18 普通模式 ════════════════════════

    [Fact]
    public async Task EngravingIgnoresPageWithoutTitle()
    {
        // a2 否：标题处没有「面具卡牌刻印」。
        var harness = new Harness();

        await harness.RunAsync(Step(EngravingPage(UnmatchedDesc, "刷新 3/3", title: "刻印获取")));

        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, EngravingRefresh));
        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, EngravingSkip));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("确认中")]
    public async Task EngravingWaitsUntilConfirmButtonCleanMatches(string? confirmText)
    {
        // a4 否：右下角没有「确认」，或去掉符号后不正好是「确认」。
        var harness = new Harness();
        var lines = EngravingPage(UnmatchedDesc, "刷新 3/3", confirm: false);
        if (confirmText is not null)
        {
            lines.Add(LineRel(confirmText, 0.921, 0.931));
        }

        await harness.RunAsync(Step(lines));

        Assert.Empty(harness.Input.Clicks);
    }

    [Fact]
    public async Task EngravingConfirmWithSymbolsStillCounts()
    {
        // a4：_clean_match 去掉符号后比较。
        var harness = new Harness();
        var lines = EngravingPage(UnmatchedDesc, "刷新 3/3", confirm: false);
        lines.Add(LineRel("【确认】", 0.921, 0.931));

        await harness.RunAsync(Step(lines));

        AssertPoint(Assert.Single(harness.Input.Clicks), EngravingRefresh);
    }

    [Fact]
    public async Task EngravingMatchFallsThroughToGenericConfirm()
    {
        // b2 是：返回 False，交给后面的通用「确认」（Python test_matched_frame_chain_presses_confirm）。
        var harness = new Harness();

        Assert.True(await harness.RunAsync(Step(EngravingPage(MatchedDesc, "刷新 3/3"))));

        AssertPoint(Assert.Single(harness.Input.Clicks), FooterConfirm);
        Assert.True(harness.Logged($"刻印描述包含「{Spec}」，交给确认按钮处理"));
    }

    [Fact]
    public async Task EngravingMatchesTraditionalDescription()
    {
        // b2：OCR 文字和配置都转简体后比较（Python _simplify_texts / _normalize_text）。
        var harness = new Harness(Config(("游戏语言", "繁体中文")));

        await harness.RunAsync(Step(EngravingPage("1回合內，自身攻擊卡牌傷害總量提升30%", "重新整理 3/3")));

        AssertPoint(Assert.Single(harness.Input.Clicks), FooterConfirm);
    }

    [Fact]
    public async Task EngravingEmptyConfigCountsAsContained()
    {
        // 流程图注释 n0：配置留空时空文字算作「包含」，任何刻印都交给确认装上。
        var harness = new Harness(Config(("面具卡牌刻印", "  ")));

        await harness.RunAsync(Step(EngravingPage(UnmatchedDesc, "刷新 3/3")));

        AssertPoint(Assert.Single(harness.Input.Clicks), FooterConfirm);
    }

    [Fact]
    public async Task EngravingUsesConfiguredText()
    {
        var harness = new Harness(Config(("面具卡牌刻印", "光之刻印")));

        await harness.RunAsync(Step(EngravingPage(UnmatchedDesc, "刷新 3/3")));

        AssertPoint(Assert.Single(harness.Input.Clicks), FooterConfirm);
    }

    [Theory]
    [InlineData("刷新 3/3")]
    [InlineData("1/3")]
    public async Task EngravingMissWithChargesClicksRefresh(string refresh)
    {
        // b4 / b5 / b6 是：点击刷新 (0.913, 0.667)，不点确认。
        var harness = new Harness();

        Assert.True(await harness.RunAsync(Step(EngravingPage(UnmatchedDesc, refresh))));

        AssertPoint(Assert.Single(harness.Input.Clicks), EngravingRefresh);
    }

    [Theory]
    [InlineData("刷新 0/3")]
    [InlineData("刷新")]
    [InlineData(null)]
    public async Task EngravingMissWithoutChargesClicksFixedSkipNeverConfirm(string? refresh)
    {
        // b6 否 / b5 否 / b4 否 → b7 没有「跳过」文字 → 固定位置 (0.747, 0.932)。
        // Python test_clicks_skip_fixed_position_and_not_confirm / test_handler_chain_never_presses_generic_confirm。
        var harness = new Harness();

        Assert.True(await harness.RunAsync(Step(EngravingPage(UnmatchedDesc, refresh))));

        AssertPoint(Assert.Single(harness.Input.Clicks), EngravingSkip);
        Assert.True(harness.Logged("未命中指定刻印且无可刷新次数，点击跳过"));
    }

    [Fact]
    public async Task EngravingMissPrefersSkipText()
    {
        // b7 有：点「跳过」文字所在位置（Python test_prefers_skip_text_box_when_recognized）。
        var harness = new Harness();
        var lines = EngravingPage(UnmatchedDesc, "刷新 0/3");
        lines.Add(LineRel("跳过", 0.700, 0.950, width: 70));

        await harness.RunAsync(Step(lines));

        AssertPoint(Assert.Single(harness.Input.Clicks), (0.700, 0.950));
    }

    // ════════════════════════ #18 替换模式 ════════════════════════

    [Fact]
    public async Task ReplaceModeClicksSlotOneFirst()
    {
        // a7 是 → c1：点击刻印1，描述在下一帧读。
        var harness = new Harness();

        Assert.True(await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc))));

        AssertPoint(Assert.Single(harness.Input.Clicks), Slot1);
        Assert.Equal(1, harness.State.MaskEngravingSelectedSlot);
    }

    [Fact]
    public async Task ReplaceSlotOneMissAndNewMatchHandsToConfirm()
    {
        // c3 否 → d2 是：返回 False，交给通用「确认」替换刻印1。
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, UnmatchedDesc)));

        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, MatchedDesc)));

        Assert.Equal(2, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[1], FooterConfirm);
        Assert.Equal(0, harness.State.MaskEngravingSelectedSlot);
    }

    [Fact]
    public async Task ReplaceSlotOneMissWithChargesRefreshes()
    {
        // c3 否 → d2 否 → d4 / d5 / d6 是：点击刷新 (0.916, 0.810)。
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, UnmatchedDesc)));

        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, UnmatchedDesc, "刷新 2/3")));

        Assert.Equal(2, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[1], ReplaceRefresh);
        Assert.Equal(0, harness.State.MaskEngravingSelectedSlot);
    }

    [Theory]
    [InlineData("刷新 0/3")]
    [InlineData("刷新")]
    [InlineData(null)]
    public async Task ReplaceSlotOneMissWithoutChargesClicksFixedSkip(string? refresh)
    {
        // d6 否 / d5 否 / d4 否 → e1：替换模式不找「跳过」文字，直接点固定位置。
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, UnmatchedDesc)));
        var lines = ReplacePage(UnmatchedDesc, UnmatchedDesc, refresh);
        lines.Add(LineRel("跳过", 0.700, 0.950, width: 70));

        await harness.RunAsync(Step(lines));

        Assert.Equal(2, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[1], EngravingSkip);
    }

    [Fact]
    public async Task ReplaceSlotOneMatchClicksSlotTwo()
    {
        // c3 是 → c4：点击刻印2。
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, UnmatchedDesc)));

        await harness.RunAsync(Step(ReplacePage(MatchedDesc, UnmatchedDesc)));

        Assert.Equal(2, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[1], Slot2);
        Assert.Equal(2, harness.State.MaskEngravingSelectedSlot);
    }

    [Fact]
    public async Task ReplaceBothSlotsMatchClicksSkip()
    {
        // c6 是 → e1：两个槽都已是目标刻印。
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc)));
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc)));

        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc)));

        Assert.Equal(3, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[2], EngravingSkip);
        Assert.Equal(0, harness.State.MaskEngravingSelectedSlot);
    }

    [Fact]
    public async Task ReplaceSlotTwoMissAndNewMatchHandsToConfirm()
    {
        // c6 否 → d2 是。有意差异：Python 读的是点击前的同一张截图，刻印1 命中时刻印2 必然也「命中」，
        // 这条路走不到；C# 在点刻印2 之后的新画面里读刻印2 的描述。
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc)));
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc)));

        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, MatchedDesc)));

        Assert.Equal(3, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[2], FooterConfirm);
    }

    [Fact]
    public async Task ReplaceSlotTwoMissWithChargesRefreshes()
    {
        var harness = new Harness();
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, UnmatchedDesc)));
        await harness.RunAsync(Step(ReplacePage(MatchedDesc, UnmatchedDesc)));

        await harness.RunAsync(Step(ReplacePage(UnmatchedDesc, UnmatchedDesc, "刷新 1/3")));

        Assert.Equal(3, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[2], ReplaceRefresh);
        Assert.True(harness.Logged("刻印2未命中，剩余刷新次数: 1"));
    }

    [Fact]
    public async Task ReplaceModeRestartsFromSlotOneAfterInterruption()
    {
        var harness = new Harness();
        harness.State.MaskEngravingSelectedSlot = 2;
        harness.State.MaskEngravingSlotClickedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);

        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc)));

        AssertPoint(Assert.Single(harness.Input.Clicks), Slot1);
    }

    [Fact]
    public async Task TraditionalClientUsesReplaceWordFromTextMap()
    {
        // a7（繁体服用对应文字）：zh_tw.py「替换」→「更换」。
        var harness = new Harness(Config(("游戏语言", "繁体中文")));

        await harness.RunAsync(Step(ReplacePage(MatchedDesc, MatchedDesc, replaceWord: "更換")));

        AssertPoint(Assert.Single(harness.Input.Clicks), Slot1);
    }

    [Fact]
    public async Task SimplifiedClientDoesNotTreatTraditionalWordingAsReplace()
    {
        // Python 简体服 _get_game_text 只返回「替换」：「更换」不算替换模式，走普通模式。
        var harness = new Harness();
        var lines = ReplacePage(UnmatchedDesc, UnmatchedDesc, replaceWord: "更换");
        lines.Add(LineRel(UnmatchedDesc, 0.76, 0.54, width: 420));
        lines.Add(LineRel("刷新 3/3", 0.913, 0.667, width: 120));

        await harness.RunAsync(Step(lines));

        AssertPoint(Assert.Single(harness.Input.Clicks), EngravingRefresh);
    }

    [Fact]
    public async Task CenterConfirmDialogIsLeftToSharedConfirmation()
    {
        // Python #16 handle_center_confirm 排在 #18 之前：中心确认弹窗不归面具刻印页处理。
        var harness = new Harness();
        var lines = ReplacePage(MatchedDesc, MatchedDesc);
        lines.Add(LineRel("确定要跳过吗？", 0.500, 0.450, width: 300));
        lines.Add(LineRel("取消", 0.400, 0.600));
        lines.Add(LineRel("确认", 0.600, 0.600));

        await harness.RunAsync(Step(lines));

        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, Slot1));
        Assert.Equal(0, harness.State.MaskEngravingSelectedSlot);
    }

    // ════════════════════════ #23 面具卡牌获得页面 ════════════════════════

    [Theory]
    [InlineData("获得人格面具")]
    [InlineData("人格面具卡牌")]
    [InlineData("获得卡牌")]
    public async Task MaskCardIgnoresTitleMissingAWord(string title)
    {
        // a2 否：(0.507, 0.090) 处必须同时包含「面具」「获得」「卡牌」。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep([Spec, Spec, Spec], title: title));

        Assert.Empty(harness.Input.Swipes);
        Assert.DoesNotContain(harness.Input.Clicks, click => Near(click, CardPoint(0)));
    }

    [Theory]
    [InlineData(false, 0.762, 0.931)]
    [InlineData(true, 0.700, 0.950)]
    public async Task MaskCardEmptyConfigSkips(bool skipText, double x, double y)
    {
        // a4 是 → ①：有「跳过」文字点文字，没有点右下角固定位置 (0.762, 0.931)。
        var harness = new Harness(Config(("指定面具卡牌", " ")));

        Assert.True(await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"], skipText: skipText)));

        AssertPoint(Assert.Single(harness.Input.Clicks), (x, y));
        Assert.Empty(harness.Input.Swipes);
        Assert.True(harness.Logged("指定面具卡牌配置为空，直接点击跳过"));
        Assert.NotNull(harness.State.FrameStuck.LastChangeAt);
    }

    [Fact]
    public async Task MaskCardNonTextConfigCountsAsEmpty()
    {
        // a3：不是文字就当空（Python isinstance(specify_text, str)）。
        var harness = new Harness(Config(("指定面具卡牌", new[] { "丢弃最多2张卡牌" })));

        await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"]));

        AssertPoint(Assert.Single(harness.Input.Clicks), MaskCardSkip);
    }

    [Fact]
    public async Task MaskCardRetriesRecognitionTwiceThenSkips()
    {
        // b2 / b3 / b4 / b6：只留名称含「人格面具」的卡；不足 3 张时再识别 2 次，仍不足就点跳过。
        var harness = new Harness();
        var step = MaskCardStep(["a", "b", "c"], names: ["人格面具·甲", "人格面具·乙", "斩击"]);

        Assert.True(await harness.RunAsync(step));
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(1, harness.State.MaskCardRecognitionRetries);

        Assert.True(await harness.RunAsync(step));
        Assert.Empty(harness.Input.Clicks);
        Assert.Equal(2, harness.State.MaskCardRecognitionRetries);

        Assert.True(await harness.RunAsync(step));
        AssertPoint(Assert.Single(harness.Input.Clicks), MaskCardSkip);
        Assert.True(harness.Logged("已选择过人格面具，点击跳过"));
        Assert.Equal(0, harness.State.MaskCardRecognitionRetries);
    }

    [Fact]
    public async Task MaskCardRetryContinuesWhenThirdCardAppears()
    {
        // b4：重试期间识别到 3 张就继续往下走。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;
        await harness.RunAsync(MaskCardStep(["a", "b", "c"], names: ["人格面具·甲", "人格面具·乙", "斩击"]));

        await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "b", "c"]));

        AssertPoint(Assert.Single(harness.Input.Clicks), CardPoint(0));
        Assert.Equal(0, harness.State.MaskCardRecognitionRetries);
    }

    [Fact]
    public async Task OwnerProbeLongPressesRecordsPositionAndUsesThatCard()
    {
        // c1 是 → c2 / c3 长按 → c4 / c5 / c6 找到 → c8 写状态 → c7 关闭 → c9 是 → c10 → f3 / f4 → f5。
        var harness = new Harness();
        harness.State.SaveTargetMember = true;

        Assert.True(await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"])));
        var swipe = Assert.Single(harness.Input.Swipes);
        AssertPoint(swipe.From, CardPoint(0));
        AssertPoint(swipe.To, CardPoint(0));
        Assert.Equal(TimeSpan.FromSeconds(2), swipe.Duration);
        Assert.Empty(harness.Input.Clicks);

        Assert.True(await harness.RunAsync(DetailStep(owner: true)));
        Assert.Equal(0, harness.State.TargetMaskCardPosition);
        AssertPoint(Assert.Single(harness.Input.Clicks), DetailClose);
        var search = Assert.Single(harness.Matcher.Calls, call => call.Name == "target_member_in_mask_card");
        Assert.Equal(0.6, search.Threshold);
        Assert.Equal(new FeatureSearchRegion(0.006, 0.010, 0.081, 0.131), search.Region);

        Assert.True(await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"])));
        Assert.Single(harness.Input.Swipes);
        Assert.Equal(2, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[1], CardPoint(0));
        Assert.True(harness.Logged("本次启用从左到右第1张人格面具卡牌"));
    }

    [Fact]
    public async Task OwnerProbeStopsAtTheFirstOwnedCard()
    {
        // c9 否 → 下一张；第 2 张属于目标主战员后不再看第 3 张。
        var harness = new Harness();
        harness.State.SaveTargetMember = true;
        string[] descriptions = ["x", "丢弃最多2张卡牌", "y"];

        await harness.RunAsync(MaskCardStep(descriptions));
        await harness.RunAsync(DetailStep(owner: false));
        Assert.Equal(-1, harness.State.TargetMaskCardPosition);
        await harness.RunAsync(MaskCardStep(descriptions));
        await harness.RunAsync(DetailStep(owner: true));
        Assert.Equal(1, harness.State.TargetMaskCardPosition);

        await harness.RunAsync(MaskCardStep(descriptions));

        Assert.Equal(2, harness.Input.Swipes.Count);
        AssertPoint(harness.Input.Swipes[0].From, CardPoint(0));
        AssertPoint(harness.Input.Swipes[1].From, CardPoint(1));
        Assert.Equal(3, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[0], DetailClose);
        AssertPoint(harness.Input.Clicks[1], DetailClose);
        AssertPoint(harness.Input.Clicks[2], CardPoint(1));
    }

    [Fact]
    public async Task OwnerProbeWithoutOwnerFallsBackToFirstCardAndProbesAgainNextVisit()
    {
        // c2 都看完了 → c10 → f1 是 → f2：本次改用第 1 张，不写回状态（流程图注释 n1：下次进页面再检测）。
        var harness = new Harness();
        harness.State.SaveTargetMember = true;
        string[] descriptions = ["丢弃最多2张卡牌", "x", "y"];

        for (var index = 0; index < 3; index++)
        {
            await harness.RunAsync(MaskCardStep(descriptions));
            await harness.RunAsync(DetailStep(owner: false));
        }

        Assert.True(harness.State.MaskCardProbeDone);
        Assert.NotNull(harness.State.FrameStuck.LastChangeAt);
        await harness.RunAsync(MaskCardStep(descriptions));

        Assert.Equal(3, harness.Input.Swipes.Count);
        Assert.Equal(4, harness.Input.Clicks.Count);
        AssertPoint(harness.Input.Clicks[3], CardPoint(0));
        Assert.Equal(-1, harness.State.TargetMaskCardPosition);
        Assert.True(harness.Logged("未识别到目标主战员的人格面具卡牌，默认启用第一张"));

        // 下一次进入页面：位置仍是 -1，重新长按检测。
        await harness.RunAsync(MaskCardStep(descriptions));
        Assert.Equal(4, harness.Input.Swipes.Count);
        AssertPoint(harness.Input.Swipes[3].From, CardPoint(0));
    }

    [Fact]
    public async Task OwnerProbeWithoutSavedAvatarStillClosesEveryDetail()
    {
        // c4 否：没有头像特征时不找（feature_exists），但每张照样长按、关闭。
        var harness = new Harness();
        string[] descriptions = ["丢弃最多2张卡牌", "x", "y"];

        for (var index = 0; index < 3; index++)
        {
            await harness.RunAsync(MaskCardStep(descriptions));
            await harness.RunAsync(DetailStep(owner: true));
        }

        Assert.Equal(-1, harness.State.TargetMaskCardPosition);
        Assert.DoesNotContain(harness.Matcher.Calls, call => call.Name == "target_member_in_mask_card");
        Assert.Equal(3, harness.Input.Swipes.Count);
        Assert.Equal(3, harness.Input.Clicks.Count);
        Assert.All(harness.Input.Clicks, click => AssertPoint(click, DetailClose));
    }

    [Fact]
    public async Task OwnerCheckRouteClaimsTheDetailFrameBeforeCloseButton()
    {
        // 详情页底部是「关闭」，close-button(120) 也会认它；长按后这一帧必须先由归属检测处理。
        var harness = new Harness();
        harness.State.SaveTargetMember = true;
        await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"]));

        await harness.RunAsync(DetailStep(owner: true));

        Assert.Equal(0, harness.State.TargetMaskCardPosition);
        Assert.True(harness.Logged("人格面具卡牌详情页面触发关闭事件，点击固定关闭位置"));
    }

    [Fact]
    public async Task KnownPositionSkipsTheProbe()
    {
        // c1 否：本局已经找到位置，直接看这一张。
        var harness = new Harness();
        harness.State.SaveTargetMember = true;
        harness.State.TargetMaskCardPosition = 2;

        await harness.RunAsync(MaskCardStep(["x", "y", "丢弃最多2张卡牌"]));

        Assert.Empty(harness.Input.Swipes);
        AssertPoint(Assert.Single(harness.Input.Clicks), CardPoint(2));
    }

    [Fact]
    public async Task OutOfRangePositionUsesFirstCardWithoutWritingBack()
    {
        // f1 是（越界）→ f2。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 5;

        await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"]));

        AssertPoint(Assert.Single(harness.Input.Clicks), CardPoint(0));
        Assert.Equal(5, harness.State.TargetMaskCardPosition);
    }

    [Theory]
    [InlineData("丢弃2张", true)]
    [InlineData("丢弃最多2张卡牌", true)]
    [InlineData("2张丢弃", false)]
    public async Task MaskCardMatchesBySubsequence(string configured, bool clicksCard)
    {
        // f4：配置的每个字按顺序出现在描述里即可（is_subsequence）。
        var harness = new Harness(Config(("指定面具卡牌", configured)));
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"]));

        var click = Assert.Single(harness.Input.Clicks);
        AssertPoint(click, clicksCard ? CardPoint(0) : MaskCardSkip);
    }

    [Fact]
    public async Task MaskCardMatchesTraditionalDescription()
    {
        var harness = new Harness(Config(("游戏语言", "繁体中文")));
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep(["丟棄最多2張卡牌", "x", "y"]));

        AssertPoint(Assert.Single(harness.Input.Clicks), CardPoint(0));
    }

    [Fact]
    public async Task MaskCardOnlyLooksAtTheEnabledCard()
    {
        // f3：只启用一张，其他卡命中也不点。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep(["x", "丢弃最多2张卡牌", "丢弃最多2张卡牌"]));

        AssertPoint(Assert.Single(harness.Input.Clicks), MaskCardSkip);
    }

    [Theory]
    [InlineData((object)new[] { "刷新", "2/3" })]
    [InlineData((object)new[] { "刷新 2 / 3" })]
    [InlineData((object)new[] { "2／3" })]
    public async Task MaskCardMissWithChargesRefreshes(string[] refreshTexts)
    {
        // g1 / g2 / g3 是 → g4 / g6：拼起来的刷新区域文字里有「n / 3」且 n > 0。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep(["x", "y", "z"], refresh: refreshTexts));

        AssertPoint(Assert.Single(harness.Input.Clicks), MaskCardRefresh);
        Assert.NotNull(harness.State.FrameStuck.LastChangeAt);
        Assert.False(harness.State.IsMaskCardProbeActive());
    }

    [Theory]
    [InlineData((object)new[] { "刷新", "0/3" })]
    [InlineData((object)new[] { "刷新" })]
    [InlineData((object)new string[0])]
    public async Task MaskCardMissWithoutChargesSkips(string[] refreshTexts)
    {
        // g3 否 / g2 否 → g5：点跳过。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep(["x", "y", "z"], refresh: refreshTexts));

        AssertPoint(Assert.Single(harness.Input.Clicks), MaskCardSkip);
        Assert.True(harness.Logged("无刷新次数或无需刷新，点击跳过"));
    }

    [Fact]
    public async Task MaskCardRefreshTextIsJoinedLeftToRight()
    {
        // g1：按 x 从左到右拼接（OCR 顺序是右边先出来）。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;
        var step = MaskCardStep(["x", "y", "z"]);
        step.Lines.Add(LineRel("/3", 0.300, 0.930, width: 40));
        step.Lines.Add(LineRel("1", 0.260, 0.930, width: 20));

        await harness.RunAsync(step);

        AssertPoint(Assert.Single(harness.Input.Clicks), MaskCardRefresh);
        Assert.True(harness.Logged("刷新区域OCR=「1/3」，剩余刷新次数: 1"));
    }

    [Fact]
    public async Task MaskCardSkipPrefersSkipText()
    {
        // ① k1 有：点「跳过」文字所在位置。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;

        await harness.RunAsync(MaskCardStep(["x", "y", "z"], skipText: true));

        AssertPoint(Assert.Single(harness.Input.Clicks), (0.700, 0.950));
    }

    [Fact]
    public async Task ActiveFooterConfirmIsClickedBeforeMaskCardLogic()
    {
        // Python #22 handle_confirm 排在 #23 之前：底部有已激活的「确认」时先点确认。
        var harness = new Harness();
        harness.State.TargetMaskCardPosition = 0;
        var step = MaskCardStep(["丢弃最多2张卡牌", "x", "y"]);
        step.Lines.Add(LineRel("确认", 0.600, 0.930));

        await harness.RunAsync(step);

        AssertPoint(Assert.Single(harness.Input.Clicks), (0.600, 0.930));
        Assert.Empty(harness.Input.Swipes);
    }

    [Fact]
    public async Task InterruptedProbeStartsOverFromFirstCard()
    {
        var harness = new Harness();
        harness.State.SaveTargetMember = true;
        harness.State.MaskCardProbeNextIndex = 2;
        harness.State.MaskCardProbeAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);

        await harness.RunAsync(MaskCardStep(["丢弃最多2张卡牌", "x", "y"]));

        AssertPoint(Assert.Single(harness.Input.Swipes).From, CardPoint(0));
    }

    // ════════════════════════ 页面构造 ════════════════════════

    private static ChaosRunState PopulatedMaskState()
    {
        var state = new ChaosRunState
        {
            TargetMaskCardPosition = 1,
            MaskEngravingSelectedSlot = 2,
            MaskEngravingSlotClickedAt = DateTimeOffset.UtcNow,
            MaskCardRecognitionRetries = 1,
            MaskCardRecognitionRetryAt = DateTimeOffset.UtcNow,
            MaskCardProbePendingIndex = 1,
            MaskCardProbeFrameSequence = 9,
            MaskCardProbeAt = DateTimeOffset.UtcNow,
            MaskCardProbeCardCount = 3,
            MaskCardProbeNextIndex = 1,
            MaskCardProbeDone = true
        };
        return state;
    }

    private static void AssertMaskFlowCleared(ChaosRunState state)
    {
        Assert.Equal(0, state.MaskEngravingSelectedSlot);
        Assert.Equal(default, state.MaskEngravingSlotClickedAt);
        Assert.Equal(0, state.MaskCardRecognitionRetries);
        Assert.Equal(-1, state.MaskCardProbePendingIndex);
        Assert.Equal(0, state.MaskCardProbeNextIndex);
        Assert.Equal(0, state.MaskCardProbeCardCount);
        Assert.False(state.MaskCardProbeDone);
        Assert.False(state.IsMaskCardProbeActive());
    }

    /// <summary>普通模式刻印页：标题、确认、刻印描述 (0.76, 0.54)、刷新按钮 (0.913, 0.667)。</summary>
    private static List<OcrTextLine> EngravingPage(
        string? description,
        string? refresh = null,
        bool confirm = true,
        string title = "面具卡牌刻印")
    {
        var lines = new List<OcrTextLine> { LineRel(title, 0.499, 0.126, width: 200) };
        if (confirm)
        {
            lines.Add(LineRel("确认", 0.921, 0.931));
        }

        if (description is not null)
        {
            lines.Add(LineRel(description, 0.76, 0.54, width: 420));
        }

        if (refresh is not null)
        {
            lines.Add(LineRel(refresh, 0.913, 0.667, width: 120));
        }

        return lines;
    }

    /// <summary>替换模式刻印页：(0.495, 0.221)「替换」、已有刻印描述 (0.74, 0.41)、新刻印描述 (0.75, 0.68)、刷新 (0.916, 0.810)。</summary>
    private static List<OcrTextLine> ReplacePage(
        string slotDescription,
        string newDescription,
        string? refresh = "刷新 3/3",
        string replaceWord = "替换")
    {
        var lines = new List<OcrTextLine>
        {
            LineRel("面具卡牌刻印", 0.499, 0.126, width: 200),
            LineRel("确认", 0.921, 0.931),
            LineRel(replaceWord, 0.495, 0.221, width: 60),
            LineRel(slotDescription, 0.74, 0.41, width: 420),
            LineRel(newDescription, 0.75, 0.68, width: 420)
        };
        if (refresh is not null)
        {
            lines.Add(LineRel(refresh, 0.916, 0.810, width: 120));
        }

        return lines;
    }

    /// <summary>面具卡牌页：标题 (0.507, 0.090) + 三张大卡（特征中心 x = 0.10 / 0.40 / 0.70，y = 0.30）。</summary>
    private static PageStep MaskCardStep(
        string[] descriptions,
        string[]? names = null,
        string[]? refresh = null,
        bool skipText = false,
        string title = "获得人格面具卡牌")
    {
        names ??= ["人格面具·甲", "人格面具·乙", "人格面具·丙"];
        var lines = new List<OcrTextLine> { LineRel(title, 0.507, 0.090, width: 240) };
        var features = new List<FeatureBox>();
        for (var index = 0; index < descriptions.Length; index++)
        {
            var x = CardX[index];
            features.Add(FeatureRel("attack", x, 0.30));
            lines.Add(LineRel(names[index], x + 0.065, 0.30 - 0.0405));
            lines.Add(LineRel("攻击", x + 0.0605, 0.302, width: 60));
            lines.Add(LineRel(descriptions[index], x + 0.0465, 0.6045, width: 120));
        }

        if (refresh is not null)
        {
            var refreshX = 0.16;
            foreach (var text in refresh)
            {
                lines.Add(LineRel(text, refreshX, 0.930, width: 60));
                refreshX += 0.06;
            }
        }

        if (skipText)
        {
            lines.Add(LineRel("跳过", 0.700, 0.950, width: 70));
        }

        return new PageStep(lines, features);
    }

    /// <summary>长按后的卡牌详情：底部「关闭」，属于目标主战员时左上角有头像特征。</summary>
    private static PageStep DetailStep(bool owner)
    {
        var lines = new List<OcrTextLine>
        {
            LineRel("人格面具·详情", 0.500, 0.300, width: 200),
            LineRel("关闭", 0.513, 0.931)
        };
        var features = new List<FeatureBox>();
        if (owner)
        {
            features.Add(FeatureRel("target_member_in_mask_card", 0.040, 0.070, 0.82));
        }

        return new PageStep(lines, features);
    }

    private static PageStep Step(List<OcrTextLine> lines) => new(lines, []);

    private static (double X, double Y) CardPoint(int index) => (CardX[index] + 0.065, 0.30 - 0.0405);

    private static IReadOnlyDictionary<string, object> Config(params (string Key, object Value)[] values)
        => values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static OcrTextLine LineRel(string text, double x, double y, int width = 80, int height = 24)
    {
        var centerX = (int)Math.Round(x * Width);
        var centerY = (int)Math.Round(y * Height);
        return new OcrTextLine(text, 0.99, new OcrTextRegion(centerX - (width / 2), centerY - (height / 2), width, height));
    }

    private static FeatureBox FeatureRel(string name, double x, double y, double confidence = 0.99, int size = 40)
    {
        var centerX = (int)Math.Round(x * Width);
        var centerY = (int)Math.Round(y * Height);
        return new FeatureBox(name, centerX - (size / 2), centerY - (size / 2), size, size, confidence);
    }

    private static void AssertPoint(RelativePoint point, (double X, double Y) expected)
    {
        Assert.InRange(point.X, expected.X - 0.004, expected.X + 0.004);
        Assert.InRange(point.Y, expected.Y - 0.004, expected.Y + 0.004);
    }

    private static bool Near(RelativePoint point, (double X, double Y) expected)
        => Math.Abs(point.X - expected.X) <= 0.004 && Math.Abs(point.Y - expected.Y) <= 0.004;

    private sealed record PageStep(List<OcrTextLine> Lines, List<FeatureBox> Features);

    /// <summary>一帧一步：RunAsync(step) 把这一步设为当前画面（OCR + 特征）后跑一帧。快速模式（不带 schema）。</summary>
    private sealed class Harness
    {
        private readonly BgraFrame _frame = CreateFrame();

        public Harness(IReadOnlyDictionary<string, object>? config = null)
        {
            Matcher = new StepMatcher(this);
            Context = new TaskContext(
                "mask-test",
                UiProfile.WindowsPc,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                new StepFrameSource(_frame),
                Input,
                taskConfig: config,
                ocr: new StepOcr(this),
                featureMatcher: Matcher);
        }

        public PageStep Current { get; private set; } = new([], []);

        public RecordingInput Input { get; } = new();

        public StepMatcher Matcher { get; }

        public TaskContext Context { get; }

        public ChaosModeTask Task { get; } = new();

        public ChaosRunState State => Task.RunState;

        public async Task<bool> RunAsync(PageStep step)
        {
            Current = step;
            return await Task.RunOnceAsync(Context, CancellationToken.None);
        }

        public bool Logged(string text)
            => Context.GetRecentLogs().Any(log => log.Contains(text, StringComparison.Ordinal));

        private static BgraFrame CreateFrame()
        {
            var pixels = new byte[Width * Height * 4];
            for (var index = 3; index < pixels.Length; index += 4)
            {
                pixels[index] = 255;
            }

            return new BgraFrame(Width, Height, pixels);
        }
    }

    private sealed class StepOcr(Harness harness) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame)
        {
            var lines = harness.Current.Lines.ToArray();
            return new OcrFrameResult(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);
        }
    }

    /// <summary>只返回中心落在搜索区域里、且达到阈值的当前步特征；记录每次查找。</summary>
    private sealed class StepMatcher(Harness harness) : IFeatureMatcher
    {
        public List<(string Name, FeatureSearchRegion? Region, double? Threshold)> Calls { get; } = [];

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            Calls.Add((featureName, region, threshold));
            return harness.Current.Features
                .Where(box => string.Equals(box.FeatureName, featureName, StringComparison.Ordinal))
                .Where(box => region is null
                              || (box.CenterX(frame.Width) >= region.Left
                                  && box.CenterX(frame.Width) <= region.Right
                                  && box.CenterY(frame.Height) >= region.Top
                                  && box.CenterY(frame.Height) <= region.Bottom))
                .Where(box => threshold is null || box.Confidence >= threshold.Value)
                .ToArray();
        }
    }

    /// <summary>每次取帧都给新序号；支持主动抓帧。</summary>
    private sealed class StepFrameSource(BgraFrame frame) : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence = 1_000;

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
            => ValueTask.FromResult<FrameLease?>(Next());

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

    private sealed class RecordingInput : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public List<(RelativePoint From, RelativePoint To, TimeSpan Duration)> Swipes { get; } = [];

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
            Swipes.Add((from, to, duration));
            return ValueTask.CompletedTask;
        }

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
