using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Kes.Tasks;

/// <summary>Python ShopBadgeDetection (utils.py:5084)：一次货架刻印角标检测的结果。</summary>
/// <param name="EngravedIndexes">置信度 ≥ 阈值（0.85）的信用点图标索引。</param>
/// <param name="BorderlineConfidences">落在边界区间（0.80 ≤ 分数 ＜ 0.85）的格子及其分数（4 位小数）。</param>
/// <param name="BadgeTypes">达到阈值、且能可靠区分光/暗的格子 → "light" / "dark"。</param>
/// <param name="TypeUncertainIndexes">达到阈值，但光/暗两种模板分数太接近、无法确定类型的格子。</param>
public sealed record ChaosShopBadgeDetection(
    IReadOnlySet<int> EngravedIndexes,
    IReadOnlyDictionary<int, double> BorderlineConfidences,
    IReadOnlyDictionary<int, string> BadgeTypes,
    IReadOnlySet<int> TypeUncertainIndexes)
{
    public static ChaosShopBadgeDetection Empty { get; } = new(
        new HashSet<int>(),
        new Dictionary<int, double>(),
        new Dictionary<int, string>(),
        new HashSet<int>());

    /// <summary>Python badge_count = len(engraved_indexes)。</summary>
    public int BadgeCount => EngravedIndexes.Count;
}

/// <summary>Python 刻印专业模式检查点走向（utils_equipment_engraving.py:621-623）。</summary>
public enum ChaosProModeCheckPointAction
{
    /// <summary>未判定（C# 状态初值）。</summary>
    None,

    /// <summary>PRO_MODE_ACTION_STOP_FOR_REVIEW：三个装备位都达标，停止程序供人工检查。</summary>
    StopForReview,

    /// <summary>PRO_MODE_ACTION_ESCAPE：不达标，点「退出」并逃脱重开。</summary>
    Escape,

    /// <summary>PRO_MODE_ACTION_PAUSE_NO_EXIT：不达标又找不到「退出」，暂停等人工处理。</summary>
    PauseNoExit
}

/// <summary>
/// 装备刻印纯逻辑：Python ok_tasks/utils_equipment_engraving.py 全部函数，加上 utils.py 里与刻印相关、
/// 不依赖截图的判断（第一层Boss后刻印数量、商店删卡门槛/上限、刻印角标分数归类）。
/// 不做截图、OCR、点击；页面侧接口在 ChaosModeTask.Engraving.cs。
/// </summary>
public static class ChaosEngravingLogic
{
    /// <summary>⚙「刷装备刻印」（Python default_config，默认 False）。</summary>
    public const string EngravingEnabledKey = "刷装备刻印";

    /// <summary>⚙「装备刻印优先级」（默认空列表，越靠前优先级越高）。</summary>
    public const string EngravingPriorityKey = "装备刻印优先级";

    /// <summary>⚙「刷装备刻印信用点下限」（默认 300）。</summary>
    public const string EngravingCreditFloorKey = "刷装备刻印信用点下限";

    public const int DefaultEngravingCreditFloor = 300;

    /// <summary>⚙「刻印专业模式」（默认 False）。</summary>
    public const string ProModeKey = "刻印专业模式";

    /// <summary>⚙「商店删卡信用点下限」（默认 0，只在刻印专业模式下生效）。</summary>
    public const string ShopRemovalCreditFloorKey = "商店删卡信用点下限";

    /// <summary>⚙「商店删卡次数上限」（默认 2，只在刻印专业模式下生效）。</summary>
    public const string ShopRemovalLimitKey = "商店删卡次数上限";

    /// <summary>Python SHOP_REMOVE_CARD_LIMIT_PRO_MODE_DEFAULT (utils.py:5339)。</summary>
    public const int ShopRemovalLimitProModeDefault = 2;

    /// <summary>⚙「第一层Boss后最少刻印数」（Python FIRST_LAYER_ENGRAVING_REQUIREMENT_KEY，默认 0，范围 0-3）。</summary>
    public const string FirstLayerRequirementKey = "第一层Boss后最少刻印数";

