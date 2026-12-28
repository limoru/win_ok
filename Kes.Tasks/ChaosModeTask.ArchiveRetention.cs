using Automation.Core.Targeting;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// ⚙「存档保留条件」（存档价值（TB）/ 装备满足 / 卡牌满足，三选一）。
/// 「存储数据收集完成」页面有三个存档，是本局三个主战员各一个：
/// <list type="bullet">
/// <item>存档价值（TB）：原有行为，见 <see cref="HandleDataCollectedAsync"/>。</item>
/// <item>装备满足 / 卡牌满足：刷存档主战员这一局达标时只保留它的存档、删掉另外两个；
///   不达标时三个都删。达标但认不出哪一个是刷存档主战员的存档、或者程序不是从这一局开头就在运行
///   （装备/闪光记录可能不全）时，三个都保留，不删任何存档。</item>
/// </list>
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

    private static ChaosArchiveRetentionMode ArchiveRetentionMode(ChaosModePage page)
        => ChaosArchiveRetentionLogic.ParseMode(
            page.Context.GetTaskConfig(ChaosArchiveRetentionLogic.ModeKey, ChaosArchiveRetentionLogic.ArchiveValueChoice));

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

    private static ChaosCardInfo? NearestCard(IReadOnlyList<ChaosCardInfo> cards, RelativePoint point)
        => cards
            .OrderBy(card => Math.Pow(card.X - point.X, 2) + Math.Pow(card.Y - point.Y, 2))
            .FirstOrDefault();

    /// <summary>页面上找到的一个存档：垃圾桶中心与读到的存档价值。</summary>
    private readonly record struct ArchiveSlot(string FeatureName, double CenterX, double CenterY, int? Value);

    private static List<ArchiveSlot> FindArchiveSlots(ChaosModePage page)
    {
        var slots = new List<ArchiveSlot>();
        foreach (var (featureName, region) in DeleteArchiveFeatures)
        {
            foreach (var feature in FindFeatures(page, featureName, region))
            {
                var centerX = feature.CenterX(page.Frame.Width);
                var centerY = feature.CenterY(page.Frame.Height);
                if (slots.Any(slot => Math.Abs(slot.CenterX - centerX) < 0.05 && Math.Abs(slot.CenterY - centerY) < 0.05))
                {
                    continue;
                }

                slots.Add(new ArchiveSlot(featureName, centerX, centerY, ReadArchiveValue(page, centerX, centerY)));
            }
        }

        return slots.OrderBy(slot => slot.CenterX).ToList();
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
        var modeText = mode == ChaosArchiveRetentionMode.Equipment
            ? ChaosArchiveRetentionLogic.EquipmentChoice
            : ChaosArchiveRetentionLogic.CardsChoice;
        var evidence = page.State.ResolveFinishedRunEvidence();
        if (evidence is null || !evidence.ObservedFromStart)
        {
            LogPerScreen(
                page,
                "data-collected",
                $"存档保留条件「{modeText}」：程序不是从这一局开头就在运行，装备/闪光记录可能不全，三个存档都保留，不删除");
            return false;
        }

        var verdict = mode == ChaosArchiveRetentionMode.Equipment
            ? EvaluateArchiveEquipment(page, evidence)
            : ChaosArchiveRetentionLogic.EvaluateCards(evidence.Flashes, page.Context.Config.GetStringList("闪光卡牌列表"));
        var verdictText = verdict.Problems.Count == 0
            ? verdict.Summary
            : $"{verdict.Summary}：{string.Join("；", verdict.Problems)}";
        LogPerScreen(page, "data-collected", $"存档保留条件「{modeText}」：{verdictText}");

        var slots = FindArchiveSlots(page);
        if (slots.Count == 0)
        {
            LogPerScreen(page, "data-collected", "存储数据收集完成：没有找到存档垃圾桶，由通用按钮处理");
            return false;
        }

        int? keepIndex = null;
        if (verdict.Satisfied)
        {
            var targetName = page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
            var columns = CollectArchiveColumnEvidence(page, slots, targetName);
            keepIndex = ChaosArchiveRetentionLogic.IdentifyTargetColumn(columns);
            if (keepIndex is null)
            {
                var detail = string.Join(
                    "，",
                    columns.Select((column, index) =>
                        $"第{index + 1}个存档：名字{(column.NameMatched ? "命中" : "未命中")}、头像{(column.AvatarScore is { } score ? score.ToString("0.00") : "未识别")}"));
                LogPerScreen(
                    page,
                    "data-collected",
                    $"存档保留条件「{modeText}」达标，但认不出哪一个是刷存档主战员「{targetName}」的存档（{detail}），三个存档都保留，不删除");
                return false;
            }

            LogPerScreen(page, "data-collected", $"刷存档主战员「{targetName}」的存档是第{keepIndex.Value + 1}个，保留它，删除其他存档");
        }

        for (var index = 0; index < slots.Count; index++)
        {
            if (index == keepIndex)
            {
                continue;
            }

            var slot = slots[index];
            if (slot.Value is null)
            {
                LogPerScreen(page, "data-collected", $"{slot.FeatureName}未识别到存档价值，跳过删除以避免误删");
                continue;
            }

            page.Context.LogInfo(
                verdict.Satisfied
                    ? $"存档保留条件「{modeText}」：第{index + 1}个存档（{slot.Value.Value}TB）不是刷存档主战员的，点击垃圾桶"
                    : $"存档保留条件「{modeText}」未达标：删除第{index + 1}个存档（{slot.Value.Value}TB），点击垃圾桶",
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
            }

            return true;
        }

        LogPerScreen(page, "data-collected", "检测到存储数据收集完成，由通用按钮处理");
        return false;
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
