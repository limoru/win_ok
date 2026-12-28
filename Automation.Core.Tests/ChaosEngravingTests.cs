using Automation.Core.Frames;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 B2b：装备刻印纯逻辑（Python ok_tasks/utils_equipment_engraving.py 与 utils.py 的刻印判断），
/// 流程图 r.engraving、r.engraving.2、r.first-layer-engraving、r.pro-mode(.2)、r.shop-badges 的判断节点。
/// 规格：Python tests/test_equipment_engraving.py、test_engraving_type_filter.py、test_engraving_badge.py、
/// test_first_layer_engraving_check.py、test_shop_remove_card_limits.py、test_pro_mode_review_pause.py 的纯函数部分。
/// </summary>
public sealed class ChaosEngravingTests
{
    // 与 Python 测试同一组关键词、目标名和描述。
    private static readonly string[] Keywords = ["己方主动生成5张", "己方主动使敌方的行动计数增加"];
    private static readonly string[] TargetNames = ["精灵王的金冠"];
    private const string OtherEngravingDesc = "暴击率+6%墓地中的卡牌数量大于等于15张时，自身攻击卡牌暴击伤害+15%（不可叠加)";
    private const string TopEngravingDesc = "回合结束时，己方主动生成5张牌";
    private const string SecondEngravingDesc = "己方主动使敌方的行动计数增加1点";
    private const string FreeCrownDesc = "🎆回合开始时，对持有护盾的随机敌人造成固定伤暴击率+6%害100%";

    // ================================================================ r.engraving ②：best_engraving_rank

    [Fact]
    public void BestRankIsNullWhenNothingMatched()
        => Assert.Null(ChaosEngravingLogic.BestEngravingRank(OtherEngravingDesc, Keywords));

    [Fact]
    public void BestRankTakesSmallestIndexWhenSeveralMatch()
        => Assert.Equal(0, ChaosEngravingLogic.BestEngravingRank($"{SecondEngravingDesc}；另外{TopEngravingDesc}", Keywords));

    [Fact]
    public void BestRankIsNullForEmptyInputsAndSkipsBlankKeywords()
    {
        Assert.Null(ChaosEngravingLogic.BestEngravingRank("", Keywords));
        Assert.Null(ChaosEngravingLogic.BestEngravingRank("   ", Keywords));
        Assert.Null(ChaosEngravingLogic.BestEngravingRank(null, Keywords));
        Assert.Null(ChaosEngravingLogic.BestEngravingRank(TopEngravingDesc, []));
        Assert.Null(ChaosEngravingLogic.BestEngravingRank(TopEngravingDesc, null));
        // 空白关键词跳过，但保留原下标。
        Assert.Equal(1, ChaosEngravingLogic.BestEngravingRank(TopEngravingDesc, ["  ", "己方主动生成5张"]));
    }

    [Fact]
    public void HasTargetEngravingMirrorsRank()
    {
        Assert.True(ChaosEngravingLogic.HasTargetEngraving(TopEngravingDesc, Keywords));
        Assert.False(ChaosEngravingLogic.HasTargetEngraving(OtherEngravingDesc, Keywords));
    }

    // ================================================================ r.engraving ③④：目标名

    [Fact]
    public void TargetNameMatchesByBidirectionalContainment()
    {
        Assert.True(ChaosEngravingLogic.MatchesTargetName("精灵王的金冠", TargetNames));
        Assert.True(ChaosEngravingLogic.MatchesTargetName("精灵王的金冠🎆", TargetNames));
        Assert.True(ChaosEngravingLogic.MatchesTargetName("金冠", TargetNames));
        Assert.False(ChaosEngravingLogic.MatchesTargetName("突击护手", TargetNames));
        Assert.False(ChaosEngravingLogic.MatchesTargetName("", TargetNames));
        Assert.False(ChaosEngravingLogic.MatchesTargetName("精灵王的金冠", []));
        // 目标名去空白后为空的项跳过。
        Assert.False(ChaosEngravingLogic.MatchesTargetName("精灵王的金冠", ["  "]));
    }

