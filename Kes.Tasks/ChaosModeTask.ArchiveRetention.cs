using Automation.Core.Targeting;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// ⚙「存档保留条件」（存档价值（TB）/ 装备满足 / 卡牌满足，三选一）。
/// 「存储数据收集完成」页面有三个存档，是本局三个主战员各一个，从左到右和队伍顺序一致：
/// <list type="bullet">
/// <item>存档价值（TB）：原有行为，见 <see cref="HandleDataCollectedAsync"/>。</item>
/// <item>装备满足 / 卡牌满足：刷存档主战员这一局达标时只保留它的存档、删掉另外两个；
///   不达标时三个都删。达标但认不出哪一个是刷存档主战员的存档、或者程序不是从这一局开头就在运行
///   （装备/闪光记录可能不全）时，三个都保留，不删任何存档。</item>
/// </list>
/// 认刷存档主战员的存档按固定列号：每个垃圾桶属于哪一列由它命中的特征决定（deletecards = 第 1 列、
/// deletecards2 = 第 2 列、deletecards3 = 第 3 列，每个特征只在自己那一列的模板位置附近找，
/// 见 <see cref="DeleteArchiveFeatures"/>），删除存档后其余存档不会左移（用户 2026-12-29 确认）。
/// 优先用本局记下的队伍位次（<see cref="ChaosRunState.TargetMemberPosition"/>，安装装备页 / 卡牌分配页头像匹配时记下）：
/// 刷存档主战员的存档 = 第 位次+1 列，删除时跳过这一列，其余列读得到价值的逐个删；这一列某一帧没认出垃圾桶
/// 不影响删除其他列，只在存档记录里写明。位次未知时才用名字 / 头像（这一页没有名字，全身立绘也很难和小头像模板匹配上）。
/// 名字 / 头像明确指向另一列时三个都保留。本页定下保留列之后不再重新认列。
/// 有意差异（实机 2026-12-28）：Python 只有按价值删除；「装备满足 / 卡牌满足」是 C# 新增，
/// 实机上名字 / 头像整晚都认不出存档，所以改成按队伍位次认列。
/// 删除都要读得到存档价值（确认那里确实有存档），点垃圾桶后的二次确认仍由通用确认按钮处理。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>
    /// 三个存档列的范围（相对坐标）：以垃圾桶中心为右下角，向左约一列宽（三列垃圾桶间距约 0.318）。
    /// </summary>
    private const double ArchiveColumnLeftOffset = 0.31;
    private const double ArchiveColumnRightOffset = 0.02;
    private const double ArchiveColumnTop = 0.10;
    private const double ArchiveColumnBottomOffset = 0.06;

    private const string ArchiveTargetByPosition = "队伍位次";
    private const string ArchiveTargetByNameOrAvatar = "名字/头像";

    private static ChaosArchiveRetentionMode ArchiveRetentionMode(ChaosModePage page)
        => ChaosArchiveRetentionLogic.ParseMode(
            page.Context.GetTaskConfig(ChaosArchiveRetentionLogic.ModeKey, ChaosArchiveRetentionLogic.ArchiveValueChoice));

    private static string ArchiveModeText(ChaosArchiveRetentionMode mode)
        => mode switch
        {
            ChaosArchiveRetentionMode.Equipment => ChaosArchiveRetentionLogic.EquipmentChoice,
            ChaosArchiveRetentionMode.Cards => ChaosArchiveRetentionLogic.CardsChoice,
            _ => ChaosArchiveRetentionLogic.ArchiveValueChoice
        };

    /// <summary>闪光效果页点下一张卡后记一笔（点击被新鲜度检查拦下时不记）。</summary>
    private static void RecordFlashChoice(
        ChaosModePage page,
        ChaosCardInfo? card,
        IReadOnlyList<string> flashPriority,
        string? source)
    {
        if (card is null || page.State.LastClickBlocked || string.IsNullOrWhiteSpace(card.Name))
        {
            return;
        }

        var matched = flashPriority
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .FirstOrDefault(keyword => ChaosCardRecognition.MatchesFlashPriority(card, keyword))
            ?.Trim();
        var resolvedSource = source
                             ?? (matched is not null ? ChaosFlashRecord.PrioritySource : ChaosFlashRecord.RandomSource);
        var record = new ChaosFlashRecord(card.Name.Trim(), card.Description ?? string.Empty, matched, resolvedSource);
        page.State.RecordFlash(record);
        page.Context.LogDebug(
            $"[存档保留] 记录闪光：「{record.CardName}」{(matched is not null ? $"命中闪光优先级「{matched}」" : record.IsWanted ? "target 卡" : "未命中闪光优先级")}，来源 {record.Source}");
    }

    /// <summary>
    /// <see cref="FindTargetMemberIndex"/> 头像匹配成功后调用：当页认出 3 个主战员标签时，记下刷存档主战员的
    /// 队伍位次（0..2）。前后两次不一致时本局按位次未知处理并记 warning（只记一次）。
    /// </summary>
    private static void RecordTargetMemberPosition(ChaosModePage page, int position, int memberCount)
    {
        if (memberCount != 3)
        {
            return;
        }

        var previous = page.State.FirstObservedTargetMemberPosition;
        switch (page.State.ObserveTargetMemberPosition(position))
        {
            case ChaosTargetPositionObservation.Recorded:
                page.Context.LogDebug($"[存档保留] 记录刷存档主战员的队伍位次：第{position + 1}号");
                break;
            case ChaosTargetPositionObservation.Conflict:
                page.Context.LogInfo(
                    $"刷存档主战员的队伍位次前后不一致（之前第{previous + 1}号，这次第{position + 1}号），本局按位次未知处理，存档页改用名字/头像认存档",
                    "warning");
                break;
        }
    }

    private static ChaosCardInfo? NearestCard(IReadOnlyList<ChaosCardInfo> cards, RelativePoint point)
        => cards
            .OrderBy(card => Math.Pow(card.X - point.X, 2) + Math.Pow(card.Y - point.Y, 2))
            .FirstOrDefault();

    /// <summary>
    /// 页面上找到的一个存档：固定列号 <see cref="Column"/>（0–2，= 命中的垃圾桶特征在
    /// <see cref="DeleteArchiveFeatures"/> 里的下标）、垃圾桶中心与读到的存档价值。
    /// </summary>
    private readonly record struct ArchiveSlot(int Column, string FeatureName, double CenterX, double CenterY, int? Value);

    /// <summary>每一列在自己那一列的模板位置附近找垃圾桶（取相似度最高的一个），按列号排列；没认出的列不在结果里。</summary>
    private static List<ArchiveSlot> FindArchiveSlots(ChaosModePage page)
    {
        var slots = new List<ArchiveSlot>();
        for (var column = 0; column < DeleteArchiveFeatures.Length; column++)
        {
            var (featureName, region) = DeleteArchiveFeatures[column];
            var feature = FindFeatures(page, featureName, region)
                .OrderByDescending(found => found.Confidence)
                .FirstOrDefault();
            if (feature is null)
            {
                continue;
            }

            var centerX = feature.CenterX(page.Frame.Width);
            var centerY = feature.CenterY(page.Frame.Height);
            slots.Add(new ArchiveSlot(column, featureName, centerX, centerY, ReadArchiveValue(page, centerX, centerY)));
        }

        return slots;
    }

    private static RelativeRegion ArchiveColumnRegion(ArchiveSlot slot)
        => new(
            Math.Clamp(slot.CenterX - ArchiveColumnLeftOffset, 0, 1),
            ArchiveColumnTop,
            Math.Clamp(slot.CenterX + ArchiveColumnRightOffset, 0, 1),
            Math.Clamp(slot.CenterY + ArchiveColumnBottomOffset, 0, 1));

    /// <summary>每一列：名字是否出现在这一列的 OCR 文字里、刷存档主战员头像模板的最高相似度。</summary>
    private static IReadOnlyList<ChaosArchiveColumnEvidence> CollectArchiveColumnEvidence(
        ChaosModePage page,
        IReadOnlyList<ArchiveSlot> slots,
        string targetName)
    {
        var evidence = new List<ChaosArchiveColumnEvidence>(slots.Count);
        foreach (var slot in slots)
        {
            var region = ArchiveColumnRegion(slot);
            var nameMatched = FindOcrBoxes(page, region)
                .Any(line => ChaosArchiveRetentionLogic.TextContainsName(line.Text, targetName));
            double? avatarScore = null;
            foreach (var avatar in TargetMemberAvatarCatalog.Features)
            {
                var best = FindFeatureOne(page, avatar.Name, region, ChaosArchiveRetentionLogic.AvatarConsideredScore);
                if (best is not null && (avatarScore is null || best.Confidence > avatarScore))
                {
                    avatarScore = best.Confidence;
                }
            }

            evidence.Add(new ChaosArchiveColumnEvidence(nameMatched, avatarScore));
        }

        return evidence;
    }

    private static string DescribeColumnEvidence(
        IReadOnlyList<ArchiveSlot> slots,
        IReadOnlyList<ChaosArchiveColumnEvidence> columns)
        => string.Join(
            "，",
            columns.Select((column, index) =>
                $"第{slots[index].Column + 1}列：名字{(column.NameMatched ? "命中" : "未命中")}、头像{(column.AvatarScore is { } score ? score.ToString("0.00") : "未识别")}"));

    /// <summary>
    /// 装备满足 / 卡牌满足模式下的「存储数据收集完成」处理。调用方已确认是这个页面、没有二次确认弹窗、
    /// 也不在点垃圾桶后的冷却里。返回 true = 本帧点了垃圾桶。
    /// </summary>
    private static async ValueTask<bool> HandleDataCollectedByRunResultAsync(
        ChaosModePage page,
        ChaosArchiveRetentionMode mode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var modeText = ArchiveModeText(mode);
        var slots = FindArchiveSlots(page);
        var visit = ObserveArchivePage(page, slots, modeText);
        var evidence = page.State.ResolveFinishedRunEvidence();
        NoteArchiveTargetPosition(visit, evidence);
        if (evidence is null || !evidence.ObservedFromStart)
        {
            const string reason = "程序不是从这一局开头就在运行，装备/闪光记录可能不全";
            visit.SetVerdict(ChaosArchiveVerdictKind.Incomplete, reason);
            visit.MarkUndecided(ChaosArchiveColumnAction.Keep, "证据不全，全部保留");
            LogPerScreen(
                page,
                "data-collected",
                $"存档保留条件「{modeText}」：{reason}，三个存档都保留，不删除");
            return false;
        }

        var verdict = mode == ChaosArchiveRetentionMode.Equipment
            ? EvaluateArchiveEquipment(page, evidence)
            : ChaosArchiveRetentionLogic.EvaluateCards(evidence.Flashes, page.Context.Config.GetStringList("闪光卡牌列表"));
        var verdictText = verdict.Problems.Count == 0
            ? verdict.Summary
            : $"{verdict.Summary}：{string.Join("；", verdict.Problems)}";
        visit.SetVerdict(
            verdict.Satisfied ? ChaosArchiveVerdictKind.Satisfied : ChaosArchiveVerdictKind.NotSatisfied,
            verdictText);
        LogPerScreen(page, "data-collected", $"存档保留条件「{modeText}」：{verdictText}");

        if (slots.Count == 0)
        {
            LogPerScreen(page, "data-collected", "存储数据收集完成：没有找到存档垃圾桶，由通用按钮处理");
            return false;
        }

        int? keepColumn = null;
        if (verdict.Satisfied)
        {
            var decision = ResolveArchiveKeepColumn(page, visit, slots, evidence, modeText);
            if (decision.KeepColumn is not { } decided)
            {
                visit.MarkUndecided(ChaosArchiveColumnAction.Keep, decision.KeepAllReason ?? "认不出刷存档主战员的存档，全部保留");
                return false;
            }

            keepColumn = decided;
            visit.KeepTarget(decided, "刷存档主战员的存档，达标保留");
            if (!slots.Any(slot => slot.Column == decided))
            {
                // 列号固定：要保留的那一列这一帧没认出垃圾桶，不影响删除其他列，只在记录里写明。
                visit.NoteKeepColumnMissing(decided, page.FrameSequence);
                LogPerScreen(
                    page,
                    "data-collected",
                    $"要保留的刷存档主战员存档（第{decided + 1}列）本帧没认出垃圾桶，列号固定，照常删除其他列");
            }
        }

        foreach (var slot in slots)
        {
            if (slot.Column == keepColumn)
            {
                continue;
            }

            if (slot.Value is null)
            {
                visit.NoteUndecided(slot.Column, "读不到存档价值，跳过删除以避免误删");
                LogPerScreen(page, "data-collected", $"{slot.FeatureName}未识别到存档价值，跳过删除以避免误删");
                continue;
            }

            page.Context.LogInfo(
                verdict.Satisfied
                    ? $"存档保留条件「{modeText}」：第{slot.Column + 1}列存档（{slot.Value.Value}TB）不是刷存档主战员的，点击垃圾桶"
                    : $"存档保留条件「{modeText}」未达标：删除第{slot.Column + 1}列存档（{slot.Value.Value}TB），点击垃圾桶",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(slot.CenterX, slot.CenterY),
                    "删除存档",
                    cancellationToken)
                .ConfigureAwait(false);
            if (!page.State.LastClickBlocked)
            {
                page.State.StorageDeleteClickedAt = now;
                visit.MarkDelete(
                    slot.Column,
                    verdict.Satisfied ? "不是刷存档主战员的存档" : $"存档保留条件「{modeText}」未达标");
            }

            return true;
        }

        LogPerScreen(page, "data-collected", "检测到存储数据收集完成，由通用按钮处理");
        return false;
    }

    /// <summary>认列结果：<see cref="KeepColumn"/>（0–2）为 null = 全部保留，原因在 <see cref="KeepAllReason"/>。</summary>
    private readonly record struct ArchiveKeepDecision(int? KeepColumn, string? KeepAllReason)
    {
        public static ArchiveKeepDecision Keep(int column) => new(column, null);

        public static ArchiveKeepDecision KeepAll(string reason) => new(null, reason);
    }

    /// <summary>
    /// 达标时刷存档主战员的存档是第几列（固定列号，删除后其余存档不会左移）：
    /// 本页已经定下 → 沿用；位次已知 → 第 位次+1 列（名字 / 头像明确指向另一列则全部保留，本页不再删除）；
    /// 否则用名字 / 头像（认不出就本帧全部保留，下一帧再认）。
    /// </summary>
    private static ArchiveKeepDecision ResolveArchiveKeepColumn(
        ChaosModePage page,
        ChaosArchivePageVisit visit,
        IReadOnlyList<ArchiveSlot> slots,
        ChaosArchiveEvidence evidence,
        string modeText)
    {
        if (visit.KeepStopped)
        {
            return ArchiveKeepDecision.KeepAll("名字/头像和队伍位次指向不同的存档，本页不删除，剩下的存档都保留");
        }

        if (visit.KeepColumn is { } decided)
        {
            return ArchiveKeepDecision.Keep(decided);
        }

        var targetName = page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
        if (evidence.TargetMemberPosition is { } position)
        {
            var column = position;
            var columns = CollectArchiveColumnEvidence(page, slots, targetName);
            var assisted = ChaosArchiveRetentionLogic.IdentifyTargetColumn(columns);
            visit.SetTarget(column, ArchiveTargetByPosition);
            if (assisted is { } other && slots[other].Column != column)
            {
                var conflict =
                    $"刷存档主战员「{targetName}」在队伍第{position + 1}号（第{column + 1}列存档），但名字/头像指向第{slots[other].Column + 1}列（{DescribeColumnEvidence(slots, columns)}），三个存档都保留，不删除";
                visit.Stop(conflict);
                page.Context.LogInfo($"存档保留条件「{modeText}」达标，但{conflict}", "warning");
                return ArchiveKeepDecision.KeepAll(conflict);
            }

            var keptSlot = slots
                .Where(slot => slot.Column == column)
                .Select(slot => (ArchiveSlot?)slot)
                .FirstOrDefault();
            var keptText = keptSlot switch
            {
                null => "（本帧没认出这一列的垃圾桶）",
                { Value: { } value } => $"（{value}TB）",
                _ => "（价值没读到）"
            };
            page.Context.LogInfo(
                $"刷存档主战员「{targetName}」在队伍第{position + 1}号，它的存档是第{column + 1}列{keptText}，保留它，删除其他存档",
                "activity");
            return ArchiveKeepDecision.Keep(column);
        }

        LogPerScreen(
            page,
            "data-collected",
            evidence.TargetMemberPositionConflict
                ? "刷存档主战员的队伍位次本局前后不一致，改用名字/头像认存档"
                : "本局没有记下刷存档主战员的队伍位次，改用名字/头像认存档");

        var nameOrAvatar = CollectArchiveColumnEvidence(page, slots, targetName);
        var identified = ChaosArchiveRetentionLogic.IdentifyTargetColumn(nameOrAvatar);
        if (identified is null)
        {
            var unidentified =
                $"认不出哪一个是刷存档主战员「{targetName}」的存档（{DescribeColumnEvidence(slots, nameOrAvatar)}），三个存档都保留，不删除";
            visit.AddProblem(unidentified);
            LogPerScreen(page, "data-collected", $"存档保留条件「{modeText}」达标，但{unidentified}");
            return ArchiveKeepDecision.KeepAll(unidentified);
        }

        var identifiedColumn = slots[identified.Value].Column;
        visit.SetTarget(identifiedColumn, ArchiveTargetByNameOrAvatar);
        LogPerScreen(page, "data-collected", $"刷存档主战员「{targetName}」的存档是第{identifiedColumn + 1}列，保留它，删除其他存档");
        return ArchiveKeepDecision.Keep(identifiedColumn);
    }

    private static ChaosArchiveVerdict EvaluateArchiveEquipment(ChaosModePage page, ChaosArchiveEvidence evidence)
    {
        var slots = Enumerable.Range(0, 3)
            .Select(slot => (
                slot < evidence.EquipmentNames.Count ? evidence.EquipmentNames[slot] ?? string.Empty : string.Empty,
                slot < evidence.EquipmentDescriptions.Count ? evidence.EquipmentDescriptions[slot] ?? string.Empty : string.Empty))
            .ToArray();
        IReadOnlyList<string?>? keywords = IsEquipmentEngravingEnabled(page)
            ? EngravingKeywords(page).Select(keyword => (string?)keyword).ToArray()
            : null;
        return ChaosArchiveRetentionLogic.EvaluateEquipment(slots, RawEquipmentPriorities(page), keywords);
    }
}
