using Automation.Core.Frames;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

public sealed record ChaosEquipmentCandidate(
    string OcrName,
    string Name,
    string Type,
    string Description,
    int Slot,
    IReadOnlyList<string> Priority,
    int? Rank,
    string Quality,
    double ClickX,
    double ClickY);

public sealed record ChaosEquipmentInstallDecision(bool ShouldInstall, string Reason);

/// <summary>
/// 刷存档主战员不需要的免费装备分给哪位其他主战员（<see cref="ChaosEquipmentLogic.ChooseTeammate"/>）。
/// <c>MemberIndex</c> 是安装装备页主战员行的下标（0 起，队伍顺序）；为 null 表示没人能接收，
/// <c>Reason</c> 写选这位的原因或没人能接收的原因（进日志）。
/// </summary>
public sealed record ChaosTeammateChoice(int? MemberIndex, string Reason);

/// <summary>主战员某个装备位的取色结果；RGB 只用于日志。</summary>
public readonly record struct ChaosSlotQualityReading(string? Quality, string EmptyProbeRgb, string QualityProbeRgb);

/// <summary>
/// 装备规则纯逻辑（Python utils.py 装备部分）：装备位、优先级与名称匹配、品质比较、
/// 独特装备规则（r.unique-equipment）、混沌装备不符重开（r.chaos-equipment）、主战员装备位取色（r.member-equipment）。
/// 目标主战员装备记录 = <see cref="ChaosRunState.EquipmentNames"/> / <see cref="ChaosRunState.EquipmentQualities"/>
/// （Python member_status.equipment 的 names / qualities）。
/// 优先级参数 <c>rawPriorities</c> 是三个装备位的配置原文（⚙「装备1/2/3号位优先级」）。
/// </summary>
public static class ChaosEquipmentLogic
{
    /// <summary>
    /// 颜色识别只分三档，蓝 = 普通、橙棕 = 史诗，其余颜色都归为「传说」，对应游戏里的独特装备；
    /// 词典查不到名字时用这个颜色兜底判断独特装备（Python <c>_UNIQUE_QUALITY_BY_COLOR</c>）。
    /// 注意它和词典稀有度里的「传说」不是一回事。
    /// </summary>
    public const string UniqueQualityByColor = "传说";

    /// <summary>⚙「混沌装备不符重开」（Python CHAOS_EQUIPMENT_RESTART_KEY，默认 False）。</summary>
    public const string ChaosEquipmentRestartKey = "混沌装备不符重开";

    /// <summary>
    /// ⚙「不需要的装备分给队友」（C# 新增，默认开）：获得装备页面上刷存档主战员不需要的装备分给其他主战员；
    /// 关闭时和 Python 一样直接点「提炼」。
    /// </summary>
    public const string UnneededEquipmentToTeammateKey = "不需要的装备分给队友";

    /// <summary>node_status["chaos_equipment_escape"]：打完第一层 Boss 后退出重开。</summary>
    public const string ChaosEscapeAfterFirstBoss = "after_first_boss";

    /// <summary>node_status["chaos_equipment_escape"]：立即退出重开。</summary>
    public const string ChaosEscapeNow = "now";

    /// <summary>Python _EQUIPMENT_TYPE_SLOTS：依次看「攻击力」→ 1 号位、「防御力」→ 2 号位、「生命值」→ 3 号位。</summary>
    public static IReadOnlyList<(string Type, int Slot)> TypeSlots { get; } =
    [
        ("攻击力", 0),
        ("防御力", 1),
        ("生命值", 2)
    ];

