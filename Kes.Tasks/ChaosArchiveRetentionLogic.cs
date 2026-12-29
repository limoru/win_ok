namespace Kes.Tasks;

/// <summary>⚙「存档保留条件」三选一。</summary>
public enum ChaosArchiveRetentionMode
{
    /// <summary>按存档价值（TB）：价值不高于⚙「保留大于多少TB的存档」的删除（原有行为）。</summary>
    ArchiveValue,

    /// <summary>刷存档主战员 1/2/3 号位装备全部达标才保留它的存档；其余两个存档删除。</summary>
    Equipment,

    /// <summary>刷存档主战员的闪光全部命中⚙「闪光优先级」才保留它的存档；其余两个存档删除。</summary>
    Cards
}

/// <summary>
/// 一次闪光选择的记录（闪光效果页点下去的那张卡）。<see cref="MatchedPriority"/> 是命中的⚙「闪光优先级」项，
/// 没命中为 null；<see cref="Source"/> 为 priority / random / target（游戏里带 target 标记的卡）。
/// </summary>
public sealed record ChaosFlashRecord(
    string CardName,
    string Description,
    string? MatchedPriority,
    string Source)
{
    public const string PrioritySource = "priority";
    public const string RandomSource = "random";
    public const string TargetSource = "target";

    /// <summary>命中闪光优先级，或是游戏里标了 target 的卡（玩家自己在游戏里定的目标闪光）。</summary>
    public bool IsWanted => MatchedPriority is not null || string.Equals(Source, TargetSource, StringComparison.Ordinal);
}

/// <summary>
/// 判断存档去留用的单局记录：刷存档主战员三个装备位、本局每张卡最后一次闪光、刷存档主战员的队伍位次。
/// <see cref="ObservedFromStart"/> = 程序从这一局开头就在运行（之前见过一次单局重置），
/// 否则装备和闪光记录可能不全，不能据此删存档。
/// <see cref="TargetMemberPosition"/> = 队伍位次 0..2；没观测到或前后不一致（<see cref="TargetMemberPositionConflict"/>）时为 null。
/// </summary>
public sealed record ChaosArchiveEvidence(
    bool ObservedFromStart,
    IReadOnlyList<string> EquipmentNames,
    IReadOnlyList<string> EquipmentDescriptions,
    IReadOnlyList<string> EquipmentQualities,
    IReadOnlyList<ChaosFlashRecord> Flashes,
    int? TargetMemberPosition = null,
    bool TargetMemberPositionConflict = false);

public sealed record ChaosArchiveVerdict(bool Satisfied, string Summary, IReadOnlyList<string> Problems);

/// <summary>「存储数据收集完成」页面上一个存档（按垃圾桶分列）的识别证据。</summary>
public sealed record ChaosArchiveColumnEvidence(bool NameMatched, double? AvatarScore);

/// <summary>⚙「存档保留条件」的纯逻辑（可单元测试）。页面识别与点击在 ChaosModeTask.ArchiveRetention.cs。</summary>
public static class ChaosArchiveRetentionLogic
{
    public const string ModeKey = "存档保留条件";
    public const string ArchiveValueChoice = "存档价值（TB）";
    public const string EquipmentChoice = "装备满足";
    public const string CardsChoice = "卡牌满足";

    public static IReadOnlyList<string> Choices { get; } = [ArchiveValueChoice, EquipmentChoice, CardsChoice];

    /// <summary>只靠头像认出刷存档主战员时，最高相似度至少要这么高。</summary>
    public const double AvatarOnlyMinimumScore = 0.7;

    /// <summary>头像相似度：第一名要比第二名高出这么多才算唯一。</summary>
    public const double AvatarMinimumMargin = 0.1;

    /// <summary>头像相似度低于这个值视为没认出（不参与和名字的冲突判断）。</summary>
    public const double AvatarConsideredScore = 0.6;

    public static ChaosArchiveRetentionMode ParseMode(string? value)
        => (value ?? string.Empty).Trim() switch
        {
            EquipmentChoice => ChaosArchiveRetentionMode.Equipment,
            CardsChoice => ChaosArchiveRetentionMode.Cards,
            _ => ChaosArchiveRetentionMode.ArchiveValue
        };

    /// <summary>
    /// 装备模式：1/2/3 号位都装着各自⚙「装备N号位优先级」里的装备（名字双向包含，同刻印专业模式
    /// <see cref="ChaosEngravingLogic.MatchesTargetName"/>）；列表留空的位不限装备名。
    /// ⚙「刷装备刻印」开启时（engravingKeywords 不为 null）改用刻印专业模式的达标判断
    /// <see cref="ChaosEngravingLogic.IsSlotCompleted"/>：每一位还要命中任意一项目标刻印。
    /// </summary>
    public static ChaosArchiveVerdict EvaluateEquipment(
        IReadOnlyList<(string Name, string Description)> slots,
        IReadOnlyList<IReadOnlyList<string>> targetNamesPerSlot,
        IReadOnlyList<string?>? engravingKeywords)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(targetNamesPerSlot);
        var missing = new List<string>();
        for (var slot = 0; slot < 3; slot++)
        {
            var (name, description) = slot < slots.Count ? slots[slot] : (string.Empty, string.Empty);
            IReadOnlyList<string?> targets = slot < targetNamesPerSlot.Count ? targetNamesPerSlot[slot] : [];
            var nameOk = ChaosEngravingLogic.SlotAllowsAnyName(targets)
                         || ChaosEngravingLogic.MatchesTargetName(name, targets);
            if (!nameOk)
            {
                var targetText = string.Join("、", targets.Select(target => (target ?? string.Empty).Trim()).Where(target => target.Length > 0));
                missing.Add($"{slot + 1}号位装备「{(string.IsNullOrWhiteSpace(name) ? "空" : name.Trim())}」不在装备{slot + 1}号位优先级（{targetText}）里");
                continue;
            }

            if (engravingKeywords is not null
                && !ChaosEngravingLogic.IsSlotCompleted(name, description, targets, engravingKeywords))
            {
                missing.Add($"{slot + 1}号位「{(string.IsNullOrWhiteSpace(name) ? "空" : name.Trim())}」没有命中任何目标刻印");
            }
        }

