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
/// 批次 B1：装备页（Python handle_equipment，h.handle_equipment 1-4/4）、
/// #81 handle_pending_chaos_equipment_escape，以及共用规则 r.unique-equipment、r.chaos-equipment、
/// r.member-equipment、r.equipment-priority(.2)。规格参考 Python tests/test_unique_equipment.py、
/// tests/test_chaos_equipment_restart.py。不用真实截图和真实输入。
/// </summary>
public sealed class ChaosEquipmentRulesTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    // 安装装备界面右侧 3 名主战员的等级标签（20x20，左上角）；中心 y = 340 / 470 / 600。
    private static readonly int[] MemberTagTop = [330, 460, 590];
    private const int MemberTagLeft = 980;

    private static readonly RelativePoint RefinePoint = new(0.65, 0.93);
    private static readonly RelativePoint CancelPoint = new(0.35, 0.93);
    private static readonly RelativePoint PurchasePoint = new(0.65, 0.93);
    private static readonly RelativePoint ChoiceTopPoint = new(0.518, 0.454);
    private static readonly RelativePoint ChoiceBottomPoint = new(0.521, 0.600);

    // 词典里的独特装备：乱世之触、混沌之识（1号位）、火花面具、星光披风（2号位）、禁忌智识书、深绿桎梏、随机之球（3号位）。
    private static readonly Dictionary<string, object> SlotPriorities = new()
    {
        ["装备1号位优先级"] = new[] { "乱世之触", "混沌之识", "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { "火花面具", "拷问工具箱" },
        ["装备3号位优先级"] = new[] { "禁忌智识书", "异象石碑" }
    };

    private static readonly Dictionary<string, object> NoUniquePriorities = new()
    {
        ["装备1号位优先级"] = new[] { "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { "拷问工具箱" },
        ["装备3号位优先级"] = new[] { "异象石碑" }
    };

    /// <summary>同一份配置再关掉⚙「不需要的装备分给队友」（关着时不在优先级里的装备仍按品质给刷存档主战员）。</summary>
    private static Dictionary<string, object> TeammateSwitchOff(Dictionary<string, object> config)
        => new(config) { [ChaosEquipmentLogic.UnneededEquipmentToTeammateKey] = false };

    private static readonly IReadOnlyList<IReadOnlyList<string>> RawSlotPriorities =
    [
        ["乱世之触", "混沌之识", "蚀化臂铠"],
        ["火花面具", "拷问工具箱"],
        ["禁忌智识书", "异象石碑"]
    ];

    private static readonly IReadOnlyList<IReadOnlyList<string>> RawNoUniquePriorities =
    [
        ["蚀化臂铠"],
        ["拷问工具箱"],
        ["异象石碑"]
    ];

    // Python test_chaos_equipment_restart.wanted_config：1 号位配置了混沌系列的乱世之触。
    private static readonly IReadOnlyList<IReadOnlyList<string>> RawChaosWanted =
    [
        ["乱世之触", "蚀化臂铠"],
        ["拷问工具箱"],
        ["异象石碑"]
    ];

    private static ChaosEquipmentCatalog Catalog => ChaosEquipmentCatalog.Default;

    // ---------------------------------------------------------------- r.equipment-priority.2 ②

    [Theory]
    [InlineData("乱世之触", "独特")]
    [InlineData("乱世之触🎆", "独特")]
    [InlineData("「火花面具」", "独特")]
    [InlineData("蚀化臂铠", "稀有")]
    [InlineData("生命之花", "传说")]
    [InlineData("暮色生命之花", "稀有")]
    public void RarityLookupPrefersExactNameThenUnambiguousPartialMatch(string name, string expected)
        => Assert.Equal(expected, Catalog.GetRarity(name));

    [Theory]
    [InlineData("不存在的装备名")]
    [InlineData("之")]
    [InlineData("")]
    [InlineData("「」")]
    public void RarityLookupReturnsNullForUnknownOrAmbiguousNames(string name)
    {
        Assert.Null(Catalog.GetRarity(name));
        Assert.Null(Catalog.IsUniqueByRarity(name));
    }

    [Fact]
    public void DictionarySlotLookupUsesFirstMutualContainment()
    {
        Assert.Equal(0, Catalog.FindSlot("乱世之触"));
        Assert.Equal(1, Catalog.FindSlot("火花面具🎆"));
        Assert.Equal(2, Catalog.FindSlot("深绿桎梏"));
        Assert.Null(Catalog.FindSlot("不存在的装备名"));
        Assert.Null(Catalog.FindSlot(""));
    }

    [Fact]
    public void CatalogLoadSkipsInvalidEntriesAndTreatsBrokenFileAsEmpty()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kes-equipment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var valid = Path.Combine(directory, "valid.json");
            File.WriteAllText(
                valid,
                """
                {"equipments": [
                  {"id": 1, "name": "甲装备", "slot": 0, "rarity": "独特"},
                  {"id": "2", "name": "乙装备", "slot": 1, "rarity": "传说"},
                  {"id": 3, "name": "", "slot": 1, "rarity": "传说"},
                  {"id": 4, "name": 5, "slot": 1},
                  {"id": 6, "name": "丙装备", "slot": "x", "rarity": 7}
                ]}
                """);
            var catalog = ChaosEquipmentCatalog.Load(valid);
            Assert.Equal(["甲装备", "丙装备"], catalog.Definitions.Select(definition => definition.Name).ToArray());
            Assert.Equal(0, catalog.FindSlot("甲装备"));
            Assert.Null(catalog.FindSlot("丙装备"));
            Assert.Null(catalog.GetRarity("丙装备"));
            Assert.Equal("独特", catalog.GetRarity("甲装备"));

            var broken = Path.Combine(directory, "broken.json");
            File.WriteAllText(broken, "{\"equipments\": [1, 2");
            Assert.Empty(ChaosEquipmentCatalog.Load(broken).Definitions);
            var notObjects = Path.Combine(directory, "not-objects.json");
            File.WriteAllText(notObjects, "{\"equipments\": [1, 2]}");
            Assert.Empty(ChaosEquipmentCatalog.Load(notObjects).Definitions);
            Assert.Empty(ChaosEquipmentCatalog.Load(Path.Combine(directory, "missing.json")).Definitions);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---------------------------------------------------------------- r.unique-equipment ① ②

    [Theory]
    [InlineData("乱世之触", "", true)]
    [InlineData("乱世之触", "普通", true)]
    [InlineData("蚀化臂铠", "传说", false)]
    [InlineData("混沌觸手", "传说", true)]
    [InlineData("混沌觸手", "史诗", false)]
    [InlineData("", "传说", true)]
    [InlineData("", "", false)]
    public void UniqueEquipmentUsesDictionaryBeforeColor(string name, string quality, bool expected)
        => Assert.Equal(expected, ChaosEquipmentLogic.IsUniqueEquipment(name, quality, Catalog));

    [Fact]
    public void CandidateUniqueChecksOcrNameThenConfiguredNameThenColor()
    {
        // OCR 名查不到、配置名查到独特。
        Assert.True(ChaosEquipmentLogic.CandidateIsUnique(Candidate("亂世之觸", "乱世之触", 0, "普通"), Catalog));
        // OCR 名查到不是独特，以它为准，不再看颜色。
        Assert.False(ChaosEquipmentLogic.CandidateIsUnique(Candidate("蚀化臂铠", "蚀化臂铠", 0, "传说"), Catalog));
        // 两个名字都查不到：看颜色。
        Assert.True(ChaosEquipmentLogic.CandidateIsUnique(Candidate("混沌觸手", "混沌觸手", 0, "传说"), Catalog));
        Assert.False(ChaosEquipmentLogic.CandidateIsUnique(Candidate("混沌觸手", "混沌觸手", 0, "史诗"), Catalog));
        // 二选一界面不看颜色。
        Assert.False(ChaosEquipmentLogic.CandidateIsUnique(
            Candidate("混沌觸手", "混沌觸手", 0, "传说"), Catalog, useColor: false));
        Assert.True(ChaosEquipmentLogic.CandidateIsUnique(
            Candidate("火花面具", "火花面具", 1, ""), Catalog, useColor: false));
    }

    // ---------------------------------------------------------------- r.unique-equipment ③ ④

    [Fact]
    public void HeldUniqueSlotsReadNamesThenRecordedColors()
    {
        Assert.Equal([0], ChaosEquipmentLogic.HeldUniqueSlots(["乱世之触", "", ""], ["普通", "", ""], Catalog));
        Assert.Equal([1], ChaosEquipmentLogic.HeldUniqueSlots(["", "某件没收录的装备", ""], ["", "传说", ""], Catalog));
        Assert.Equal([2], ChaosEquipmentLogic.HeldUniqueSlots(["", "", ""], ["", "", "传说"], Catalog));
        Assert.Empty(ChaosEquipmentLogic.HeldUniqueSlots(["蚀化臂铠", "", ""], ["传说", "", ""], Catalog));
        // 列表不够长按空处理。
        Assert.Empty(ChaosEquipmentLogic.HeldUniqueSlots([], [], Catalog));
    }

    [Fact]
    public void ConfiguredUniqueNamesListDictionaryUniquesInConfigOrder()
    {
        Assert.Equal(
            ["乱世之触", "混沌之识", "火花面具", "禁忌智识书"],
            ChaosEquipmentLogic.ConfiguredUniqueNames(RawSlotPriorities, Catalog));
        Assert.Empty(ChaosEquipmentLogic.ConfiguredUniqueNames(RawNoUniquePriorities, Catalog));
        // 国际服名称词典查不到，不算配置了独特装备。
        Assert.Empty(ChaosEquipmentLogic.ConfiguredUniqueNames([["混沌指控"], [], []], Catalog));
    }

    // ---------------------------------------------------------------- r.equipment-priority ③ ⑥

    [Fact]
    public void EffectivePriorityKeepsConfigWhenNothingHeld()
        => Assert.Equal(
            ["火花面具", "拷问工具箱"],
            ChaosEquipmentLogic.EffectivePriority(RawSlotPriorities, 1, Empty3(), Empty3(), Catalog));

    [Fact]
    public void EffectivePriorityFiltersUniquesOnOtherSlotsOnly()
    {
        string[] names = ["乱世之触", "", ""];
        string[] qualities = ["传说", "", ""];
        Assert.Equal(
            ["乱世之触", "混沌之识", "蚀化臂铠"],
            ChaosEquipmentLogic.EffectivePriority(RawSlotPriorities, 0, names, qualities, Catalog));
        Assert.Equal(["拷问工具箱"], ChaosEquipmentLogic.EffectivePriority(RawSlotPriorities, 1, names, qualities, Catalog));
        Assert.Equal(["异象石碑"], ChaosEquipmentLogic.EffectivePriority(RawSlotPriorities, 2, names, qualities, Catalog));
    }

    [Fact]
    public void EffectivePriorityTreatsLegendaryColorOfUnknownNameAsHeldUnique()
        => Assert.Equal(
            ["蚀化臂铠"],
            ChaosEquipmentLogic.EffectivePriority(
                RawSlotPriorities, 0, ["", "某件没收录的装备", ""], ["", "传说", ""], Catalog));

    [Fact]
    public void EffectivePriorityFiltersEverySlotWhenTwoSlotsLookUnique()
    {
        // 保持 Python 行为（r.equipment-priority ③ 注意）：记录里 2 个以上的位都算独特时，装着独特装备的位本身也被过滤。
        Assert.Equal(
            ["蚀化臂铠"],
            ChaosEquipmentLogic.EffectivePriority(
                RawSlotPriorities, 0, ["乱世之触", "火花面具", ""], ["传说", "传说", ""], Catalog));
        Assert.Empty(ChaosEquipmentLogic.EffectivePriority([[], [], []], 0, Empty3(), Empty3(), Catalog));
    }

    [Fact]
    public void CurrentEquipmentForSlotRanksRecordedNameInEffectivePriority()
    {
        Assert.Equal(
            (string.Empty, 2),
            ChaosEquipmentLogic.CurrentEquipmentForSlot(Empty3(), Empty3(), 1, RawSlotPriorities, Catalog));
        Assert.Equal(
            ("拷问工具箱", 1),
            ChaosEquipmentLogic.CurrentEquipmentForSlot(["", "拷问工具箱", ""], ["", "史诗", ""], 1, RawSlotPriorities, Catalog));
        // 1 号位装着独特装备时，2 号位生效优先级只剩「拷问工具箱」，没配置的装备排在它后面。
        Assert.Equal(
            ("突击护手", 1),
            ChaosEquipmentLogic.CurrentEquipmentForSlot(["乱世之触", "突击护手", ""], ["传说", "普通", ""], 1, RawSlotPriorities, Catalog));
    }

    // ---------------------------------------------------------------- r.unique-equipment ⑤

    [Fact]
    public void UniqueBlockReasonIsEmptyForNonUniqueEquipment()
        => Assert.Equal(
            string.Empty,
            ChaosEquipmentLogic.UniqueBlockReason(
                ["乱世之触", "", ""], ["传说", "", ""], 1, false, null, "拷问工具箱", RawSlotPriorities, Catalog));

    [Fact]
    public void UniqueBlockReasonRejectsSecondUniqueOnAnotherSlot()
    {
        var reason = ChaosEquipmentLogic.UniqueBlockReason(
            ["乱世之触", "", ""], ["传说", "", ""], 1, true, null, "火花面具", RawSlotPriorities, Catalog);
        Assert.Equal("1号位已装备独特装备「乱世之触」，1/2/3号位一共只能装备一件独特装备", reason);

        // 只按颜色认出的独特装备没有记录名字。
        var byColor = ChaosEquipmentLogic.UniqueBlockReason(
            ["", "", ""], ["", "", "传说"], 0, true, 0, "乱世之触", RawSlotPriorities, Catalog);
        Assert.StartsWith("3号位已装备独特装备「未记录名称」", byColor, StringComparison.Ordinal);
    }

    [Fact]
    public void UniqueBlockReasonAllowsReplacingUniqueOnSameSlot()
        => Assert.Equal(
            string.Empty,
            ChaosEquipmentLogic.UniqueBlockReason(
                ["混沌之识", "", ""], ["传说", "", ""], 0, true, 0, "乱世之触", RawSlotPriorities, Catalog));

    [Fact]
    public void UniqueBlockReasonKeepsPlaceForConfiguredUniques()
    {
        var reason = ChaosEquipmentLogic.UniqueBlockReason(
            Empty3(), Empty3(), 1, true, null, "星光披风", RawSlotPriorities, Catalog);
        Assert.Equal(
            "独特装备「星光披风」不在装备优先级中，独特装备名额留给配置的「乱世之触、混沌之识、火花面具、禁忌智识书」",
            reason);
        // 没有配置任何独特装备时，未配置的独特装备也可以装。
        Assert.Equal(
            string.Empty,
            ChaosEquipmentLogic.UniqueBlockReason(
                Empty3(), Empty3(), 1, true, null, "星光披风", RawNoUniquePriorities, Catalog));
        // 在优先级里（排名不为空）就不受第 2 条限制。
        Assert.Equal(
            string.Empty,
            ChaosEquipmentLogic.UniqueBlockReason(
                Empty3(), Empty3(), 1, true, 0, "火花面具", RawSlotPriorities, Catalog));
    }

    [Fact]
    public void ShopUniqueBlockReasonOnlyBlocksDictionaryUniques()
    {
        string[] names = ["乱世之触", "", ""];
        string[] qualities = ["传说", "", ""];
        Assert.StartsWith(
            "1号位已装备独特装备「乱世之触」",
            ChaosEquipmentLogic.ShopUniqueBlockReason(names, qualities, "火花面具", RawSlotPriorities, Catalog),
            StringComparison.Ordinal);
        // 不是独特、或词典查不到：不拦。
        Assert.Equal(string.Empty, ChaosEquipmentLogic.ShopUniqueBlockReason(names, qualities, "拷问工具箱", RawSlotPriorities, Catalog));
        Assert.Equal(string.Empty, ChaosEquipmentLogic.ShopUniqueBlockReason(names, qualities, "混沌触手", RawSlotPriorities, Catalog));
        // 同一装备位换更想要的独特装备不算第二件。
        Assert.Equal(
            string.Empty,
            ChaosEquipmentLogic.ShopUniqueBlockReason(["混沌之识", "", ""], qualities, "乱世之触", RawSlotPriorities, Catalog));
        // 没装独特装备时：未配置的独特装备不占名额。
        Assert.Contains(
            "独特装备名额留给配置的",
            ChaosEquipmentLogic.ShopUniqueBlockReason(Empty3(), Empty3(), "星光披风", RawSlotPriorities, Catalog),
            StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- r.equipment-priority ④ ⑤ / _should_install_equipment

    [Fact]
    public void EquipmentNameMatchingIsMutualContainmentAfterNormalization()
    {
        string[] priority = ["", "「」", "W-52「多巴胺注射器」", "拷问工具箱"];
        AssertMatch(null, null, ChaosEquipmentLogic.MatchEquipmentName(null, priority));
        AssertMatch(null, null, ChaosEquipmentLogic.MatchEquipmentName("🎆", priority));
        AssertMatch("W-52「多巴胺注射器」", 2, ChaosEquipmentLogic.MatchEquipmentName("W52多巴胺注射器🎆", priority));
        AssertMatch("拷问工具箱", 3, ChaosEquipmentLogic.MatchEquipmentName("工具箱", priority));
        AssertMatch(null, null, ChaosEquipmentLogic.MatchEquipmentName("突击护手", priority));
        Assert.Equal(4, ChaosEquipmentLogic.EquipmentRank("突击护手", priority));
        Assert.Equal(3, ChaosEquipmentLogic.EquipmentRank("拷问工具箱", priority));
    }

    [Theory]
    [InlineData("", "", 0, "普通", true, "配置优先级更高")]
    [InlineData("异象石碑", "史诗", 0, "普通", true, "配置优先级更高")]
    [InlineData("禁忌智识书", "传说", 1, "传说", false, "当前装备配置优先级更高")]
    [InlineData("禁忌智识书", "传说", null, "传说", false, "当前装备配置优先级更高")]
    [InlineData("异象石碑", "普通", 1, "史诗", true, "品质史诗高于普通")]
    [InlineData("某饰品", "史诗", null, "普通", false, "品质普通不高于史诗")]
    [InlineData("", "", null, "", false, "品质未知不高于未安装")]
    public void InstallDecisionComparesPriorityThenQuality(
        string currentName,
        string currentQuality,
        int? rank,
        string quality,
        bool expected,
        string reason)
    {
        var candidate = Candidate("候选", "候选", 2, quality) with
        {
            Priority = ["禁忌智识书", "异象石碑"],
            Rank = rank
        };

        var decision = ChaosEquipmentLogic.DecideInstall(currentName, currentQuality, candidate);

        Assert.Equal(expected, decision.ShouldInstall);
        Assert.Equal(reason, decision.Reason);
    }

    /// <summary>
    /// 用户 2026-12-31：只有命中装备N号位优先级的才给刷存档主战员；没命中的即使这一位是空的（品质升级）也不给。
    /// 实机 12-31 11:52:35「突击护手」(普通) 不在 2 号位优先级（颤动的细胞）里，只因空槽被装给了刷存档主战员。
    /// </summary>
    [Fact]
    public void LiveRun1152UnlistedEquipmentIsNotGivenToTheTargetEvenIntoAnEmptySlot()
    {
        var unlisted = Candidate("突击护手", "突击护手", 1, "普通") with { Priority = ["颤动的细胞"], Rank = null };
        var listed = unlisted with { OcrName = "颤动的细胞", Name = "颤动的细胞", Rank = 0 };

        var upgrade = ChaosEquipmentLogic.DecideInstall("", "", unlisted);
        Assert.True(upgrade.ShouldInstall);

        var ruled = ChaosEquipmentLogic.RequirePriorityMatch(upgrade, unlisted, ["颤动的细胞"]);
        Assert.False(ruled.ShouldInstall);
        Assert.Equal("不在装备2号位优先级里（只有命中优先级的才给刷存档主战员）", ruled.Reason);

        // 命中优先级的照常装；这一位的优先级留空 = 不限装备名，仍按品质。
        Assert.True(ChaosEquipmentLogic.RequirePriorityMatch(
            ChaosEquipmentLogic.DecideInstall("", "", listed), listed, ["颤动的细胞"]).ShouldInstall);
        Assert.True(ChaosEquipmentLogic.RequirePriorityMatch(upgrade, unlisted with { Priority = [] }, ["", " "]).ShouldInstall);
    }

    [Fact]
    public void SlotFromTypeUsesFirstMatchingTypeAndGameTextForms()
    {
        Assert.Equal(0, ChaosEquipmentLogic.SlotFromType("攻击力+10 生命值+5"));
        Assert.Equal(1, ChaosEquipmentLogic.SlotFromType("防御力"));
        Assert.Equal(2, ChaosEquipmentLogic.SlotFromType("生命值"));
        Assert.Null(ChaosEquipmentLogic.SlotFromType("HP"));
        Assert.Null(ChaosEquipmentLogic.SlotFromType(""));
        // 繁中服装备类型写「HP」（zh_tw.py），由 GameText 提供。
        Assert.Equal(
            2,
            ChaosEquipmentLogic.SlotFromType(
                "HP",
                type => type == "生命值" ? ["生命值", "HP"] : [type]));
    }

    // ---------------------------------------------------------------- r.member-equipment ③ ④ ⑤ ⑥

    [Fact]
    public void MemberEquipmentQualitiesReadEmptyProbeThenQualityProbe()
    {
        var frame = CreateFrame();
        PaintMemberSlot(frame, 0, 0, "普通");
        PaintMemberSlot(frame, 0, 1, "史诗");
        PaintMemberSlot(frame, 0, 2, "传说");
        var (centerX, centerY) = MemberTagCenter(0);

        var readings = ChaosEquipmentLogic.MemberEquipmentQualities(frame, centerX, centerY);

        Assert.Equal(["普通", "史诗", "传说"], readings.Select(reading => reading.Quality ?? "<null>").ToArray());
        Assert.Equal("(61, 76, 138)", readings[0].QualityProbeRgb);

        // 黑色背景接近空槽色 (15, 15, 15)：3 个位都是空槽。
        var empty = ChaosEquipmentLogic.MemberEquipmentQualities(CreateFrame(), centerX, centerY);
        Assert.All(empty, reading => Assert.Equal(string.Empty, reading.Quality));
    }

    [Fact]
    public void MemberEquipmentQualityProbeCanStillReadEmptySlot()
    {
        var frame = CreateFrame();
        var probe = ChaosEquipmentLogic.MemberSlotProbePoints(MemberTagCenter(0).X, MemberTagCenter(0).Y)[1];
        SetPixel(frame, probe.EmptyX, probe.EmptyY, 100, 100, 100);
        SetPixel(frame, probe.QualityX, probe.QualityY, 20, 10, 12);

        var readings = ChaosEquipmentLogic.MemberEquipmentQualities(frame, MemberTagCenter(0).X, MemberTagCenter(0).Y);

        Assert.Equal(string.Empty, readings[1].Quality);
    }

    [Fact]
    public void FirstMemberProbePointsMatchPythonAnchor()
    {
        var probes = ChaosEquipmentLogic.MemberSlotProbePoints(1209d / 1920d, 347.5 / 1080d);
        Assert.Equal(0.779, probes[0].EmptyX, 6);
        Assert.Equal(0.319, probes[0].EmptyY, 6);
        Assert.Equal(0.920, probes[2].EmptyX, 6);
        Assert.Equal((1209d / 1920d) + 0.201, probes[1].QualityX, 6);
        Assert.Equal((347.5 / 1080d) - 0.044, probes[1].QualityY, 6);
    }

    [Theory]
    [InlineData(61, 76, 138, false, "普通")]
    [InlineData(90, 100, 160, false, "普通")]
    [InlineData(160, 88, 69, false, "史诗")]
    [InlineData(200, 200, 200, false, "传说")]
    [InlineData(15, 15, 15, false, "传说")]
    [InlineData(15, 15, 15, true, "")]
    public void QualityAtClassifiesByColor(byte red, byte green, byte blue, bool allowEmpty, string expected)
    {
        var frame = CreateFrame();
        SetPixel(frame, 0.117, 0.409, red, green, blue);
        Assert.Equal(expected, ChaosEquipmentLogic.QualityAt(frame, 0.117, 0.409, allowEmpty));
        Assert.Equal(((int)red, (int)green, (int)blue), ChaosEquipmentLogic.PixelRgb(frame, 0.117, 0.409)!.Value);
    }

    [Fact]
    public void UniqueInOtherSlotIgnoresTheCandidateSlot()
    {
        Assert.True(ChaosEquipmentLogic.HasUniqueInOtherSlot(["", "", "传说"], 1));
        Assert.False(ChaosEquipmentLogic.HasUniqueInOtherSlot(["", "传说", ""], 1));
        Assert.False(ChaosEquipmentLogic.HasUniqueInOtherSlot(["史诗", null, "普通"], 1));
    }

    // ---------------------------------------------------------------- r.chaos-equipment ① ② ③

    [Theory]
    [InlineData("乱世之触", "乱世之触")]
    [InlineData("混沌触手", "乱世之触")]
    [InlineData("乱世之触🎆", "乱世之触")]
    [InlineData("混沌之识", "混沌之识")]
    [InlineData("混沌指控", "混沌之识")]
    [InlineData("错乱骰子", "错乱之骰")]
    [InlineData("随机之球", "随机之球")]
    [InlineData("隨機之球", "随机之球")]
    public void ChaosSeriesNamesRecognizeKnownNamesAndAliases(string name, string canonical)
        => Assert.Equal(canonical, ChaosEquipmentLogic.ChaosSeriesNames(name)?[0]);

    [Theory]
    [InlineData("蚀化臂铠")]
    [InlineData("火花面具")]
    [InlineData("之触")]
    [InlineData("")]
    public void ChaosSeriesNamesRejectOtherEquipment(string name)
        => Assert.Null(ChaosEquipmentLogic.ChaosSeriesNames(name));

    [Theory]
    [InlineData("混沌之识")]
    [InlineData("乱世之触")]
    [InlineData("怪异之壳")]
    [InlineData("灾难之像")]
    [InlineData("随机之球")]
    [InlineData("错乱之骰")]
    public void EveryChaosSeriesItemIsUniqueInDictionary(string name)
        => Assert.Equal("独特", Catalog.GetRarity(name));

    [Fact]
    public void ChaosDropDoesNothingWhenSwitchIsOff()
        => Assert.Equal(string.Empty, Drop(new ChaosRunState(), "随机之球", enabled: false));

    [Theory]
    [InlineData(0, "after_first_boss", "打完第一层Boss后退出重开")]
    [InlineData(1, "now", "立即退出重开")]
    public void UnwantedChaosDropSchedulesEscapeByLayer(int passFinalBossCount, string expected, string logText)
    {
        var state = new ChaosRunState { PassFinalBossCount = passFinalBossCount };
        var logs = new List<string>();

        Assert.Equal(expected, Drop(state, "随机之球", logs: logs));
        Assert.Contains(logs, log => log.Contains("不在想要的「乱世之触」中", StringComparison.Ordinal)
                                     && log.EndsWith(logText, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("乱世之触")]
    [InlineData("混沌触手")]
    [InlineData("火花面具")]
    [InlineData("蚀化臂铠")]
    public void WantedOrNonChaosDropDoesNotRestart(string name)
        => Assert.Equal(string.Empty, Drop(new ChaosRunState { PassFinalBossCount = 1 }, name));

    [Fact]
    public void ChaosDropWithoutConfiguredChaosItemDoesNotRestart()
    {
        var logs = new List<string>();
        Assert.Equal(string.Empty, Drop(new ChaosRunState(), "随机之球", RawNoUniquePriorities, logs: logs));
        Assert.Contains(logs, log => log.Contains("装备优先级里没有配置混沌系列装备", StringComparison.Ordinal));
    }

    [Fact]
    public void ChaosDropDoesNotRestartWhenTargetAlreadyHoldsConfiguredUnique()
    {
        var state = new ChaosRunState { PassFinalBossCount = 1 };
        state.EquipmentNames[0] = "乱世之触";
        state.EquipmentQualities[0] = "传说";
        var logs = new List<string>();

        Assert.Equal(string.Empty, Drop(state, "随机之球", logs: logs));
        Assert.Contains(logs, log => log.Contains("1号位已装备配置的独特装备「乱世之触」", StringComparison.Ordinal));
    }

    [Fact]
    public void ChaosDropDoesNotOverwriteScheduledEscapeAndLogsOncePerItem()
    {
        var state = new ChaosRunState { ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss, PassFinalBossCount = 1 };
        Assert.Equal(ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss, Drop(state, "随机之球"));

        var wanted = new ChaosRunState();
        var logs = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            Drop(wanted, "乱世之触", logs: logs);
        }

        Assert.Single(logs);
        Assert.Equal(["乱世之触"], wanted.ChaosEquipmentSeen);
    }

    [Fact]
    public void ChaosEscapeDueFollowsTimingAndEscapeFlag()
    {
        var state = new ChaosRunState { ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss };
        Assert.False(ChaosEquipmentLogic.ChaosEquipmentEscapeDue(state));
        state.PassFinalBossCount = 1;
        Assert.True(ChaosEquipmentLogic.ChaosEquipmentEscapeDue(state));
        state.IsEscaped = true;
        Assert.False(ChaosEquipmentLogic.ChaosEquipmentEscapeDue(state));

        var now = new ChaosRunState { ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeNow };
        Assert.True(ChaosEquipmentLogic.ChaosEquipmentEscapeDue(now));
        Assert.False(ChaosEquipmentLogic.ChaosEquipmentEscapeDue(new ChaosRunState()));
    }

    [Fact]
    public void ChaosEscapeSurvivesLayerResetAndClearsOnNewRun()
    {
        var state = new ChaosRunState { ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss };
        state.ChaosEquipmentSeen.Add("随机之球");

        state.ResetLayer();
        Assert.Equal(ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss, state.ChaosEquipmentEscape);
        // chaos_equipment_seen 不在 node_status 初始值里，换层不保留。
        Assert.Empty(state.ChaosEquipmentSeen);

        state.ResetMission();
        Assert.Equal(string.Empty, state.ChaosEquipmentEscape);
    }

    [Fact]
    public void ChaosEquipmentRestartConfigDefaultsToOff()
    {
        var reader = new TaskConfigReader(ChaosModeConfigSchema.Instance);
        Assert.True(reader.Contains(ChaosEquipmentLogic.ChaosEquipmentRestartKey));
        Assert.False(reader.Get(ChaosEquipmentLogic.ChaosEquipmentRestartKey, true));
        Assert.Equal(["蚀化臂铠"], reader.GetStringList("装备1号位优先级"));
    }

    // ---------------------------------------------------------------- h.handle_equipment 安装装备界面

    [Fact]
    public async Task InstallPageRejectsSecondUniqueForArchivedMemberAndGivesItToATeammate()
    {
        var page = new InstallPage("火花面具") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true, frame =>
            PaintMemberSlot(frame, 0, 0, "传说"));
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 批次 W4：刷存档主战员不需要 → 默认分给其他主战员（第 2 号的 2 号位为空），不再提炼。
        AssertSingleClick(input, MemberClickPoint(1));
        Assert.Equal(string.Empty, task.RunState.EquipmentNames[1]);
        Assert.Equal("乱世之触", task.RunState.EquipmentNames[0]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("1/2/3号位一共只能装备一件独特装备", StringComparison.Ordinal));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("待安装装备「火花面具」是独特装备", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageLetsNextPriorityInheritWhenUniqueHeld()
    {
        var page = new InstallPage("拷问工具箱") { CandidateQuality = "史诗" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true, frame =>
            PaintMemberSlot(frame, 0, 0, "传说"));
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
        Assert.Equal("史诗", task.RunState.EquipmentQualities[1]);
        Assert.True(task.RunState.EquipmentInstallAwaitingConfirm);
    }

    [Fact]
    public async Task InstallPageAllowsReplacingUniqueOnSameSlot()
    {
        var page = new InstallPage("乱世之触") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true, frame =>
            PaintMemberSlot(frame, 0, 0, "传说"));
        Hold(task, 0, "混沌之识");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal("乱世之触", task.RunState.EquipmentNames[0]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("原因=配置优先级更高", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageKeepsUniquePlaceForConfiguredUniques()
    {
        var page = new InstallPage("星光披风") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 批次 W4：刷存档主战员不要 → 默认分给其他主战员（第 2 号），不再提炼。
        AssertSingleClick(input, MemberClickPoint(1));
        Assert.Equal(string.Empty, task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("只有命中优先级的才给刷存档主战员", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageAllowsUnconfiguredUniqueWhenNoUniqueIsConfigured()
    {
        var page = new InstallPage("星光披风") { CandidateQuality = "传说" };
        // 关掉「不需要的装备分给队友」：开着时不在优先级里的装备不给刷存档主战员（见 LiveRun1152… 测试）。
        var (task, context, input) = Setup(page, TeammateSwitchOff(NoUniquePriorities), trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal("星光披风", task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("品质传说高于未安装", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageRefreshesSlotsFromLiveColorsAndRecomputesPriority()
    {
        // 记录说 1 号位装着乱世之触，但实时颜色是空槽：清掉记录后 2 号位的独特装备重新排第 1。
        var page = new InstallPage("火花面具") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true, frame =>
            PaintMemberSlot(frame, 0, 2, "普通"));
        Hold(task, 0, "乱世之触");
        task.RunState.EquipmentDescriptions[0] = "旧描述";
        Hold(task, 2, "异象石碑", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal(new[] { "", "火花面具", "异象石碑" }, task.RunState.EquipmentNames.ToArray());
        Assert.Equal(new[] { "", "传说", "普通" }, task.RunState.EquipmentQualities.ToArray());
        Assert.Equal(string.Empty, task.RunState.EquipmentDescriptions[0]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("第1号装备位实际为空，清除记录装备「乱世之触」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RejectedUniqueSkipsOtherMembersThatAlreadyHoldUnique()
    {
        // ⚙「刷存档主战员」留空：认不出目标，3 人都算其他主战员；第 1、2 号的其他装备位已是独特，只能给第 3 号。
        var page = new InstallPage("火花面具") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: false, frame =>
        {
            PaintMemberSlot(frame, 0, 0, "传说");
            PaintMemberSlot(frame, 1, 2, "传说");
        });
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(2));
        Assert.Equal(string.Empty, task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("2名其他主战员已装备独特装备", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RejectedUniqueIsRefinedWhenEveryOtherMemberHoldsUnique()
    {
        var page = new InstallPage("火花面具") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: false, frame =>
        {
            PaintMemberSlot(frame, 0, 0, "传说");
            PaintMemberSlot(frame, 1, 0, "传说");
            PaintMemberSlot(frame, 2, 2, "传说");
        });
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, RefinePoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("3名其他主战员已装备独特装备", StringComparison.Ordinal));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("没有其他主战员可选，点击提炼", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnrecognizedArchivedMemberSendsEquipmentToRandomMember()
    {
        var page = new InstallPage("拷问工具箱") { CandidateQuality = "史诗", TargetAvatar = false };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // 目标为空：其他主战员就是全部 3 人，random.choice 固定选第一个。
        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal(string.Empty, task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未识别到刷存档主战员，随机安装给其他主战员", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EmptyArchiveMemberSettingStillTracksTheTarget()
    {
        // ⚙「刷存档主战员」留空：与 Python 卡厄思模式一样仍按刷存档主战员处理。
        // 认不出头像时目标为空，不把第 1 号主战员当成目标，也不记录装备位。
        var page = new InstallPage("拷问工具箱") { CandidateQuality = "史诗" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: false);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.All(task.RunState.EquipmentNames, name => Assert.Equal(string.Empty, name));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未识别到刷存档主战员，随机安装给其他主战员", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageWithOnlyRefineButtonRefinesDirectly()
    {
        var page = new InstallPage(null) { BottomButtons = ["提炼"] };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, RefinePoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("只有提炼按钮", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObtainPageWithoutMembersOrRefineButtonClicksNothing()
    {
        var page = new InstallPage("拷问工具箱") { MemberCount = 0, BottomButtons = ["安装"] };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未找到可选择的主战员或提炼按钮", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageFallsBackToTypeTextWhenDictionaryDoesNotKnowTheName()
    {
        const string name = "无名新饰品QX";
        Assert.Null(Catalog.FindSlot(name));
        var page = new InstallPage(name) { Type = "生命值", CandidateQuality = "普通" };
        // 关掉「不需要的装备分给队友」：开着时不在优先级里的装备不给刷存档主战员（见 LiveRun1152… 测试）。
        var (task, context, input) = Setup(page, TeammateSwitchOff(SlotPriorities), trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(0));
        Assert.Equal(name, task.RunState.EquipmentNames[2]);
        Assert.Equal("普通", task.RunState.EquipmentQualities[2]);
    }

    [Fact]
    public async Task InstallPageWithUnknownNameAndNoTypeIsUnreadable()
    {
        var page = new InstallPage("无名新饰品QX");
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未能识别待安装装备的名称或类型", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPageBindsArchivedMemberToNearestLevelTag()
    {
        var page = new InstallPage("拷问工具箱") { CandidateQuality = "史诗", TargetMember = 1 };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(1));
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("绑定第2号主战员", StringComparison.Ordinal));
        // 批次 W3：认出 3 个主战员标签时记下队伍位次，「存储数据收集完成」页按它认存档。
        Assert.Equal(1, task.RunState.TargetMemberPosition);
    }

    [Fact]
    public async Task InstallPageWithTwoMemberTagsDoesNotRecordTheTeamPosition()
    {
        // 批次 W3：只认出 2 个主战员标签时，位次可能错位，不记。
        var page = new InstallPage("拷问工具箱") { CandidateQuality = "史诗", MemberCount = 2, TargetMember = 1 };
        var (task, context, _) = Setup(page, SlotPriorities, trackTarget: true);

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.Contains(context.GetRecentLogs(), log => log.Contains("绑定第2号主战员", StringComparison.Ordinal));
        Assert.Null(task.RunState.TargetMemberPosition);
    }

    [Fact]
    public async Task InstallPageDeduplicatesOverlappingLevelTags()
    {
        // 第 1 号主战员的等级标签被重复匹配了一次（偏 3 像素、置信度低）：去重后其他主战员是第 2、3 号。
        var page = new InstallPage("火花面具")
        {
            CandidateQuality = "传说",
            LevelTags =
            [
                new FeatureBox("leveltag", MemberTagLeft, MemberTagTop[0], 20, 20, 0.99),
                new FeatureBox("leveltag", MemberTagLeft + 3, MemberTagTop[0] + 3, 20, 20, 0.50),
                new FeatureBox("leveltag", MemberTagLeft, MemberTagTop[1], 20, 20, 0.98),
                new FeatureBox("leveltag", MemberTagLeft, MemberTagTop[2], 20, 20, 0.97)
            ]
        };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: false, frame =>
            PaintMemberSlot(frame, 0, 0, "传说"));
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, MemberClickPoint(1));
    }

    // ---------------------------------------------------------------- 购买装备页面

    [Fact]
    public async Task PurchasePageWithUnreadablePriceKeepsBuying()
    {
        var page = new InstallPage("拷问工具箱") { Purchase = true, Price = "", CandidateQuality = "史诗" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(PurchasePoint, input.Clicks[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("未识别到价格，按价格低于当前信用点继续购买", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PurchasePageCancelsWhenPriceExceedsCredit()
    {
        var page = new InstallPage("拷问工具箱") { Purchase = true, Price = "600", Credit = "500" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, CancelPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("装备价格600大于当前信用点500", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PurchasePageBuysEquipmentForArchivedMember()
    {
        var page = new InstallPage("拷问工具箱") { Purchase = true, CandidateQuality = "史诗" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(MemberClickPoint(0), input.Clicks[0]);
        AssertPoint(PurchasePoint, input.Clicks[1]);
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("购买装备分配完成，价格=50，当前信用点=500", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PurchasePageDoesNotCheckChaosEquipmentAndCancelsWhenArchivedMemberDoesNotNeedIt()
    {
        var page = new InstallPage("随机之球") { Purchase = true, CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, ChaosWantedConfig(), trackTarget: true);
        task.RunState.PassFinalBossCount = 1;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(string.Empty, task.RunState.ChaosEquipmentEscape);
        AssertSingleClick(input, CancelPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("无需安装给目标主战员", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PurchasePageCancelsWhenEquipmentIsUnreadable()
    {
        var page = new InstallPage(null) { Purchase = true };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, CancelPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("购买装备无法识别装备信息", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PurchasePageCancelsWhenNoMemberCanTakeTheEquipment()
    {
        var page = new InstallPage("拷问工具箱") { Purchase = true, MemberCount = 0 };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, CancelPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("购买装备无法分配给任何主战员", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PurchasePageWithUnknownTargetBuysForARandomMember()
    {
        // ⚙「刷存档主战员」留空：认不出目标，购买页随机买给其他主战员（固定选第一个，即第 1 号）。
        var page = new InstallPage("突击护手") { Purchase = true, CandidateQuality = "普通" };
        var (task, context, input) = Setup(page, SlotPriorities, trackTarget: false, frame =>
            PaintMemberSlot(frame, 0, 1, "史诗"));
        Hold(task, 1, "拷问工具箱", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(MemberClickPoint(0), input.Clicks[0]);
        AssertPoint(PurchasePoint, input.Clicks[1]);
        Assert.Equal("拷问工具箱", task.RunState.EquipmentNames[1]);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("购买装备分配给其他主战员", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- r.chaos-equipment：只在获得装备页面检查

    [Theory]
    [InlineData(0, "after_first_boss")]
    [InlineData(1, "now")]
    public async Task ObtainPageSchedulesChaosRestartForUnwantedChaosItem(int passFinalBossCount, string expected)
    {
        var page = new InstallPage("随机之球") { CandidateQuality = "传说" };
        var (task, context, input) = Setup(page, ChaosWantedConfig(), trackTarget: true);
        task.RunState.PassFinalBossCount = passFinalBossCount;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(expected, task.RunState.ChaosEquipmentEscape);
        // 未配置的独特装备不占名额：刷存档主战员不要。批次 W4：默认分给其他主战员（第 2 号），不再提炼；
        // 混沌装备不符重开照常安排（上面的断言）。
        Assert.Equal(string.Empty, task.RunState.EquipmentNames[2]);
        AssertSingleClick(input, MemberClickPoint(1));
    }

    [Fact]
    public async Task ObtainPageWantedChaosItemDoesNotScheduleRestart()
    {
        var page = new InstallPage("乱世之触") { CandidateQuality = "传说" };
        var (task, context, _) = Setup(page, ChaosWantedConfig(), trackTarget: true);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(string.Empty, task.RunState.ChaosEquipmentEscape);
        Assert.Equal("乱世之触", task.RunState.EquipmentNames[0]);
    }

    // ---------------------------------------------------------------- h.handle_equipment.4 选择装备界面

    [Theory]
    [InlineData("深绿桎梏", "深绿黑夜", new[] { "深绿桎梏", "深绿黑夜" }, false)]
    [InlineData("深绿黑夜", "深绿桎梏", new[] { "深绿桎梏", "深绿黑夜" }, true)]
    [InlineData("深绿桎梏", "深绿黑夜", new[] { "深绿黑夜", "深绿桎梏" }, false)]
    [InlineData("深绿黑夜", "深绿桎梏", new[] { "深绿黑夜", "深绿桎梏" }, true)]
    public async Task ChoicePagePrefersNonUniqueWhenUniqueAlreadyHeld(
        string top,
        string bottom,
        string[] slot3,
        bool expectTop)
    {
        var config = new Dictionary<string, object>
        {
            ["装备1号位优先级"] = new[] { "混沌之识" },
            ["装备2号位优先级"] = new[] { "拷问工具箱" },
            ["装备3号位优先级"] = slot3
        };
        var (task, context, input) = SetupChoice(top, bottom, config);
        Hold(task, 0, "混沌之识");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, expectTop ? ChoiceTopPoint : ChoiceBottomPoint);
        Assert.True(task.RunState.EquipmentChoiceAwaitingInstall);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("候选装备「深绿桎梏」不优先选择", StringComparison.Ordinal));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("优先选择3号位装备「深绿黑夜」", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("深绿桎梏", "深绿黑夜")]
    [InlineData("深绿黑夜", "深绿桎梏")]
    public async Task ChoicePagePicksFirstRankedCandidateWhenSlotIsEmpty(string top, string bottom)
    {
        // 没装独特装备时两件都不拦。保持 Python 行为：装备位没记录装备时，排在上面、在优先级里的候选直接选中，
        // 不再比较两件候选谁排名更靠前（utils.py:3627 `not current_name or rank < current_rank`）。
        var config = new Dictionary<string, object>
        {
            ["装备1号位优先级"] = new[] { "混沌之识" },
            ["装备2号位优先级"] = new[] { "拷问工具箱" },
            ["装备3号位优先级"] = new[] { "深绿桎梏", "深绿黑夜" }
        };
        var (task, context, input) = SetupChoice(top, bottom, config);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, ChoiceTopPoint);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("不优先选择", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChoicePageFallbackSkipsBlockedUniqueAndPrefersEmptySlot()
    {
        var (task, context, input) = SetupChoice("火花面具", "突击护手", SlotPriorities);
        Hold(task, 0, "乱世之触");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, ChoiceBottomPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("优先选择空缺的2号位装备「突击护手」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChoicePageFallbackPicksRandomCandidateWhenSlotsAreOccupied()
    {
        var (task, context, input) = SetupChoice("美食之书", "突击护手", NoUniquePriorities);
        Hold(task, 0, "黑曜石剑", "普通");
        Hold(task, 1, "截骨机", "普通");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, ChoiceTopPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("对应位置均非空，随机选择一个装备", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChoicePagePicksFirstSlotWithPriorityUpgrade()
    {
        // 3 号位候选排名更靠前，但 1 号位先看：1 号位候选比当前装备靠前就选它。
        var (task, context, input) = SetupChoice("异象石碑", "混沌之识", SlotPriorities);
        Hold(task, 0, "蚀化臂铠", "史诗");

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, ChoiceBottomPoint);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("优先选择1号位装备「混沌之识」，当前装备「蚀化臂铠」", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChoicePageWaitsWhenCandidateIsIncomplete()
    {
        var (task, context, input) = SetupChoice("美食之书", null, SlotPriorities);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Empty(input.Clicks);
        Assert.False(task.RunState.EquipmentChoiceAwaitingInstall);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("候选装备信息不完整", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChoicePageDoesNotCheckChaosEquipment()
    {
        var (task, context, input) = SetupChoice("错乱之骰", "美食之书", ChaosWantedConfig());
        task.RunState.PassFinalBossCount = 1;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Single(input.Clicks);
        Assert.Equal(string.Empty, task.RunState.ChaosEquipmentEscape);
    }

    // ---------------------------------------------------------------- #81 handle_pending_chaos_equipment_escape

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingChaosEscapeClicksMenuThenEscapeRouteEscapes(bool stableMode)
    {
        var task = new ChaosModeTask();
        task.RunState.ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeNow;
        var input = new RecordingInputSink();

        var frames = new StaticFrameSource(CreateFrame());
        // ⚙「刷存档主战员」留空：不让排在前面的 Python #3 handle_save_target_member 先点开信息统计页。
        var config = new Dictionary<string, object> { ["刷存档主战员"] = string.Empty };
        var hpContext = CreateContext(CreateFrame(), Ocr(LineAt("1195/2165", 0.209, 0.040)), input, config, NoFeatures(), stableMode, frames);
        Assert.True(await task.RunOnceAsync(hpContext, CancellationToken.None));
        AssertSingleClick(input, new RelativePoint(0.959, 0.053));
        Assert.Contains(hpContext.GetRecentLogs(), log => log.Contains("刷到的混沌系列装备不是想要的，触发退出重开", StringComparison.Ordinal));

        // 菜单打开后：escape 路由（Python #79）凭下发的逃脱指令点「逃脱」，并记 is_escaped。
        var menuContext = CreateContext(CreateFrame(), Ocr(LineAt("逃脱", 0.952, 0.928, 100)), input, config, NoFeatures(), stableMode, frames);
        Assert.True(await task.RunOnceAsync(menuContext, CancellationToken.None));
        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(new RelativePoint(0.952, 0.928), input.Clicks[1]);
        Assert.True(task.RunState.IsEscaped);
        Assert.False(ChaosEquipmentLogic.ChaosEquipmentEscapeDue(task.RunState));
    }

    [Fact]
    public async Task PendingChaosEscapeWaitsUntilHpIsReadable()
    {
        var task = new ChaosModeTask();
        task.RunState.ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeNow;
        var input = new RecordingInputSink();
        var context = CreateContext(CreateFrame(), Ocr(LineAt("某个弹窗", 0.5, 0.5)), input, null, NoFeatures());

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(input.Clicks, click => IsNear(click, new RelativePoint(0.959, 0.053)));
    }

    [Theory]
    [InlineData("", 1, false)]
    [InlineData("after_first_boss", 0, false)]
    [InlineData("now", 0, true)]
    public async Task PendingChaosEscapeIgnoresPagesWhenNotDue(string timing, int passFinalBossCount, bool escaped)
    {
        var task = new ChaosModeTask();
        task.RunState.ChaosEquipmentEscape = timing;
        task.RunState.PassFinalBossCount = passFinalBossCount;
        task.RunState.IsEscaped = escaped;
        var input = new RecordingInputSink();
        var context = CreateContext(CreateFrame(), Ocr(LineAt("1195/2165", 0.209, 0.040)), input, null, NoFeatures());

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(input.Clicks, click => IsNear(click, new RelativePoint(0.959, 0.053)));
    }

    [Fact]
    public void PendingChaosEscapeRouteRunsAfterEscapeRoute()
    {
        var routes = ChaosModeTask.GetFrameRoutePriorities().ToDictionary(route => route.Id, route => route.Priority);
        Assert.True(routes["escape"] < routes["pending-chaos-equipment-escape"]);
        Assert.True(routes["pending-chaos-equipment-escape"] < routes["stage-end-data-details"]);
    }

    // ---------------------------------------------------------------- _finish_only_first_layer（r.chaos-equipment ②）

    [Fact]
    public async Task FirstLayerSettlementExitsWhenChaosEscapeIsScheduled()
    {
        var task = new ChaosModeTask();
        task.RunState.ChaosEquipmentEscape = ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss;
        task.RunState.PassFinalBossCount = 1;
        var input = new RecordingInputSink();
        var context = CreateContext(CreateFrame(), Ocr(LineAt("结算", 0.552, 0.067, 80)), input, null, NoFeatures());

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        AssertSingleClick(input, new RelativePoint(0.959, 0.051));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("混沌装备不符重开: 已通关第一层，退出结算页面重开", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FirstLayerSettlementWithoutChaosEscapeDoesNotExit()
    {
        var task = new ChaosModeTask();
        task.RunState.PassFinalBossCount = 1;
        var input = new RecordingInputSink();
        var context = CreateContext(CreateFrame(), Ocr(LineAt("结算", 0.552, 0.067, 80)), input, null, NoFeatures());

        await task.RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(input.Clicks, click => IsNear(click, new RelativePoint(0.959, 0.051)));
    }

    // ---------------------------------------------------------------- helpers

    private sealed record InstallPage(string? Name)
    {
        public string Type { get; init; } = string.Empty;
        public string CandidateQuality { get; init; } = "普通";
        public bool Purchase { get; init; }
        public string Price { get; init; } = "50";
        public string Credit { get; init; } = "500";
        public int MemberCount { get; init; } = 3;
        public bool TargetAvatar { get; init; } = true;
        public int TargetMember { get; init; }
        public FeatureBox[]? LevelTags { get; init; }
        public string[] BottomButtons { get; init; } = ["提炼", "安装"];
    }

    private static (ChaosModeTask Task, TaskContext Context, RecordingInputSink Input) Setup(
        InstallPage page,
        IReadOnlyDictionary<string, object> priorities,
        bool trackTarget,
        Action<BgraFrame>? paint = null)
    {
        var frame = CreateFrame();
        SetQuality(frame, 0.117, 0.409, page.CandidateQuality);
        paint?.Invoke(frame);

        var lines = new List<OcrTextLine>
        {
            LineAt("装备", 0.499, 0.126, 84, 40),
            LineAt("请选择主战员", 0.921, 0.135, 170, 28)
        };
        if (page.Name is not null)
        {
            lines.Add(LineAt(page.Name, 0.343, 0.407, 200, 36));
            if (page.Type.Length > 0)
            {
                lines.Add(LineAt(page.Type, 0.255, 0.466, 100, 28));
            }

            lines.Add(LineAt("战斗开始时，获得效果", 0.36, 0.58, 300, 30));
        }

        if (page.Purchase)
        {
            lines.Add(LineAt("取消", CancelPoint.X, CancelPoint.Y, 80));
            lines.Add(LineAt("购买", PurchasePoint.X, PurchasePoint.Y, 80));
            if (page.Price.Length > 0)
            {
                lines.Add(LineAt(page.Price, 0.50, 0.93, 60));
            }

            lines.Add(LineAt(page.Credit, 0.743, 0.05, 60));
        }
        else
        {
            for (var index = 0; index < page.BottomButtons.Length; index++)
            {
                lines.Add(LineAt(page.BottomButtons[index], 0.65 + (0.2 * index), 0.93, 80));
            }
        }

        var features = new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["leveltag"] = page.LevelTags ?? MemberTagTop
                .Take(page.MemberCount)
                .Select((top, index) => new FeatureBox("leveltag", MemberTagLeft, top, 20, 20, 0.99 - (index * 0.01)))
                .ToArray()
        };
        if (trackTarget && page.TargetAvatar && page.MemberCount > 0)
        {
            features["target_member_tiny"] =
                [new FeatureBox("target_member_tiny", 1040, MemberTagTop[page.TargetMember] + 3, 20, 20, 0.99)];
        }

        var config = new Dictionary<string, object>(priorities);
        if (trackTarget)
        {
            config["刷存档主战员"] = "海德玛丽";
        }

        var input = new RecordingInputSink();
        var context = CreateContext(frame, Ocr([.. lines]), input, config, new StaticFeatureMatcher(features));
        var task = new ChaosModeTask();
        task.RunState.EquipmentRandom = new FirstChoiceRandom();
        return (task, context, input);
    }

    private static (ChaosModeTask Task, TaskContext Context, RecordingInputSink Input) SetupChoice(
        string? top,
        string? bottom,
        IReadOnlyDictionary<string, object> priorities)
    {
        var lines = new List<OcrTextLine> { LineAt("装备", 0.499, 0.126, 84, 40) };
        if (top is not null)
        {
            lines.Add(LineAt(top, 0.54, 0.247, 200, 36));
            lines.Add(LineAt("战斗开始时，获得效果", 0.55, 0.41, 300, 30));
        }

        if (bottom is not null)
        {
            lines.Add(LineAt(bottom, 0.55, 0.58, 200, 36));
            lines.Add(LineAt("战斗开始时，获得效果", 0.55, 0.75, 300, 30));
        }

        var input = new RecordingInputSink();
        var context = CreateContext(CreateFrame(), Ocr([.. lines]), input, priorities, NoFeatures());
        var task = new ChaosModeTask();
        task.RunState.EquipmentRandom = new FirstChoiceRandom();
        return (task, context, input);
    }

    private static Dictionary<string, object> ChaosWantedConfig() => new()
    {
        [ChaosEquipmentLogic.ChaosEquipmentRestartKey] = true,
        ["装备1号位优先级"] = new[] { "乱世之触", "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { "拷问工具箱" },
        ["装备3号位优先级"] = new[] { "异象石碑" }
    };

    private static string Drop(
        ChaosRunState state,
        string name,
        IReadOnlyList<IReadOnlyList<string>>? priorities = null,
        bool enabled = true,
        List<string>? logs = null)
    {
        ChaosEquipmentLogic.CheckChaosEquipmentDrop(
            state,
            enabled,
            name,
            priorities ?? RawChaosWanted,
            Catalog,
            message => logs?.Add(message));
        return state.ChaosEquipmentEscape;
    }

    private static void Hold(ChaosModeTask task, int slot, string name, string quality = "传说")
    {
        task.RunState.EquipmentNames[slot] = name;
        task.RunState.EquipmentQualities[slot] = quality;
    }

    private static ChaosEquipmentCandidate Candidate(string ocrName, string name, int slot, string quality)
        => new(ocrName, name, string.Empty, string.Empty, slot, [], null, quality, 0, 0);

    private static string[] Empty3() => ["", "", ""];

    private static void AssertMatch(string? name, int? rank, (string? Name, int? Rank) actual)
    {
        Assert.Equal(name, actual.Name);
        Assert.Equal(rank, actual.Rank);
    }

    private static (double X, double Y) MemberTagCenter(int member)
        => ((MemberTagLeft + 10) / (double)FrameWidth, (MemberTagTop[member] + 10) / (double)FrameHeight);

    private static RelativePoint MemberClickPoint(int member)
        => new(0.756, MemberTagCenter(member).Y);

    /// <summary>把第 <paramref name="member"/> 号主战员的某个装备位涂成指定品质（Python _member_equipment_qualities 的两个检测点）。</summary>
    private static void PaintMemberSlot(BgraFrame frame, int member, int slot, string quality)
    {
        var (centerX, centerY) = MemberTagCenter(member);
        var probe = ChaosEquipmentLogic.MemberSlotProbePoints(centerX, centerY)[slot];
        if (quality.Length == 0)
        {
            SetPixel(frame, probe.EmptyX, probe.EmptyY, 15, 15, 15);
            return;
        }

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
    {
        var click = Assert.Single(input.Clicks);
        AssertPoint(expected, click);
    }

    private static void AssertPoint(RelativePoint expected, RelativePoint actual)
        => Assert.True(
            IsNear(actual, expected),
            $"点击 ({actual.X:0.000}, {actual.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})。");

    private static bool IsNear(RelativePoint actual, RelativePoint expected)
        => Math.Abs(actual.X - expected.X) <= 0.006 && Math.Abs(actual.Y - expected.Y) <= 0.006;

    private static StaticFeatureMatcher NoFeatures()
        => new(new Dictionary<string, IReadOnlyList<FeatureBox>>());

    private static TaskContext CreateContext(
        BgraFrame frame,
        OcrFrameResult ocr,
        IInputSink input,
        IReadOnlyDictionary<string, object>? config,
        IFeatureMatcher featureMatcher,
        bool stableMode = false,
        IFrameSource? frames = null)
        => new(
            "equipment-rules-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            frames ?? new StaticFrameSource(frame),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            taskConfigSchema: stableMode ? ChaosModeConfigSchema.Instance : null,
            featureMatcher: featureMatcher);

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private static OcrTextLine LineAt(string text, double relativeX, double relativeY, int width = 160, int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((relativeX * FrameWidth) - (width / 2d)),
                (int)Math.Round((relativeY * FrameHeight) - (height / 2d)),
                width,
                height));

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[FrameWidth * FrameHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(FrameWidth, FrameHeight, pixels);
    }

    /// <summary>装备页的 random.choice 固定选第一个，让断言稳定。</summary>
    private sealed class FirstChoiceRandom : Random
    {
        public override int Next(int maxValue) => 0;
    }

    private sealed class StaticFrameSource(BgraFrame frame) : IFrameSource
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestBgraFrameLease Next()
            => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence) : FrameLease(
        sequence,
        DateTimeOffset.Now,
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