    [Fact]
    public void SlotAllowsAnyNameOnlyWhenListIsEmptyOrBlank()
    {
        Assert.True(ChaosEngravingLogic.SlotAllowsAnyName([]));
        Assert.True(ChaosEngravingLogic.SlotAllowsAnyName(null));
        Assert.True(ChaosEngravingLogic.SlotAllowsAnyName([""]));
        Assert.True(ChaosEngravingLogic.SlotAllowsAnyName(["", "   "]));
        Assert.False(ChaosEngravingLogic.SlotAllowsAnyName(TargetNames));
        Assert.False(ChaosEngravingLogic.SlotAllowsAnyName(["精灵王的金冠", ""]));
        // 不限名字不等于命中目标名。
        Assert.False(ChaosEngravingLogic.MatchesTargetName("任意一件装备", []));
    }

    // ================================================================ r.engraving ①：is_slot_completed

    [Theory]
    [InlineData("精灵王的金冠", TopEngravingDesc, true)]
    [InlineData("精灵王的金冠", SecondEngravingDesc, true)]
    [InlineData("突击护手", TopEngravingDesc, false)]
    [InlineData("精灵王的金冠", OtherEngravingDesc, false)]
    public void SlotCompletedNeedsTargetNameAndAnyTargetEngraving(string name, string description, bool expected)
        => Assert.Equal(expected, ChaosEngravingLogic.IsSlotCompleted(name, description, TargetNames, Keywords));

    [Fact]
    public void SlotWithoutTargetNamesOnlyChecksEngraving()
    {
        Assert.True(ChaosEngravingLogic.IsSlotCompleted("任意装备", TopEngravingDesc, [], Keywords));
        Assert.True(ChaosEngravingLogic.IsSlotCompleted("侦察兵的军靴", SecondEngravingDesc, [], Keywords));
        Assert.False(ChaosEngravingLogic.IsSlotCompleted("任意装备", OtherEngravingDesc, [], Keywords));
        Assert.False(ChaosEngravingLogic.IsSlotCompleted("", "", [], Keywords));
        Assert.False(ChaosEngravingLogic.IsSlotCompleted("侦察兵的军靴", TopEngravingDesc, TargetNames, Keywords));
    }

    // ================================================================ r.engraving：should_assign_to_target_member

    private static ChaosEquipmentInstallDecision Decide(
        string currentName = "",
        string currentDesc = "",
        string candidateName = "",
        string candidateDesc = "",
        bool? candidateHasEngraving = null,
        IReadOnlyList<string>? targets = null)
        => ChaosEngravingLogic.ShouldAssignToTargetMember(
            currentName,
            currentDesc,
            candidateName,
            candidateDesc,
            targets ?? TargetNames,
            Keywords,
            candidateHasEngraving);