    /// <summary>node_status["first_layer_engraving_check"] 的取值。</summary>
    public const string FirstLayerCheckPassed = "passed";

    public const string FirstLayerCheckFailed = "failed";

    public const string LightType = "light";
    public const string DarkType = "dark";

    /// <summary>Python ENGRAVING_TYPE_LABELS。</summary>
    public static IReadOnlyDictionary<string, string> TypeLabels { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LightType] = "光之刻印",
            [DarkType] = "暗之刻印"
        };

    /// <summary>Python _ENGRAVING_BADGE_THRESHOLD (utils.py:5064)。</summary>
    public const double BadgeThreshold = 0.85;

    /// <summary>Python _ENGRAVING_BADGE_BORDERLINE_FLOOR (utils.py:5068)。</summary>
    public const double BadgeBorderlineFloor = 0.80;

    /// <summary>Python _ENGRAVING_BADGE_TYPE_AMBIGUITY_MARGIN (utils.py:5072)。</summary>
    public const double BadgeTypeAmbiguityMargin = 0.05;

    /// <summary>Python _detect_shop_engraving_badges 的多尺度 (utils.py:5229)。</summary>
    public static IReadOnlyList<double> BadgeScales { get; } = [0.8, 0.9, 1.0, 1.1, 1.2, 1.3];

    /// <summary>上面的比例按 0.1 递增（传给匹配器的 FeatureScaleRange 步长）。</summary>
    public const double BadgeScaleStep = 0.1;

    /// <summary>Python 角标搜索区域的上下沿（帧高比例，utils.py:5208）。</summary>
    public const double BadgeSearchTop = 0.35;

    public const double BadgeSearchBottom = 0.85;

    // Python _SHOP_CELL_*（utils.py:5136-5139）：商品格子相对信用点图标中心的偏移。
    private const double ShopCellLeft = 0.030;
    private const double ShopCellRight = 0.150;
    private const double ShopCellTop = 0.360;
    private const double ShopCellBottomGap = 0.020;

    /// <summary>Python PRO_MODE_ESCAPE_LAYER：检查点在第二层（层下标 1）关底Boss前。</summary>
    public const int ProModeEscapeLayer = 1;

    /// <summary>Python ENGRAVING_ICON_MARKS：OCR 把刻印图标识别成的字符。</summary>
    public static IReadOnlyList<string> EngravingIconMarks { get; } = ["🎆"];

    /// <summary>Python _ENGRAVING_FIELDS：第三赛季装备刻印全部词条（GameKee czn/724142）。</summary>
    private static readonly IReadOnlyList<(string Type, string[] Fields)> EngravingFields =
    [
        (LightType,
        [
            "回合开始时对随机敌人造成50%的固定伤害",
            "若本回合行动次数减少3以上，则对行动次数最低的敌人造成削弱1",
            "自身的快速卡牌伤害量增加25%",
            "自身卡牌触发时，以30%的机率使所有敌人行动次数增加1（每回合1次）",
            "回合开始时对拥有护盾的随机敌人造成100%的固定伤害",
            "友军以能力生成5张以上卡牌时，自身的额外攻击伤害量+30%（每回合1次）",
            "回合开始时对行动次数最低的目标造成100%的固定伤害",
            "回合开始时对行动次数最低的目标造成削弱2",
            "回合结束时，若有保留的卡牌，获得50%固定护盾",
            "敌人的行动次数增加时，持续1回合友军的攻击卡牌伤害量+50%（每回合1次）",
            "受击时，对攻击者在脆弱、削弱中随机赋予1个（每回合1次）",
            "友军快速卡牌触发时，接下来触发的自身攻击卡牌伤害量增加25%（每回合1次）",
            "友军击破时，目标的行动次数增加2（每回合1次）",
            "光之刻印+1",
            "黑暗刻印+1",
            "回合开始时，若手牌中有友军的连结卡牌，对随机敌人造成共鸣1",
            // 旧版词条文字别名（同样只出现在光之刻印）：
            "己方主动生成5张或更多卡牌时，自身额外攻击伤害量+30%（每回合1次）"
        ]),
        (DarkType,
        [
            "友军以能力丢弃2张卡牌时，抽取1张安息卡牌（每场战斗1次）",
            "若友军以能力丢弃安息卡牌，抽取1（每回合1次）",
            "自身的安息卡牌伤害量增加25%",
            "自身的消灭卡牌伤害量增加25%",
            "当坟墓的卡牌数为7张以上时，自身攻击卡牌伤害量增加30%（不可叠加）",
            "若自身卡牌被丢弃，接下来使用的自身攻击卡牌伤害量+100%（每回合1次）",
            "回合开始时若手牌中有安息卡牌，对随机敌方造成60%的固定伤害",
            "坟墓有15张以上的卡牌时，自身攻击卡牌暴击伤害+15%（不可叠加）",
            "回合结束时，对带有减益效果的随机敌方造成100%的固定伤害",
            "额外攻击时，持续1回合士气1（每回合1次）",
            "受击时，随机丢弃手牌中1张安息卡牌（每回合1次）",
            "自身的主导卡牌被丢弃时启动（每回合1次）",
            "若坟墓有40张以上的卡牌，则士气2（每场战斗1次）",
            "光之刻印+1",
            "黑暗刻印+1",
            "当自身卡牌因能力从坟墓消灭时，友军的攻击卡牌伤害量+1%（最多25%）"
        ])
    ];

    private static readonly Regex NonEngravingTextPattern = new(
        "[^0-9A-Za-z\u4e00-\u9fff]",
        RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<(string Type, string[] Fields)> NormalizedEngravingFields =
        EngravingFields
            .Select(entry => (entry.Type, entry.Fields.Select(NormalizeEngravingText).ToArray()))
            .ToArray();

    /// <summary>Python _normalize：去首尾空白，null 当空串。</summary>
    private static string Clean(string? text) => (text ?? string.Empty).Trim();

    /// <summary>Python _normalize_engraving_text：NFKC 后只保留中英文数字，再转小写。</summary>
    public static string NormalizeEngravingText(string? text)
    {
        var normalized = (text ?? string.Empty).Normalize(NormalizationForm.FormKC);
        return NonEngravingTextPattern.Replace(normalized, string.Empty).ToLowerInvariant();
    }

    /// <summary>
    /// Python engraving_types_for_keywords：目标刻印关键词可能对应的刻印类型。
    /// 空集合 = 无法判断（没有关键词，或任一关键词归一化后为空/在词条表里找不到），调用方不按类型过滤。
    /// </summary>
    public static IReadOnlySet<string> EngravingTypesForKeywords(IEnumerable<string?>? keywords)
    {
        var usable = (keywords ?? [])
            .Where(keyword => keyword is not null && keyword.Trim().Length > 0)
            .Select(keyword => keyword!)
            .ToArray();
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (usable.Length == 0)
        {
            return allowed;
        }

        foreach (var keyword in usable)
        {
            var normalizedKeyword = NormalizeEngravingText(keyword);
            if (normalizedKeyword.Length == 0)
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (type, fields) in NormalizedEngravingFields)
            {
                if (fields.Any(field => field.Contains(normalizedKeyword, StringComparison.Ordinal)
                                        || normalizedKeyword.Contains(field, StringComparison.Ordinal)))
                {
                    matched.Add(type);
                }
            }

            if (matched.Count == 0)
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            allowed.UnionWith(matched);
        }

        return allowed;
    }

    /// <summary>Python best_engraving_rank：描述命中的「装备刻印优先级」最小下标；未命中返回 null。</summary>
    public static int? BestEngravingRank(string? description, IReadOnlyList<string?>? keywords)
    {
        var cleaned = Clean(description);
        if (cleaned.Length == 0 || keywords is null || keywords.Count == 0)
        {
            return null;
        }

        int? best = null;
        for (var rank = 0; rank < keywords.Count; rank++)
        {
            var keyword = Clean(keywords[rank]);
            if (keyword.Length == 0)
            {
                continue;
            }

            if (cleaned.Contains(keyword, StringComparison.Ordinal) && (best is null || rank < best))
            {
                best = rank;
            }
        }

        return best;
    }

    /// <summary>Python has_target_engraving。</summary>
    public static bool HasTargetEngraving(string? description, IReadOnlyList<string?>? keywords)
        => BestEngravingRank(description, keywords) is not null;

    /// <summary>Python has_engraving_icon_mark：只认正向证据（看到图标字符）。</summary>
    public static bool HasEngravingIconMark(string? description)
    {
        var cleaned = Clean(description);
        return EngravingIconMarks.Any(mark => cleaned.Contains(mark, StringComparison.Ordinal));
    }

    /// <summary>Python resolve_candidate_engraving_flag：角标结论为真直接采信，否则看描述里的刻印图标。</summary>
    public static bool? ResolveCandidateEngravingFlag(bool? candidateHasEngraving, string? candidateDescription)
    {
        if (candidateHasEngraving == true)
        {
            return true;
        }

        return HasEngravingIconMark(candidateDescription) ? true : candidateHasEngraving;
    }

    /// <summary>
    /// Python resolve_slot_description_after_install：候选自带刻印（角标为真 / 描述有刻印图标 / 命中目标刻印）
    /// 时记候选描述；否则继承该位原描述（原描述为空时回退候选描述）。
    /// </summary>
    public static string ResolveSlotDescriptionAfterInstall(
        string? currentDescription,
        string? candidateDescription,
        IReadOnlyList<string?>? keywords = null,
        bool? candidateHasEngraving = null)
    {
        var candidate = Clean(candidateDescription);
        if (candidateHasEngraving == true
            || HasEngravingIconMark(candidate)
            || HasTargetEngraving(candidate, keywords ?? []))
        {
            return candidate;
        }

        var inherited = Clean(currentDescription);
        return inherited.Length > 0 ? inherited : candidate;
    }

    /// <summary>Python matches_target_name：双向包含（只去首尾空白）；目标名列表为空恒为 false。</summary>
    public static bool MatchesTargetName(string? name, IReadOnlyList<string?>? targetNames)
    {
        var cleaned = Clean(name);
        if (cleaned.Length == 0 || targetNames is null || targetNames.Count == 0)
        {
            return false;
        }

        foreach (var target in targetNames)
        {
            var cleanedTarget = Clean(target);
            if (cleanedTarget.Length == 0)
            {
                continue;
            }

            if (cleaned.Contains(cleanedTarget, StringComparison.Ordinal)
                || cleanedTarget.Contains(cleaned, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Python slot_allows_any_name：目标名列表为空（或全是空白）时这一位不限装备名。</summary>
    public static bool SlotAllowsAnyName(IReadOnlyList<string?>? targetNames)
        => targetNames is null
           || targetNames.Count == 0
           || targetNames.All(target => Clean(target).Length == 0);

    /// <summary>Python is_slot_completed：名字命中目标名（不限名时视为满足）且描述命中任意目标刻印。</summary>
    public static bool IsSlotCompleted(
        string? currentName,
        string? currentDescription,
        IReadOnlyList<string?>? targetNames,
        IReadOnlyList<string?>? keywords)
    {
        if (!SlotAllowsAnyName(targetNames) && !MatchesTargetName(currentName, targetNames))
        {
            return false;
        }

        return HasTargetEngraving(currentDescription, keywords);
    }

    /// <summary>Python should_assign_to_target_member：候选是否分配给目标主战员（刻印进展判定）。</summary>
    public static ChaosEquipmentInstallDecision ShouldAssignToTargetMember(
        string? currentName,
        string? currentDescription,
        string? candidateName,
        string? candidateDescription,
        IReadOnlyList<string?>? targetNames,
        IReadOnlyList<string?>? keywords,
        bool? candidateHasEngraving = null)
    {
        if (IsSlotCompleted(currentName, currentDescription, targetNames, keywords))
        {
            return new(false, "装备已完成（目标名+目标刻印均已满足），无需继续替换");
        }

        var slotRank = BestEngravingRank(currentDescription, keywords);
        var candidateRank = BestEngravingRank(candidateDescription, keywords);
        var candidateIsTargetName = MatchesTargetName(candidateName, targetNames);

        // 情况1：候选刻印更优（或装备当前没有任何目标刻印）。
        if (candidateRank is int betterRank && (slotRank is null || betterRank < slotRank))
        {
            var place = (betterRank + 1).ToString(CultureInfo.InvariantCulture);
            if (candidateIsTargetName)
            {
                return new(true, $"候选装备命中优先级更高的刻印（排名第{place}），且命中目标名，一步到位");
            }

            if (SlotAllowsAnyName(targetNames))
            {
                return new(true, $"候选装备命中优先级更高的刻印（排名第{place}），该装备不限装备名，直接换上");
            }

            return new(true, $"候选装备命中优先级更高的刻印（排名第{place}），优先占住更优刻印（哪怕名字不对）");
        }

        // 情况2：候选不含任何目标刻印——区分「真的没有刻印」与「自带非目标刻印」。
        if (candidateRank is null)
        {
            if (candidateHasEngraving == true)
            {
                return new(false, "候选装备自带的是非目标刻印，安装会覆盖并降级装备当前刻印，拒绝");
            }

            if (candidateIsTargetName)
            {
                return new(true, "候选装备命中目标名且不带任何刻印，通过继承机制安全替换（保留原有刻印）");
            }

            return new(false, "候选装备既未命中目标名，也不带任何目标刻印，没有任何进展");
        }

        // 到这里 candidateRank、slotRank 都不为 null，且 candidateRank >= slotRank。
        var candidatePlace = (candidateRank.Value + 1).ToString(CultureInfo.InvariantCulture);
        if (candidateRank == slotRank && candidateIsTargetName)
        {
            return new(true, $"候选装备刻印优先级与装备当前相同（排名第{candidatePlace}），且命中目标名，换名不会让刻印退步");
        }

        if (candidateRank > slotRank)
        {
            var slotPlace = (slotRank!.Value + 1).ToString(CultureInfo.InvariantCulture);
            return new(
                false,
                $"候选装备自带的刻印优先级（排名第{candidatePlace}）低于装备当前已有的（排名第{slotPlace}），安装会导致刻印降级，拒绝");
        }

        return new(false, "候选装备刻印优先级与装备当前相同，但名字不是目标名，没有新进展");
    }

    /// <summary>Python should_refine_free_equipment：刻印专业模式下免费获得、判定不分配的装备直接提炼。</summary>
    public static bool ShouldRefineFreeEquipment(
        bool isPurchasePage,
        bool engravingMode,
        bool proMode,
        bool slotEvaluated,
        bool assignToTargetMember)
    {
        if (!(engravingMode && proMode))
        {
            return false;
        }

        if (isPurchasePage || !slotEvaluated)
        {
            return false;
        }

        return !assignToTargetMember;
    }

    /// <summary>
    /// Python name_only_candidate_slot：这件不带角标的货架装备能给哪个装备位补上名字
    /// （命中该位目标名、该位当前名字没命中、该位已有目标刻印）；没有返回 null。
    /// </summary>
    public static int? NameOnlyCandidateSlot(
        string? candidateName,
        IReadOnlyList<(string Name, string Description, IReadOnlyList<string> TargetNames)> slotStates,
        IReadOnlyList<string?>? keywords)
    {
        ArgumentNullException.ThrowIfNull(slotStates);
        for (var slot = 0; slot < slotStates.Count; slot++)
        {
            var (currentName, currentDescription, targetNames) = slotStates[slot];
            if (!MatchesTargetName(candidateName, targetNames))
            {
                continue;
            }

            if (MatchesTargetName(currentName, targetNames))
            {
                continue;
            }

            if (BestEngravingRank(currentDescription, keywords) is null)
            {
                continue;
            }

            return slot;
        }

        return null;
    }

    /// <summary>Python _describe_slot_missing：这个装备位差什么（日志用）。</summary>
    private static string DescribeSlotMissing(
        int slot,
        string? name,
        string? description,
        IReadOnlyList<string?> targetNames,
        IReadOnlyList<string?>? keywords)
    {
        if (!SlotAllowsAnyName(targetNames) && !MatchesTargetName(name, targetNames))
        {
            var nameText = Clean(name);
            if (nameText.Length == 0)
            {
                nameText = "空";
            }

            var targetText = string.Join("、", targetNames.Select(Clean).Where(target => target.Length > 0));
            if (targetText.Length == 0)
            {
                targetText = "（没配置）";
            }

            return $"{slot + 1}号位装备名「{nameText}」不在目标名列表（{targetText}）里";
        }

        if (!HasTargetEngraving(description, keywords))
        {
            return $"{slot + 1}号位「{Clean(name)}」没有命中任何目标刻印";
        }

        return $"{slot + 1}号位「{Clean(name)}」未达标";
    }

    /// <summary>Python slots_all_completed：三个装备位是否都拿到「目标名+任意一项目标刻印」，以及未达标说明。</summary>
    public static (bool Completed, IReadOnlyList<string> Missing) SlotsAllCompleted(
        IReadOnlyList<(string Name, string Description)> currentStates,
        IReadOnlyList<IReadOnlyList<string>> targetNamesPerSlot,
        IReadOnlyList<string?>? keywords)
    {
        ArgumentNullException.ThrowIfNull(currentStates);
        ArgumentNullException.ThrowIfNull(targetNamesPerSlot);
        var missing = new List<string>();
        for (var slot = 0; slot < 3; slot++)
        {
            var (name, description) = slot < currentStates.Count ? currentStates[slot] : (string.Empty, string.Empty);
            IReadOnlyList<string?> targetNames = slot < targetNamesPerSlot.Count ? targetNamesPerSlot[slot] : [];
            if (IsSlotCompleted(name, description, targetNames, keywords))
            {
                continue;
            }

            missing.Add(DescribeSlotMissing(slot, name, description, targetNames, keywords));
        }

        return (missing.Count == 0, missing);
    }

    /// <summary>Python is_pro_mode_escape_check_point：第二层、且路线页只剩最终Boss。</summary>
    public static bool IsProModeEscapeCheckPoint(int layerIndex, bool isFinalBoss)
        => layerIndex == ProModeEscapeLayer && isFinalBoss;

    /// <summary>Python decide_pro_mode_check_point_action。</summary>
    public static ChaosProModeCheckPointAction DecideProModeCheckPointAction(bool completed, bool exitBoxFound)
    {
        if (completed)
        {
            return ChaosProModeCheckPointAction.StopForReview;
        }

        return exitBoxFound ? ChaosProModeCheckPointAction.Escape : ChaosProModeCheckPointAction.PauseNoExit;
    }

    /// <summary>Python _count_target_engraving_slots (utils.py:2628)：前三个装备位里描述命中目标刻印的件数。</summary>
    public static int CountTargetEngravingSlots(IReadOnlyList<string> descriptions, IReadOnlyList<string?>? keywords)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        return descriptions.Take(3).Count(description => HasTargetEngraving(description, keywords));
    }

    /// <summary>Python _first_layer_engraving_requirement (utils.py:2639)：没开刷装备刻印为 0，否则夹到 0-3。</summary>
    public static int FirstLayerEngravingRequirement(bool engravingEnabled, int configured)
        => engravingEnabled ? Math.Clamp(configured, 0, 3) : 0;

    /// <summary>
    /// Python _shop_removal_block_reason (utils.py:5306)：刷装备刻印和刻印专业模式都开时，下限 ≤ 0 或当前信用点
    /// 没超过下限就拦下商店删卡；返回空串表示允许。
    /// </summary>
    public static string ShopRemovalBlockReason(
        bool engravingEnabled,
        bool proMode,
        int creditFloor,
        Func<int> currentCredit)
    {
        ArgumentNullException.ThrowIfNull(currentCredit);
        if (!(engravingEnabled && proMode))
        {
            return string.Empty;
        }

        if (creditFloor <= 0)
        {
            return "刻印专业模式已开启，且未配置「商店删卡信用点下限」（0 表示不删卡）";
        }

        var credit = currentCredit();
        if (credit <= creditFloor)
        {
            return $"刻印专业模式下当前信用点{credit}未超过「商店删卡信用点下限」{creditFloor}";
        }

        return string.Empty;
    }

    /// <summary>Python _shop_removal_limit (utils.py:5342)：非专业模式固定 5；专业模式读配置，负数夹到 0。</summary>
    public static int ShopRemovalLimit(bool engravingEnabled, bool proMode, int configuredLimit)
        => engravingEnabled && proMode
            ? Math.Max(0, configuredLimit)
            : ChaosShopLogic.ShopRemovalLimit;

    /// <summary>Python _shop_product_cell (utils.py:5150)：以信用点图标中心推出商品格子（相对坐标 x0, y0, x1, y1）。</summary>
    public static (double Left, double Top, double Right, double Bottom) ShopProductCell(double iconX, double iconY)
        => (Math.Max(0, iconX - ShopCellLeft),
            Math.Max(0, iconY - ShopCellTop),
            Math.Min(1, iconX + ShopCellRight),
            Math.Min(1, iconY - ShopCellBottomGap));

    /// <summary>
    /// Python _detect_shop_engraving_badges 的归类部分 (utils.py:5255-5290)：每个格子按模板类型的最高分，
    /// 最高分 ≥ 0.85 算有角标（光/暗分数差 ＜ 0.05 且另一类 ≥ 0.80 时类型不确定）；0.80-0.85 记为边界区间。
    /// </summary>
    public static ChaosShopBadgeDetection ClassifyBadgeCells(
        IReadOnlyList<IReadOnlyDictionary<string, double>> bestByTypePerCell)
    {
        ArgumentNullException.ThrowIfNull(bestByTypePerCell);
        var engraved = new HashSet<int>();
        var borderline = new Dictionary<int, double>();
        var badgeTypes = new Dictionary<int, string>();
        var uncertain = new HashSet<int>();
        for (var index = 0; index < bestByTypePerCell.Count; index++)
        {
            var bestByType = bestByTypePerCell[index];
            if (bestByType is null || bestByType.Count == 0)
            {
                continue;
            }

            // Python max(best_by_type, key=...)：同分取先出现的类型。
            var bestType = bestByType.First().Key;
            foreach (var (type, value) in bestByType)
            {
                if (value > bestByType[bestType])
                {
                    bestType = type;
                }
            }

            var confidence = bestByType[bestType];
            if (confidence >= BadgeThreshold)
            {
                engraved.Add(index);
                if (bestType is LightType or DarkType)
                {
                    var otherBest = bestByType
                        .Where(pair => pair.Key is LightType or DarkType && pair.Key != bestType)
                        .Select(pair => pair.Value)
                        .DefaultIfEmpty(0d)
                        .Max();
                    if (otherBest >= BadgeBorderlineFloor && confidence - otherBest < BadgeTypeAmbiguityMargin)
                    {
                        uncertain.Add(index);
                    }
                    else
                    {
                        badgeTypes[index] = bestType;
                    }
                }
            }
            else if (confidence >= BadgeBorderlineFloor)
            {
                borderline[index] = Math.Round(confidence, 4);
            }
        }

        return new ChaosShopBadgeDetection(engraved, borderline, badgeTypes, uncertain);
    }

    /// <summary>日志用的类型名：light → 光之刻印；不认识的类型原样返回。</summary>
    public static string TypeLabel(string? type)
        => type is not null && TypeLabels.TryGetValue(type, out var label) ? label : type ?? string.Empty;
}