        var completed = missing.Count == 0;
        var equipped = string.Join(
            "、",
            Enumerable.Range(0, 3).Select(slot =>
            {
                var name = slot < slots.Count ? slots[slot].Name : string.Empty;
                return $"{slot + 1}号位「{(string.IsNullOrWhiteSpace(name) ? "空" : name.Trim())}」";
            }));
        return completed
            ? new ChaosArchiveVerdict(true, $"装备全部达标（{equipped}）", [])
            : new ChaosArchiveVerdict(false, $"装备未达标（{equipped}）", missing);
    }

    /// <summary>
    /// 卡牌模式：本局记录到的闪光（每张卡取最后一次）里，卡名属于⚙「闪光卡牌列表」的
    /// （列表为空时算全部）每一次都命中⚙「闪光优先级」中至少一项（或是游戏 target 卡）才算满足；
    /// 不要求闪光优先级每一项都出现。一次也没记录到时不满足。
    /// </summary>
    public static ChaosArchiveVerdict EvaluateCards(
        IReadOnlyList<ChaosFlashRecord> flashes,
        IReadOnlyList<string> flashCardList)
    {
        ArgumentNullException.ThrowIfNull(flashes);
        ArgumentNullException.ThrowIfNull(flashCardList);
        var configured = flashCardList
            .Select(Normalize)
            .Where(name => name.Length > 0)
            .ToArray();
        var inScope = flashes
            .Where(flash => configured.Length == 0
                            || configured.Any(name => Normalize(flash.CardName).Contains(name, StringComparison.Ordinal)))
            .ToArray();
        if (inScope.Length == 0)
        {
            return new ChaosArchiveVerdict(
                false,
                configured.Length == 0
                    ? "本局没有记录到任何闪光"
                    : "本局没有记录到「闪光卡牌列表」里的卡牌闪光",
                ["没有闪光记录"]);
        }

        var problems = inScope
            .Where(flash => !flash.IsWanted)
            .Select(flash => $"「{flash.CardName}」的闪光「{Shorten(flash.Description)}」没有命中闪光优先级")
            .ToArray();
        var described = string.Join(
            "、",
            inScope.Select(flash => flash.IsWanted
                ? $"{flash.CardName}✓{(flash.MatchedPriority is { } matched ? $"（{matched}）" : "（target）")}"
                : $"{flash.CardName}✗"));
        return problems.Length == 0
            ? new ChaosArchiveVerdict(true, $"闪光全部命中（{described}）", [])
            : new ChaosArchiveVerdict(false, $"闪光未全部命中（{described}）", problems);
    }

    /// <summary>
    /// 认出哪一列是刷存档主战员的存档。名字命中唯一一列时用它（头像明确指向别的列则判冲突）；
    /// 名字没命中时，头像最高分 ≥ <see cref="AvatarOnlyMinimumScore"/> 且领先第二名 ≥ <see cref="AvatarMinimumMargin"/> 才用。
    /// 认不出或有歧义返回 null（调用方保留全部存档）。
    /// </summary>
    public static int? IdentifyTargetColumn(IReadOnlyList<ChaosArchiveColumnEvidence> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            return null;
        }

        var avatarBest = BestAvatarColumn(columns);
        var nameColumns = Enumerable.Range(0, columns.Count).Where(index => columns[index].NameMatched).ToArray();
        if (nameColumns.Length > 1)
        {
            return null;
        }

        if (nameColumns.Length == 1)
        {
            var nameColumn = nameColumns[0];
            return avatarBest is { } avatar && avatar != nameColumn ? null : nameColumn;
        }

        if (avatarBest is not { } best)
        {
            return null;
        }

        return columns[best].AvatarScore >= AvatarOnlyMinimumScore ? best : null;
    }

    /// <summary>头像相似度唯一领先（≥ <see cref="AvatarConsideredScore"/>，领先第二名 ≥ margin）的列。</summary>
    private static int? BestAvatarColumn(IReadOnlyList<ChaosArchiveColumnEvidence> columns)
    {
        var ranked = Enumerable.Range(0, columns.Count)
            .Where(index => columns[index].AvatarScore is >= AvatarConsideredScore)
            .OrderByDescending(index => columns[index].AvatarScore)
            .ToArray();
        if (ranked.Length == 0)
        {
            return null;
        }

        var bestScore = columns[ranked[0]].AvatarScore!.Value;
        var secondScore = Enumerable.Range(0, columns.Count)
            .Where(index => index != ranked[0])
            .Select(index => columns[index].AvatarScore ?? 0)
            .DefaultIfEmpty(0)
            .Max();
        return bestScore - secondScore >= AvatarMinimumMargin ? ranked[0] : null;
    }

    /// <summary>OCR 文字是否包含刷存档主战员名字（去空白、名字至少 2 个字）。</summary>
    public static bool TextContainsName(string text, string targetName)
    {
        var name = Normalize(targetName);
        return name.Length >= 2 && Normalize(text).Contains(name, StringComparison.Ordinal);
    }

    private static string Normalize(string? value)
        => string.Concat((value ?? string.Empty).Where(character => !char.IsWhiteSpace(character)));

    private static string Shorten(string value)
    {
        var text = Normalize(value);
        return text.Length <= 30 ? text : text[..30] + "…";
    }
}