    [Fact]
    public void BadgedCandidateWithNonTargetEngravingIsRejected()
    {
        var decision = Decide(candidateName: "精灵王的金冠", candidateDesc: OtherEngravingDesc, candidateHasEngraving: true);
        Assert.False(decision.ShouldInstall);
        Assert.Contains("非目标刻印", decision.Reason, StringComparison.Ordinal);

        Assert.False(Decide("精灵王的金冠", TopEngravingDesc, "精灵王的金冠", OtherEngravingDesc, true).ShouldInstall);
        Assert.False(Decide(candidateName: "突击护手", candidateDesc: OtherEngravingDesc, candidateHasEngraving: true).ShouldInstall);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void UnknownOrNoBadgeTargetNameCandidateInheritsEngraving(bool? badge)
    {
        var decision = Decide(candidateName: "精灵王的金冠", candidateDesc: OtherEngravingDesc, candidateHasEngraving: badge);
        Assert.True(decision.ShouldInstall, decision.Reason);
        Assert.Contains("继承机制", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void BetterEngravingWinsEvenWhenNameIsWrong()
    {
        var wrongName = Decide(candidateName: "突击护手", candidateDesc: TopEngravingDesc, candidateHasEngraving: true);
        Assert.True(wrongName.ShouldInstall);
        Assert.Contains("哪怕名字不对", wrongName.Reason, StringComparison.Ordinal);

        var direct = Decide(candidateName: "精灵王的金冠", candidateDesc: TopEngravingDesc, candidateHasEngraving: true);
        Assert.True(direct.ShouldInstall);
        Assert.Contains("一步到位", direct.Reason, StringComparison.Ordinal);

        var upgrade = Decide("侦察兵的军靴🎆", SecondEngravingDesc, "幸存者的兜帽🎆", TopEngravingDesc, true);
        Assert.True(upgrade.ShouldInstall);
        Assert.Contains("排名第1", upgrade.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void WorseEngravingIsRejectedAsDowngrade()
    {
        var decision = Decide("突击护手", TopEngravingDesc, "精灵王的金冠", SecondEngravingDesc, true);
        Assert.False(decision.ShouldInstall);
        Assert.Contains("降级", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("排名第2", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("排名第1", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void EqualEngravingNeedsTargetName()
    {
        var withName = Decide("突击护手", TopEngravingDesc, "精灵王的金冠", TopEngravingDesc, true);
        Assert.True(withName.ShouldInstall);
        Assert.Contains("换名不会让刻印退步", withName.Reason, StringComparison.Ordinal);

        var withoutName = Decide("突击护手", TopEngravingDesc, "幸存者的兜帽", TopEngravingDesc, true);
        Assert.False(withoutName.ShouldInstall);
        Assert.Contains("没有新进展", withoutName.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CompletedSlotRejectsEveryCandidate()
    {
        var worse = Decide("精灵王的金冠", TopEngravingDesc, "精灵王的金冠", SecondEngravingDesc, true);
        Assert.False(worse.ShouldInstall);
        Assert.Contains("已完成", worse.Reason, StringComparison.Ordinal);

        // 名字对 + 排名第二的刻印 = 已完成，不再为了排名第一换装备。
        var better = Decide("精灵王的金冠", SecondEngravingDesc, "侦察兵的军靴🎆", TopEngravingDesc, true);
        Assert.False(better.ShouldInstall);
        Assert.Contains("已完成", better.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CandidateWithoutNameOrEngravingMakesNoProgress()
    {
        var decision = Decide(candidateName: "突击护手", candidateDesc: "暴击率+6%", candidateHasEngraving: false);
        Assert.False(decision.ShouldInstall);
        Assert.Contains("没有任何进展", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnfinishedSlotAcceptsTargetNameAfterEngravingUpgrade()
    {
        var decision = Decide("幸存者的兜帽🎆", TopEngravingDesc, "精灵王的金冠", OtherEngravingDesc, false);
        Assert.True(decision.ShouldInstall);
        Assert.Contains("继承机制", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyNameSlotRules()
    {
        var better = Decide("任意一件装备", OtherEngravingDesc, "另一件装备", TopEngravingDesc, targets: []);
        Assert.True(better.ShouldInstall);
        Assert.Contains("不限装备名", better.Reason, StringComparison.Ordinal);

        var locked = Decide("任意一件装备", SecondEngravingDesc, "更优的装备", TopEngravingDesc, targets: []);
        Assert.False(locked.ShouldInstall);
        Assert.Contains("已完成", locked.Reason, StringComparison.Ordinal);

        Assert.False(Decide("任意一件装备", TopEngravingDesc, "更好的装备", TopEngravingDesc, targets: []).ShouldInstall);
        Assert.False(Decide("任意一件装备", SecondEngravingDesc, "另一件装备", OtherEngravingDesc, targets: []).ShouldInstall);
    }

    // ================================================================ r.engraving.2 ②：刻印图标与角标合并

    [Fact]
    public void CandidateEngravingFlagMergesBadgeAndIcon()
    {
        Assert.True(ChaosEngravingLogic.ResolveCandidateEngravingFlag(true, "暴击率+6%"));
        Assert.True(ChaosEngravingLogic.ResolveCandidateEngravingFlag(false, FreeCrownDesc));
        Assert.True(ChaosEngravingLogic.ResolveCandidateEngravingFlag(null, FreeCrownDesc));
        Assert.False(ChaosEngravingLogic.ResolveCandidateEngravingFlag(false, "暴击率+6%"));
        Assert.Null(ChaosEngravingLogic.ResolveCandidateEngravingFlag(null, "暴击率+6%"));
    }

    [Fact]
    public void IconMarkNeedsPositiveEvidence()
    {
        Assert.True(ChaosEngravingLogic.HasEngravingIconMark(FreeCrownDesc));
        Assert.False(ChaosEngravingLogic.HasEngravingIconMark("暴击率+6%"));
        Assert.False(ChaosEngravingLogic.HasEngravingIconMark(""));
        Assert.False(ChaosEngravingLogic.HasEngravingIconMark(null));
    }

    [Fact]
    public void FreeEquipmentWithIconIsRejectedAndRecordedAsItsOwnDescription()
    {
        var flag = ChaosEngravingLogic.ResolveCandidateEngravingFlag(null, FreeCrownDesc);
        var decision = ChaosEngravingLogic.ShouldAssignToTargetMember("", "", "精灵王的金冠", FreeCrownDesc, TargetNames, Keywords, flag);
        Assert.False(decision.ShouldInstall);
        Assert.Contains("非目标刻印", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(
            FreeCrownDesc,
            ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(TopEngravingDesc, FreeCrownDesc, Keywords, null));
    }

    // ================================================================ r.engraving.2 ③：装上后该位记的描述

    [Fact]
    public void SlotDescriptionAfterInstallInheritsUnlessCandidateIsEngraved()
    {
        Assert.Equal(TopEngravingDesc, ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(TopEngravingDesc, "暴击率+6%", Keywords, false));
        Assert.Equal(SecondEngravingDesc, ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(SecondEngravingDesc, "击败敌人时，固定护盾60%", Keywords));
        Assert.Equal(TopEngravingDesc, ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(SecondEngravingDesc, TopEngravingDesc, Keywords));
        Assert.Equal(OtherEngravingDesc, ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(TopEngravingDesc, OtherEngravingDesc, Keywords, true));
        Assert.Equal("暴击率+6%", ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall("", "暴击率+6%", Keywords, false));
        Assert.Equal("暴击率+6%", ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall("", "暴击率+6%"));
    }

    [Fact]
    public void InheritedSlotIsCompletedAndRejectsWorseCandidate()
    {
        var inherited = ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(TopEngravingDesc, "暴击率+6%", Keywords, false);
        Assert.True(ChaosEngravingLogic.IsSlotCompleted("精灵王的金冠", inherited, TargetNames, Keywords));
        Assert.False(Decide("精灵王的金冠", inherited, "精灵王的金冠", SecondEngravingDesc, true).ShouldInstall);
        // 若槽位描述被换成候选描述，同一件候选会被当成更优刻印买下。
        Assert.True(Decide("精灵王的金冠", "暴击率+6%", "精灵王的金冠", SecondEngravingDesc, true).ShouldInstall);
    }

    // ================================================================ r.engraving.2：should_refine_free_equipment

    [Theory]
    [InlineData(false, true, true, true, false, true)]
    [InlineData(false, true, false, true, false, false)]
    [InlineData(false, false, true, true, false, false)]
    [InlineData(true, true, true, true, false, false)]
    [InlineData(false, true, true, false, false, false)]
    [InlineData(false, true, true, true, true, false)]
    public void RefineFreeEquipmentNeedsEveryPrecondition(
        bool purchase,
        bool engraving,
        bool pro,
        bool evaluated,
        bool assign,
        bool expected)
        => Assert.Equal(expected, ChaosEngravingLogic.ShouldRefineFreeEquipment(purchase, engraving, pro, evaluated, assign));

    // ================================================================ r.engraving.2 ①：name_only_candidate_slot

    private static (string Name, string Description, IReadOnlyList<string> TargetNames) Slot(
        string name = "",
        string description = "",
        IReadOnlyList<string>? targets = null)
        => (name, description, targets ?? TargetNames);

    [Fact]
    public void NameOnlyCandidateNeedsSlotWithEngravingButWrongName()
    {
        Assert.Equal(1, ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot(), Slot("侦察兵的军靴🎆", TopEngravingDesc), Slot()], Keywords));
        Assert.Equal(0, ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot("侦察兵的军靴🎆", SecondEngravingDesc)], Keywords));
        Assert.Null(ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot(), Slot(), Slot()], Keywords));
        Assert.Null(ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot("侦察兵的军靴🎆", OtherEngravingDesc)], Keywords));
        Assert.Null(ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot("精灵王的金冠🎆", TopEngravingDesc)], Keywords));
        Assert.Null(ChaosEngravingLogic.NameOnlyCandidateSlot("魔力蓝宝石", [Slot("侦察兵的军靴🎆", TopEngravingDesc)], Keywords));
        Assert.Null(ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot("侦察兵的军靴🎆", TopEngravingDesc)], []));
        // 不限名字的位不需要补名字。
        Assert.Null(ChaosEngravingLogic.NameOnlyCandidateSlot("精灵王的金冠", [Slot("任意一件装备", TopEngravingDesc, [])], Keywords));
    }

    [Fact]
    public void NameOnlyCandidateSkipsCompletedSlotAndReturnsNextOne()
        => Assert.Equal(
            1,
            ChaosEngravingLogic.NameOnlyCandidateSlot(
                "精灵王的金冠",
                [Slot("精灵王的金冠🎆", TopEngravingDesc), Slot("侦察兵的军靴🎆", TopEngravingDesc), Slot("", TopEngravingDesc)],
                Keywords));

    // ================================================================ r.pro-mode.2：slots_all_completed

    private static (bool Completed, IReadOnlyList<string> Missing) Check(
        IReadOnlyList<(string Name, string Description)> states,
        IReadOnlyList<IReadOnlyList<string>>? targets = null)
        => ChaosEngravingLogic.SlotsAllCompleted(states, targets ?? [TargetNames, TargetNames, TargetNames], Keywords);

    [Fact]
    public void AllSlotsCompleted()
    {
        var (completed, missing) = Check([("精灵王的金冠", TopEngravingDesc), ("精灵王的金冠", SecondEngravingDesc), ("精灵王的金冠", TopEngravingDesc)]);
        Assert.True(completed);
        Assert.Empty(missing);
    }

    [Fact]
    public void MissingSlotsAreDescribed()
    {
        var empty = Check([("精灵王的金冠", TopEngravingDesc), ("", ""), ("精灵王的金冠", TopEngravingDesc)]);
        Assert.False(empty.Completed);
        var line = Assert.Single(empty.Missing);
        Assert.Equal("2号位装备名「空」不在目标名列表（精灵王的金冠）里", line);

        var other = Check([("精灵王的金冠", OtherEngravingDesc), ("精灵王的金冠", TopEngravingDesc), ("精灵王的金冠", TopEngravingDesc)]);
        Assert.Contains("没有命中任何目标刻印", other.Missing[0], StringComparison.Ordinal);

        var shorter = Check([]);
        Assert.False(shorter.Completed);
        Assert.Equal(3, shorter.Missing.Count);

        // 目标名列表缺项（没配置）时写「（没配置）」…… 但空列表属于不限名字，只看刻印。
        var anyName = Check(
            [("精灵王的金冠", TopEngravingDesc), ("任意一件装备", OtherEngravingDesc), ("精灵王的金冠", TopEngravingDesc)],
            [TargetNames, [], TargetNames]);
        var anyNameLine = Assert.Single(anyName.Missing);
        Assert.Contains("2号位", anyNameLine, StringComparison.Ordinal);
        Assert.Contains("没有命中任何目标刻印", anyNameLine, StringComparison.Ordinal);
        Assert.DoesNotContain("不在目标名列表", anyNameLine, StringComparison.Ordinal);

        var anyNameOk = Check(
            [("精灵王的金冠", TopEngravingDesc), ("任意一件装备", SecondEngravingDesc), ("精灵王的金冠", TopEngravingDesc)],
            [TargetNames, [], TargetNames]);
        Assert.True(anyNameOk.Completed);
    }

    // ================================================================ r.pro-mode ①：检查点与走向

    [Theory]
    [InlineData(1, true, true)]
    [InlineData(0, true, false)]
    [InlineData(2, true, false)]
    [InlineData(9, true, false)]
    [InlineData(1, false, false)]
    public void ProModeCheckPointIsOnlyBeforeTheSecondBoss(int layer, bool finalBoss, bool expected)
        => Assert.Equal(expected, ChaosEngravingLogic.IsProModeEscapeCheckPoint(layer, finalBoss));

    [Theory]
    [InlineData(true, true, ChaosProModeCheckPointAction.StopForReview)]
    [InlineData(true, false, ChaosProModeCheckPointAction.StopForReview)]
    [InlineData(false, true, ChaosProModeCheckPointAction.Escape)]
    [InlineData(false, false, ChaosProModeCheckPointAction.PauseNoExit)]
    public void ProModeDecisionTable(bool completed, bool exitFound, ChaosProModeCheckPointAction expected)
        => Assert.Equal(expected, ChaosEngravingLogic.DecideProModeCheckPointAction(completed, exitFound));

    // ================================================================ r.shop-badges：光/暗类型归类

    [Fact]
    public void EngravingTypesForKeywordsClassifiesLightAndDark()
    {
        Assert.Equal(["light"], ChaosEngravingLogic.EngravingTypesForKeywords(["友军以能力生成5张"]).Order());
        Assert.Equal(["dark"], ChaosEngravingLogic.EngravingTypesForKeywords(["自身的安息卡牌伤害量增加25%"]).Order());
        Assert.Equal(["dark", "light"], ChaosEngravingLogic.EngravingTypesForKeywords(["光之刻印+1"]).Order());
        Assert.Equal(["dark", "light"], ChaosEngravingLogic.EngravingTypesForKeywords(["友军以能力生成5张", "自身的消灭卡牌伤害量增加25%"]).Order());
        Assert.Equal(["light"], ChaosEngravingLogic.EngravingTypesForKeywords([" 友军以能力生成5张以上卡牌时， "]).Order());
        Assert.Equal(["light"], ChaosEngravingLogic.EngravingTypesForKeywords(["己方主动生成5张"]).Order());
    }

    [Fact]
    public void EngravingTypesForKeywordsIsEmptyWhenUndecidable()
    {
        Assert.Empty(ChaosEngravingLogic.EngravingTypesForKeywords(["不存在的新刻印词条"]));
        Assert.Empty(ChaosEngravingLogic.EngravingTypesForKeywords([]));
        Assert.Empty(ChaosEngravingLogic.EngravingTypesForKeywords(null));
        Assert.Empty(ChaosEngravingLogic.EngravingTypesForKeywords(["", "  "]));
        Assert.Empty(ChaosEngravingLogic.EngravingTypesForKeywords(["友军以能力生成5张", "不存在的新刻印词条"]));
        // 只有标点的关键词归一化后为空：整体无法判断。
        Assert.Empty(ChaosEngravingLogic.EngravingTypesForKeywords(["友军以能力生成5张", "，，"]));
    }

    [Fact]
    public void NormalizeEngravingTextKeepsOnlyLettersDigitsAndHan()
    {
        Assert.Equal("友军以能力生成5张以上卡牌时", ChaosEngravingLogic.NormalizeEngravingText(" 友军以能力生成5张以上卡牌时， "));
        // NFKC：全角数字/字母转半角，再转小写。
        Assert.Equal("abc25", ChaosEngravingLogic.NormalizeEngravingText("ＡＢＣ２５％"));
        Assert.Equal(string.Empty, ChaosEngravingLogic.NormalizeEngravingText(null));
    }

    // ================================================================ r.shop-badges：格子分数归类

    private static ChaosShopBadgeDetection Classify(params (string Type, double Score)[][] cells)
        => ChaosEngravingLogic.ClassifyBadgeCells(
            cells.Select(cell => (IReadOnlyDictionary<string, double>)cell.ToDictionary(item => item.Type, item => item.Score)).ToArray());

    [Fact]
    public void ConfidentTypesAreRecorded()
    {
        var light = Classify([("light", 0.95), ("dark", 0.70)]);
        Assert.Equal([0], light.EngravedIndexes);
        Assert.Equal("light", light.BadgeTypes[0]);
        Assert.Empty(light.TypeUncertainIndexes);
        Assert.Empty(light.BorderlineConfidences);

        var dark = Classify([("light", 0.70), ("dark", 0.95)]);
        Assert.Equal("dark", dark.BadgeTypes[0]);
        Assert.Empty(dark.TypeUncertainIndexes);
    }

    [Fact]
    public void CloseLightAndDarkScoresAreTypeUncertain()
    {
        var close = Classify([("light", 0.93), ("dark", 0.91)]);
        Assert.Equal([0], close.EngravedIndexes);
        Assert.Empty(close.BadgeTypes);
        Assert.Equal([0], close.TypeUncertainIndexes);

        // 另一类低于 0.80 时不算接近。
        var other = Classify([("light", 0.91), ("dark", 0.85)]);
        Assert.Equal("light", other.BadgeTypes[0]);
        Assert.Empty(other.TypeUncertainIndexes);
    }

    [Theory]
    [InlineData(0.90, 1, false)]
    [InlineData(0.85, 1, false)]
    [InlineData(0.84, 0, true)]
    [InlineData(0.80, 0, true)]
    [InlineData(0.79, 0, false)]
    public void ThresholdAndBorderlineFloor(double score, int badgeCount, bool borderline)
    {
        var detection = Classify([("light", score)]);
        Assert.Equal(badgeCount, detection.BadgeCount);
        Assert.Equal(borderline, detection.BorderlineConfidences.ContainsKey(0));
        if (borderline)
        {
            Assert.Equal(Math.Round(score, 4), detection.BorderlineConfidences[0]);
        }
    }

    [Fact]
    public void CellsWithoutScoresAreIgnoredAndIndexesFollowCells()
    {
        var detection = Classify([], [("dark", 0.97)], [("light", 0.82)]);
        Assert.Equal([1], detection.EngravedIndexes);
        Assert.Equal("dark", detection.BadgeTypes[1]);
        Assert.Equal(0.82, detection.BorderlineConfidences[2]);
        Assert.Equal(1, detection.BadgeCount);
    }

    [Fact]
    public void ShopProductCellIsAnchoredOnTheCreditIcon()
    {
        var (left, top, right, bottom) = ChaosEngravingLogic.ShopProductCell(0.1, 0.8);
        Assert.Equal(0.07, left, 6);
        Assert.Equal(0.44, top, 6);
        Assert.Equal(0.25, right, 6);
        Assert.Equal(0.78, bottom, 6);
        var clamped = ChaosEngravingLogic.ShopProductCell(0.01, 0.2);
        Assert.Equal(0, clamped.Left);
        Assert.Equal(0, clamped.Top);
        Assert.Equal(1, ChaosEngravingLogic.ShopProductCell(0.95, 0.8).Right);
    }

    // ================================================================ r.first-layer-engraving：件数与下限

    [Fact]
    public void CountTargetEngravingSlotsLooksAtTheFirstThreeDescriptions()
    {
        Assert.Equal(0, ChaosEngravingLogic.CountTargetEngravingSlots(["", OtherEngravingDesc, ""], Keywords));
        Assert.Equal(2, ChaosEngravingLogic.CountTargetEngravingSlots([TopEngravingDesc, "", SecondEngravingDesc], Keywords));
        Assert.Equal(0, ChaosEngravingLogic.CountTargetEngravingSlots(["", "", "", TopEngravingDesc, TopEngravingDesc], Keywords));
    }

    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(true, 2, 2)]
    [InlineData(true, 9, 3)]
    [InlineData(true, -1, 0)]
    [InlineData(false, 2, 0)]
    public void FirstLayerRequirementIsClampedAndNeedsEngravingMode(bool enabled, int configured, int expected)
        => Assert.Equal(expected, ChaosEngravingLogic.FirstLayerEngravingRequirement(enabled, configured));

    // ================================================================ h.handle_shop：删卡门槛与上限

    [Fact]
    public void ShopRemovalBlockReasonFollowsPython()
    {
        var reads = 0;
        int Credit(int value)
        {
            reads++;
            return value;
        }

        Assert.Equal(string.Empty, ChaosEngravingLogic.ShopRemovalBlockReason(true, false, 0, () => Credit(999)));
        Assert.Equal(string.Empty, ChaosEngravingLogic.ShopRemovalBlockReason(false, true, 0, () => Credit(999)));
        Assert.Equal(0, reads);
        Assert.Contains(
            "未配置「商店删卡信用点下限」",
            ChaosEngravingLogic.ShopRemovalBlockReason(true, true, 0, () => Credit(999)),
            StringComparison.Ordinal);
        Assert.Equal(0, reads);
        Assert.Equal(
            "刻印专业模式下当前信用点500未超过「商店删卡信用点下限」500",
            ChaosEngravingLogic.ShopRemovalBlockReason(true, true, 500, () => Credit(500)));
        Assert.Contains("当前信用点0", ChaosEngravingLogic.ShopRemovalBlockReason(true, true, 300, () => Credit(0)), StringComparison.Ordinal);
        Assert.Equal(string.Empty, ChaosEngravingLogic.ShopRemovalBlockReason(true, true, 500, () => Credit(800)));
    }

    [Theory]
    [InlineData(true, true, 2, 2)]
    [InlineData(true, true, 0, 0)]
    [InlineData(true, true, -3, 0)]
    [InlineData(true, true, 7, 7)]
    [InlineData(true, false, 1, 5)]
    [InlineData(false, true, 1, 5)]
    public void ShopRemovalLimitOnlyReadsTheConfigInProMode(bool engraving, bool pro, int configured, int expected)
        => Assert.Equal(expected, ChaosEngravingLogic.ShopRemovalLimit(engraving, pro, configured));

    // ================================================================ 配置项

    [Fact]
    public void EngravingConfigKeysMatchPythonDefaults()
    {
        var options = ChaosModeConfigSchema.Instance.Groups
            .Single(group => group.DisplayName == ChaosModeConfigSchema.EngravingGroupName)
            .Options
            .ToDictionary(option => option.Key, StringComparer.Ordinal);
        Assert.Equal(false, options["刷装备刻印"].DefaultValue);
        Assert.Empty((IReadOnlyList<string>)options["装备刻印优先级"].DefaultValue!);
        Assert.Equal(300, options["刷装备刻印信用点下限"].DefaultValue);
        Assert.Equal(false, options["刻印专业模式"].DefaultValue);
        Assert.Equal(0, options["商店删卡信用点下限"].DefaultValue);
        Assert.Equal(2, options["商店删卡次数上限"].DefaultValue);
        var requirement = options["第一层Boss后最少刻印数"];
        Assert.Equal(0, requirement.DefaultValue);
        Assert.Equal(0, requirement.Minimum);
        Assert.Equal(3, requirement.Maximum);
    }

    // ================================================================ r.shop-badges：模板文件

    [Fact]
    public void BadgeTemplatesDecodeFromTheCopiedPngs()
    {
        var templates = ChaosEngravingBadgeTemplates.Load(ChaosFeatureAssets.GetDefaultPath());
        Assert.Equal(2, templates.Count);
        var light = templates.Single(template => template.FeatureName == "engraving_badge_light");
        var dark = templates.Single(template => template.FeatureName == "engraving_badge_dark");
        // 与 Python 模板尺寸一致：光 42x43、暗 36x36（BGRA）。
        Assert.Equal((42, 43), (light.Width, light.Height));
        Assert.Equal((36, 36), (dark.Width, dark.Height));
        Assert.Equal(42 * 43 * 4, light.Pixels.Length);
        // 不是空图：像素有变化，Alpha 全为 255。
        Assert.True(light.Pixels.Where((_, index) => index % 4 == 0).Distinct().Count() > 10);
        Assert.All(dark.Pixels.Where((_, index) => index % 4 == 3), alpha => Assert.Equal(255, alpha));
        // 第二次读取走缓存，返回同一对象。
        Assert.Same(templates, ChaosEngravingBadgeTemplates.Load(ChaosFeatureAssets.GetDefaultPath()));
    }

    [Theory]
    [InlineData("engraving_badge_light.png")]
    [InlineData("engraving_badge_dark.png")]
    public void PngDecoderMatchesOpenCvImread(string fileName)
    {
        // Python 用 cv2.imdecode(IMREAD_COLOR)；C# 的最小 PNG 解码要逐像素得到同样的 BGR。
        var path = Path.Combine(ChaosFeatureAssets.GetDefaultPath(), "images", fileName);
        var (width, height, bgra) = ChaosEngravingBadgeTemplates.DecodePng(File.ReadAllBytes(path));
        using var expected = OpenCvSharp.Cv2.ImRead(path, OpenCvSharp.ImreadModes.Color);
        Assert.Equal(expected.Cols, width);
        Assert.Equal(expected.Rows, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = expected.At<OpenCvSharp.Vec3b>(y, x);
                var offset = ((y * width) + x) * 4;
                Assert.Equal(pixel.Item0, bgra[offset]);
                Assert.Equal(pixel.Item1, bgra[offset + 1]);
                Assert.Equal(pixel.Item2, bgra[offset + 2]);
            }
        }
    }

    [Fact]
    public void PngDecoderRejectsNonPngData()
        => Assert.Throws<InvalidDataException>(() => ChaosEngravingBadgeTemplates.DecodePng([1, 2, 3, 4, 5, 6, 7, 8, 9]));
}