    private static readonly IReadOnlyDictionary<string, int> QualityRanks =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [""] = 0,
            ["普通"] = 1,
            ["史诗"] = 2,
            ["传说"] = 3
        };

    /// <summary>
    /// Python CHAOS_SERIES_EQUIPMENT：特殊怪物 Senectus（章鱼）掉落的 6 件独特装备，国服名 → 已知国际服名。
    /// C# 的 OCR 不做繁转简，所以每件再补上繁体字形（只用于匹配，返回时排在简体名之后）。
    /// </summary>
    private static readonly IReadOnlyList<string[]> ChaosSeries =
    [
        ["混沌之识", "混沌指控", "混沌之識"],
        ["乱世之触", "混沌触手", "亂世之觸", "混沌觸手"],
        ["怪异之壳", "异常外壳", "怪異之殼", "異常外殼"],
        ["灾难之像", "災難之像"],
        ["随机之球", "隨機之球"],
        ["错乱之骰", "错乱骰子", "錯亂之骰", "錯亂骰子"]
    ];

    // Python _EQUIPMENT_*_RGB / _EQUIPMENT_RGB_TOLERANCE
    private static readonly (int R, int G, int B) NormalRgb = (61, 76, 138);
    private static readonly (int R, int G, int B) EpicRgb = (160, 88, 69);
    private static readonly (int R, int G, int B) EmptyRgb = (15, 15, 15);
    private const int RgbTolerance = 30;

    // Python _member_equipment_qualities：以 1 号主战员等级标签中心 (1209, 347.5)/1920x1080 为锚点。
    private static readonly (double X, double Y)[] MemberQualityOffsets =
    [
        (0.130, -0.044),
        (0.201, -0.044),
        (0.270, -0.044)
    ];

    private const double LevelAnchorX = 1209d / 1920d;
    private const double LevelAnchorY = 347.5 / 1080d;

    private static readonly (double X, double Y)[] MemberEmptyProbePoints =
    [
        (0.779, 0.319),
        (0.850, 0.326),
        (0.920, 0.321)
    ];

    /// <summary>Python _equipment_slot (utils.py:2502)：取第一个被类型文字包含的类型。</summary>
    public static int? SlotFromType(
        string? typeText,
        Func<string, IReadOnlyList<string>>? gameText = null)
    {
        if (string.IsNullOrWhiteSpace(typeText))
        {
            return null;
        }

        foreach (var (type, slot) in TypeSlots)
        {
            var forms = gameText?.Invoke(type) ?? [type];
            if (forms.Any(form => form.Length > 0 && typeText.Contains(form, StringComparison.Ordinal)))
            {
                return slot;
            }
        }

        return null;
    }

    /// <summary>Python _match_equipment_name (utils.py:2822)：双向包含，取列表里最靠前命中的那一项。</summary>
    public static (string? Name, int? Rank) MatchEquipmentName(
        string? ocrName,
        IReadOnlyList<string> priority)
    {
        ArgumentNullException.ThrowIfNull(priority);
        var normalizedOcrName = ChaosEquipmentCatalog.Normalize(ocrName);
        if (normalizedOcrName.Length == 0)
        {
            return (null, null);
        }

        for (var index = 0; index < priority.Count; index++)
        {
            var configName = priority[index];
            var normalizedConfigName = ChaosEquipmentCatalog.Normalize(configName);
            if (normalizedConfigName.Length == 0)
            {
                continue;
            }

            if (normalizedOcrName.Contains(normalizedConfigName, StringComparison.Ordinal)
                || normalizedConfigName.Contains(normalizedOcrName, StringComparison.Ordinal))
            {
                return (configName, index);
            }
        }

        return (null, null);
    }

    /// <summary>Python _equipment_rank (utils.py:2845)：未命中配置时排在所有配置装备之后。</summary>
    public static int EquipmentRank(string? name, IReadOnlyList<string> priority)
        => MatchEquipmentName(name, priority).Rank ?? priority.Count;

    /// <summary>
    /// Python _should_install_equipment (utils.py:3016)：先比配置优先级排名，排名一样再比品质
    /// （空槽/未知 0 ＜ 普通 1 ＜ 史诗 2 ＜ 传说 3）。独特装备限制由 <see cref="UniqueBlockReason"/> 另外判断。
    /// </summary>
    public static ChaosEquipmentInstallDecision DecideInstall(
        string? currentName,
        string? currentQuality,
        ChaosEquipmentCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var currentRank = MatchEquipmentName(currentName, candidate.Priority).Rank;
        if (candidate.Rank is not null || currentRank is not null)
        {
            if (candidate.Rank is not null && (currentRank is null || candidate.Rank < currentRank))
            {
                return new ChaosEquipmentInstallDecision(true, "配置优先级更高");
            }

            if (currentRank is not null && (candidate.Rank is null || currentRank < candidate.Rank))
            {
                return new ChaosEquipmentInstallDecision(false, "当前装备配置优先级更高");
            }
        }

        var currentQualityRank = QualityRanks.GetValueOrDefault(currentQuality ?? string.Empty);
        var newQualityRank = QualityRanks.GetValueOrDefault(candidate.Quality ?? string.Empty);
        var higher = newQualityRank > currentQualityRank;
        var newLabel = string.IsNullOrEmpty(candidate.Quality) ? "未知" : candidate.Quality;
        var currentLabel = string.IsNullOrEmpty(currentQuality) ? "未安装" : currentQuality;
        return new ChaosEquipmentInstallDecision(
            higher,
            $"品质{newLabel}{(higher ? "高于" : "不高于")}{currentLabel}");
    }

    /// <summary>
    /// 「只有命中优先级的才给刷存档主战员」（用户 2026-12-31，开着⚙「不需要的装备分给队友」时用）：
    /// 实机 12-31 11:51~11:53 三件普通装备（命令：108号 / 突击护手 / 魔力蓝宝石）不在装备优先级里，只因为刷存档主战员那一位是空的
    /// （空槽 0 ＜ 普通 1）就被 <see cref="DecideInstall"/> 判成升级装给了他。现在候选没命中这一位的优先级时一律不给，
    /// 交给分队友 / 提炼；这一位的优先级留空（= 不限装备名）时照旧按品质比较。
    /// </summary>
    public static ChaosEquipmentInstallDecision RequirePriorityMatch(
        ChaosEquipmentInstallDecision decision,
        ChaosEquipmentCandidate candidate,
        IReadOnlyList<string> rawSlotPriority)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(rawSlotPriority);
        // 按配置原文判断是否命中（生效优先级会因独特装备限制去掉一些名字，那些交给独特装备规则说明原因）。
        if (!decision.ShouldInstall
            || rawSlotPriority.All(string.IsNullOrWhiteSpace)
            || MatchEquipmentName(candidate.OcrName, rawSlotPriority).Rank is not null
            || MatchEquipmentName(candidate.Name, rawSlotPriority).Rank is not null)
        {
            return decision;
        }

        return new ChaosEquipmentInstallDecision(
            false,
            $"不在装备{candidate.Slot + 1}号位优先级里（只有命中优先级的才给刷存档主战员）");
    }

    /// <summary>Python _raw_equipment_priority (utils.py:2703)：某个装备位的配置原文；越界或缺失为空列表。</summary>
    public static IReadOnlyList<string> RawPriority(
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        int slot)
    {
        ArgumentNullException.ThrowIfNull(rawPriorities);
        return slot >= 0 && slot < rawPriorities.Count && rawPriorities[slot] is { } priority
            ? priority
            : [];
    }

    /// <summary>
    /// Python _is_unique_equipment (utils.py:2729)：先查词典稀有度；词典查不到（或名字为空）时，
    /// 颜色品质是「传说」才算独特（没传颜色时一律不是）。
    /// </summary>
    public static bool IsUniqueEquipment(
        string? name,
        string? quality,
        ChaosEquipmentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!string.IsNullOrEmpty(name) && catalog.IsUniqueByRarity(name) is { } byRarity)
        {
            return byRarity;
        }

        return string.Equals(quality, UniqueQualityByColor, StringComparison.Ordinal);
    }

    /// <summary>
    /// Python _candidate_is_unique (utils.py:2737)：依次用 OCR 原名、匹配到的配置名查词典；
    /// 都查不到时，<paramref name="useColor"/> 为真才看候选颜色是不是「传说」（二选一的选择装备界面不看颜色）。
    /// </summary>
    public static bool CandidateIsUnique(
        ChaosEquipmentCandidate candidate,
        ChaosEquipmentCatalog catalog,
        bool useColor = true)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(catalog);
        foreach (var name in new[] { candidate.OcrName, candidate.Name })
        {
            if (!string.IsNullOrEmpty(name) && catalog.IsUniqueByRarity(name) is { } byRarity)
            {
                return byRarity;
            }
        }

        return useColor && string.Equals(candidate.Quality, UniqueQualityByColor, StringComparison.Ordinal);
    }

    /// <summary>
    /// Python _held_unique_slots (utils.py:2750)：目标主战员装着独特装备的装备位（从小到大）。
    /// 记录的名字查词典；名字没记录或查不到时看记录的颜色。
    /// </summary>
    public static IReadOnlyList<int> HeldUniqueSlots(
        IReadOnlyList<string> names,
        IReadOnlyList<string> qualities,
        ChaosEquipmentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(qualities);
        return Enumerable.Range(0, 3)
            .Where(slot => IsUniqueEquipment(At(names, slot), At(qualities, slot), catalog))
            .ToArray();
    }

    /// <summary>Python _configured_unique_names (utils.py:2770)：三个装备位配置里的独特装备名（只查词典，按配置顺序）。</summary>
    public static IReadOnlyList<string> ConfiguredUniqueNames(
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        ChaosEquipmentCatalog catalog)
        => Enumerable.Range(0, 3)
            .SelectMany(slot => RawPriority(rawPriorities, slot))
            .Where(name => !string.IsNullOrEmpty(name) && IsUniqueEquipment(name, null, catalog))
            .ToArray();

    /// <summary>
    /// Python _equipment_priority (utils.py:2709)：某个装备位实际生效的优先级。
    /// 目标主战员在别的装备位已经装着独特装备时，去掉列表里的独特装备（只查词典，查不到的保留），后面的顺位补上。
    /// 保持 Python 行为：记录里 2 个以上的位都算独特时，每个位（包括装着独特装备的位本身）都会被过滤。
    /// </summary>
    public static IReadOnlyList<string> EffectivePriority(
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        int slot,
        IReadOnlyList<string> names,
        IReadOnlyList<string> qualities,
        ChaosEquipmentCatalog catalog)
    {
        var priority = RawPriority(rawPriorities, slot);
        if (priority.Count == 0)
        {
            return priority;
        }

        var held = HeldUniqueSlots(names, qualities, catalog);
        if (held.Count == 0 || (held.Count == 1 && held[0] == slot))
        {
            return priority;
        }

        return priority.Where(name => !IsUniqueEquipment(name, null, catalog)).ToArray();
    }

    /// <summary>
    /// Python _unique_equipment_block_reason (utils.py:2780)：这件装备不能装给目标主战员的原因；可以装时返回空串。
    /// 1. 别的装备位已经装着独特装备时不能再装第二件（同一位替换独特装备不算第二件）；
    /// 2. 配置里写了独特装备时，没配置（排名为 null）的独特装备不占这个名额。
    /// </summary>
    public static string UniqueBlockReason(
        IReadOnlyList<string> names,
        IReadOnlyList<string> qualities,
        int slot,
        bool isUnique,
        int? rank,
        string name,
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        ChaosEquipmentCatalog catalog)
    {
        if (!isUnique)
        {
            return string.Empty;
        }

        foreach (var heldSlot in HeldUniqueSlots(names, qualities, catalog))
        {
            if (heldSlot == slot)
            {
                continue;
            }

            var heldName = At(names, heldSlot);
            if (heldName.Length == 0)
            {
                heldName = "未记录名称";
            }

            return $"{heldSlot + 1}号位已装备独特装备「{heldName}」，1/2/3号位一共只能装备一件独特装备";
        }

        if (rank is null)
        {
            var configured = ConfiguredUniqueNames(rawPriorities, catalog);
            if (configured.Count > 0)
            {
                return $"独特装备「{name}」不在装备优先级中，独特装备名额留给配置的「{string.Join("、", configured)}」";
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Python _shop_unique_block_reason (utils.py:2690)：德朗商店货架上的独特装备是否注定装不上目标主战员。
    /// 只按词典判断：词典稀有度不是「独特」、或词典定不了装备位时不拦（返回空串）；
    /// 否则用该位的生效优先级求排名，再按 <see cref="UniqueBlockReason"/> 判断。供商店处理器调用。
    /// </summary>
    public static string ShopUniqueBlockReason(
        IReadOnlyList<string> names,
        IReadOnlyList<string> qualities,
        string? itemName,
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        ChaosEquipmentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (catalog.IsUniqueByRarity(itemName) != true || catalog.FindSlot(itemName) is not int slot)
        {
            return string.Empty;
        }

        var (_, rank) = MatchEquipmentName(
            itemName,
            EffectivePriority(rawPriorities, slot, names, qualities, catalog));
        return UniqueBlockReason(names, qualities, slot, true, rank, itemName!, rawPriorities, catalog);
    }

    /// <summary>
    /// Python _current_equipment_for_slot (utils.py:2940)：某个位记录的装备名和它在生效优先级里的排名；
    /// 没记录装备时返回（空, 生效优先级长度）。
    /// </summary>
    public static (string Name, int Rank) CurrentEquipmentForSlot(
        IReadOnlyList<string> names,
        IReadOnlyList<string> qualities,
        int slot,
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        ChaosEquipmentCatalog catalog)
    {
        var priority = EffectivePriority(rawPriorities, slot, names, qualities, catalog);
        var name = At(names, slot);
        return name.Length == 0
            ? (string.Empty, priority.Count)
            : (name, EquipmentRank(name, priority));
    }

    /// <summary>
    /// Python _chaos_series_names (utils.py:2534)：命中混沌系列时返回这件的全部名称（国服名在第一个）；否则 null。
    /// 完全一致，或名字至少 3 个字且两者互相包含才算命中。
    /// </summary>
    public static IReadOnlyList<string>? ChaosSeriesNames(string? name)
    {
        var normalized = ChaosEquipmentCatalog.Normalize(name);
        if (normalized.Length == 0)
        {
            return null;
        }

        foreach (var names in ChaosSeries)
        {
            foreach (var known in names)
            {
                var normalizedKnown = ChaosEquipmentCatalog.Normalize(known);
                if (string.Equals(normalized, normalizedKnown, StringComparison.Ordinal)
                    || (normalized.Length >= 3
                        && (normalizedKnown.Contains(normalized, StringComparison.Ordinal)
                            || normalized.Contains(normalizedKnown, StringComparison.Ordinal))))
                {
                    return names;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Python _check_chaos_equipment_drop (utils.py:2551)：混沌装备不符重开。只在获得装备页面（非购买的安装装备界面）调用。
    /// 刷到混沌系列装备、它又不是装备优先级里配置的那件时，在 <see cref="ChaosRunState.ChaosEquipmentEscape"/> 记下退出时机：
    /// 还没打完第一层 Boss 记 after_first_boss，之后记 now。不重开的几种情况本层只写一次日志。
    /// </summary>
    public static void CheckChaosEquipmentDrop(
        ChaosRunState state,
        bool enabled,
        string name,
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        ChaosEquipmentCatalog catalog,
        Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(log);
        if (!enabled)
        {
            return;
        }

        var names = ChaosSeriesNames(name);
        if (names is null)
        {
            return;
        }

        if (state.ChaosEquipmentEscape.Length > 0)
        {
            return;
        }

        var firstSeen = !state.ChaosEquipmentSeen.Contains(names[0], StringComparer.Ordinal);
        if (firstSeen)
        {
            state.ChaosEquipmentSeen.Add(names[0]);
        }

        void LogOnce(string message)
        {
            if (firstSeen)
            {
                log($"混沌装备不符重开: 刷到混沌系列装备「{name}」，{message}");
            }
        }

        var configured = Enumerable.Range(0, 3)
            .SelectMany(slot => RawPriority(rawPriorities, slot))
            .Where(entry => !string.IsNullOrEmpty(entry) && ChaosSeriesNames(entry) is not null)
            .ToArray();
        if (configured.Length == 0)
        {
            LogOnce("装备优先级里没有配置混沌系列装备，不触发重开");
            return;
        }

        if (names.Any(known => MatchEquipmentName(known, configured).Rank is not null))
        {
            LogOnce("是配置中想要的装备，不重开");
            return;
        }

        foreach (var slot in HeldUniqueSlots(state.EquipmentNames, state.EquipmentQualities, catalog))
        {
            var heldName = At(state.EquipmentNames, slot);
            if (heldName.Length > 0
                && MatchEquipmentName(heldName, RawPriority(rawPriorities, slot)).Rank is not null)
            {
                LogOnce($"目标主战员{slot + 1}号位已装备配置的独特装备「{heldName}」，不重开");
                return;
            }
        }

        var timing = state.PassFinalBossCount <= 0 ? ChaosEscapeAfterFirstBoss : ChaosEscapeNow;
        state.ChaosEquipmentEscape = timing;
        log(
            $"混沌装备不符重开: 刷到混沌系列装备「{name}」，不在想要的「{string.Join("、", configured)}」中，"
            + (timing == ChaosEscapeAfterFirstBoss ? "打完第一层Boss后退出重开" : "立即退出重开"));
    }

    /// <summary>
    /// Python _chaos_equipment_escape_due (utils.py:2607)：本局没逃脱过，且记为 now，
    /// 或记为 after_first_boss 且已打完第一层 Boss。
    /// </summary>
    public static bool ChaosEquipmentEscapeDue(ChaosRunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.IsEscaped)
        {
            return false;
        }

        return string.Equals(state.ChaosEquipmentEscape, ChaosEscapeNow, StringComparison.Ordinal)
               || (string.Equals(state.ChaosEquipmentEscape, ChaosEscapeAfterFirstBoss, StringComparison.Ordinal)
                   && state.PassFinalBossCount >= 1);
    }

    /// <summary>
    /// 某个主战员 3 个装备位的检测点（相对坐标）：空槽检测点、品质检测点。
    /// 以他等级标签中心为基准平移（Python _member_equipment_qualities，utils.py:2983）。
    /// </summary>
    public static IReadOnlyList<(double EmptyX, double EmptyY, double QualityX, double QualityY)> MemberSlotProbePoints(
        double levelCenterX,
        double levelCenterY)
        => Enumerable.Range(0, 3)
            .Select(slot => (
                levelCenterX + (MemberEmptyProbePoints[slot].X - LevelAnchorX),
                levelCenterY + (MemberEmptyProbePoints[slot].Y - LevelAnchorY),
                levelCenterX + MemberQualityOffsets[slot].X,
                levelCenterY + MemberQualityOffsets[slot].Y))
            .ToArray();

    /// <summary>
    /// Python _member_equipment_qualities (utils.py:2983)：按颜色读某个主战员 3 个装备位的品质。
    /// 空槽检测点接近 (15, 15, 15) 就是空槽（空串），否则按品质检测点识别（识别空槽）。截图为空时每一位都是 null。
    /// </summary>
    public static IReadOnlyList<ChaosSlotQualityReading> MemberEquipmentQualities(
        BgraFrame frame,
        double levelCenterX,
        double levelCenterY)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var readings = new List<ChaosSlotQualityReading>(3);
        foreach (var (emptyX, emptyY, qualityX, qualityY) in MemberSlotProbePoints(levelCenterX, levelCenterY))
        {
            var emptyRgb = PixelRgb(frame, emptyX, emptyY);
            if (emptyRgb is null)
            {
                readings.Add(new ChaosSlotQualityReading(null, "None", "None"));
                continue;
            }

            if (IsClose(emptyRgb.Value, EmptyRgb))
            {
                readings.Add(new ChaosSlotQualityReading(string.Empty, FormatRgb(emptyRgb), FormatRgb(emptyRgb)));
                continue;
            }

            var qualityRgb = PixelRgb(frame, qualityX, qualityY);
            readings.Add(new ChaosSlotQualityReading(
                ClassifyQuality(qualityRgb, allowEmpty: true),
                FormatRgb(emptyRgb),
                FormatRgb(qualityRgb)));
        }

        return readings;
    }

    /// <summary>
    /// Python _member_has_unique_in_other_slot (utils.py:2508)：除 <paramref name="slot"/> 以外的两位里有一位颜色是「传说」。
    /// </summary>
    public static bool HasUniqueInOtherSlot(IReadOnlyList<string?> qualities, int slot)
    {
        ArgumentNullException.ThrowIfNull(qualities);
        return qualities
            .Select((quality, index) => (quality, index))
            .Any(item => item.index != slot
                         && string.Equals(item.quality, UniqueQualityByColor, StringComparison.Ordinal));
    }

    /// <summary>
    /// 有意差异（实机 2026-12-28，用户 2026-12-29 要求）：Python 把刷存档主战员不需要的免费装备直接提炼；
    /// C# 默认分给其他主战员。规则：
    /// <list type="number">
    /// <item>候选 = 安装装备页认出的主战员行里除刷存档主战员（<paramref name="targetIndex"/>）以外的，按队伍顺序（从上到下）；</item>
    /// <item>去掉本件装备已经分配失败过的（<paramref name="rejectedMembers"/>：选中后确认按钮仍为灰色、或确认后没离开本页）；</item>
    /// <item>独特装备：去掉其他装备位已经是独特装备（颜色「传说」）的人（与 <see cref="HasUniqueInOtherSlot"/> 相同）；</item>
    /// <item>剩下的人里该装备位为空（取色为空串）的优先，取队伍顺序第一个；都不空就取队伍顺序第一个。取色读不到（null）不算空。</item>
    /// </list>
    /// 一个都不剩返回 <c>MemberIndex = null</c>，调用方退回「提炼」。
    /// </summary>
    /// <param name="memberQualities">每一行主战员 3 个装备位的实时取色（<see cref="MemberEquipmentQualities"/> 的 Quality），按队伍顺序。</param>
    public static ChaosTeammateChoice ChooseTeammate(
        IReadOnlyList<IReadOnlyList<string?>> memberQualities,
        int targetIndex,
        int slot,
        bool candidateUnique,
        IReadOnlyCollection<int> rejectedMembers)
    {
        ArgumentNullException.ThrowIfNull(memberQualities);
        ArgumentNullException.ThrowIfNull(rejectedMembers);
        var slotLabel = (slot + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var others = Enumerable.Range(0, memberQualities.Count)
            .Where(index => index != targetIndex)
            .ToArray();
        if (others.Length == 0)
        {
            return new(null, "没有认出其他主战员那一行");
        }

        var receivable = others.Where(index => !rejectedMembers.Contains(index)).ToArray();
        if (receivable.Length == 0)
        {
            return new(
                null,
                $"其他主战员（第{string.Join("、", others.Select(index => index + 1))}号）选中后都没能完成接收（确认按钮仍为灰色或确认后未离开本页）");
        }

        if (candidateUnique)
        {
            var free = receivable
                .Where(index => !HasUniqueInOtherSlot(memberQualities[index], slot))
                .ToArray();
            if (free.Length == 0)
            {
                return new(null, "独特装备限制：其他主战员的其他装备位都已是独特装备");
            }

            receivable = free;
        }

        foreach (var index in receivable)
        {
            var qualities = memberQualities[index];
            if (slot < qualities.Count && qualities[slot] is { Length: 0 })
            {
                return new(index, $"第{index + 1}号主战员的{slotLabel}号位为空");
            }
        }

        return new(receivable[0], $"其他主战员的{slotLabel}号位都不空，按队伍顺序选第{receivable[0] + 1}号");
    }

    /// <summary>
    /// Python _equipment_quality_at (utils.py:2968)：按一个点的颜色识别品质；<paramref name="allowEmpty"/> 时可识别空槽（空串）。
    /// 截图为空时返回空串。
    /// </summary>
    public static string QualityAt(BgraFrame frame, double relativeX, double relativeY, bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return ClassifyQuality(PixelRgb(frame, relativeX, relativeY), allowEmpty) ?? string.Empty;
    }

    /// <summary>Python _pixel_rgb (utils.py:2950)：四舍五入（银行家舍入，与 Python round 一致）并限制在画面内。</summary>
    public static (int R, int G, int B)? PixelRgb(BgraFrame frame, double relativeX, double relativeY)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        var x = Math.Clamp((int)Math.Round(relativeX * frame.Width), 0, frame.Width - 1);
        var y = Math.Clamp((int)Math.Round(relativeY * frame.Height), 0, frame.Height - 1);
        var offset = (y * frame.Stride) + (x * 4);
        return (frame.Pixels[offset + 2], frame.Pixels[offset + 1], frame.Pixels[offset]);
    }

    private static string? ClassifyQuality((int R, int G, int B)? rgb, bool allowEmpty)
    {
        if (rgb is not { } color)
        {
            return null;
        }

        if (allowEmpty && IsClose(color, EmptyRgb))
        {
            return string.Empty;
        }

        if (IsClose(color, NormalRgb))
        {
            return "普通";
        }

        if (IsClose(color, EpicRgb))
        {
            return "史诗";
        }

        return UniqueQualityByColor;
    }

    private static bool IsClose((int R, int G, int B) rgb, (int R, int G, int B) target)
        => Math.Abs(rgb.R - target.R) <= RgbTolerance
           && Math.Abs(rgb.G - target.G) <= RgbTolerance
           && Math.Abs(rgb.B - target.B) <= RgbTolerance;

    private static string FormatRgb((int R, int G, int B)? rgb)
        => rgb is { } color ? $"({color.R}, {color.G}, {color.B})" : "None";

    private static string At(IReadOnlyList<string> values, int index)
        => index >= 0 && index < values.Count ? values[index] ?? string.Empty : string.Empty;
}
