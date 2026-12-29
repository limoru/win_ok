using Automation.Core.Diagnostics;
using Automation.Core.Runtime;

namespace Kes.Tasks;

/// <summary>
/// 「存储数据收集完成」页面的存档记录（三种⚙「存档保留条件」都记）：每次进入页面一条，
/// 记下每一列的 pt、存档价值（TB）、「最佳」标记、星标 / 锁图标的颜色统计、是不是刷存档主战员的存档，
/// 以及最后对这一列的处理（保留 / 删除 / 未处理）。
/// <para>
/// 同一页只记一次：进入后第一张存档最全的画面定下各列的识别结果，删除后页面的变化不另记，只补上去留；
/// 连续 2 帧不在这个页面（也没有删除确认弹窗）时写出。和 collect 记录一样走日志通道
/// （tag <see cref="ArchiveRecordLogTag"/>），界面写到 <c>logs\archives\archives-yyyyMMdd.jsonl</c>；
/// 那一帧画面交给 <see cref="TaskContext.ArchiveScreenshots"/> 存到 <c>diagnostics\archives\</c>（每局一张）。
/// 任务在这个页面上被停止时这一条不会写出。
/// </para>
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>界面按这个 tag 把记录写进 logs\archives\archives-yyyyMMdd.jsonl（见 MainWindowViewModel）。</summary>
    public const string ArchiveRecordLogTag = ArchiveRecordFiles.LogTag;

    /// <summary>连续几帧不在页面上才算离开（避免一帧标题没读到就把记录写出去、丢掉本页定下的保留列）。</summary>
    private const int ArchivePageLeaveFrames = 2;

    private const string ArchiveBestText = "最佳";

    /// <summary>本帧每一列存档的读数（列顺序与 <paramref name="slots"/> 相同）。</summary>
    private static List<ChaosArchiveColumnReading> ReadArchiveColumns(ChaosModePage page, IReadOnlyList<ArchiveSlot> slots)
    {
        var readings = new List<ChaosArchiveColumnReading>(slots.Count);
        foreach (var slot in slots)
        {
            var valueBox = FindBoxAtPoint(
                page,
                slot.CenterX + ChaosArchivePageLayout.ValueOffsetX,
                slot.CenterY + ChaosArchivePageLayout.ValueOffsetY);
            string? pointsText = null;
            int? points = null;
            int? pointsMax = null;
            foreach (var line in FindOcrBoxes(page, ToRegion(ChaosArchivePageLayout.PointsRegion(slot.CenterX, slot.CenterY))))
            {
                if (ChaosArchivePageLayout.TryParsePoints(line.Text, out var current, out var maximum))
                {
                    pointsText = line.Text.Trim();
                    points = current;
                    pointsMax = maximum;
                    break;
                }
            }

            var best = FindOcrBoxes(page, ToRegion(ChaosArchivePageLayout.BestRegion(slot.CenterX, slot.CenterY)))
                .Any(line => line.Text.Contains(ArchiveBestText, StringComparison.Ordinal));
            readings.Add(new ChaosArchiveColumnReading(
                slot.Column + 1,
                slot.CenterX,
                slot.CenterY,
                slot.Value,
                valueBox?.Text.Trim(),
                points,
                pointsMax,
                pointsText,
                best,
                ChaosArchivePageLayout.MeasureIcon(page.Frame, ChaosArchivePageLayout.StarIcon(slot.CenterX, slot.CenterY)),
                ChaosArchivePageLayout.MeasureIcon(page.Frame, ChaosArchivePageLayout.LockIcon(slot.CenterX, slot.CenterY))));
        }

        return readings;
    }

    private static RelativeRegion ToRegion(ChaosArchiveBox box) => new(box.Left, box.Top, box.Right, box.Bottom);

    /// <summary>
    /// 本帧的存档页记录：第一次进入时新建；用本帧的读数更新各列（还没点过垃圾桶时）并确认已删除的存档。
    /// 删除确认弹窗出现的帧不要调用（弹窗会挡住存档）。
    /// </summary>
    private static ChaosArchivePageVisit ObserveArchivePage(
        ChaosModePage page,
        IReadOnlyList<ArchiveSlot> slots,
        string modeText)
    {
        var capturedAt = page.FrameLease.CapturedAt == default ? DateTimeOffset.Now : page.FrameLease.CapturedAt;
        var visit = page.State.ArchivePage;
        if (visit is null)
        {
            visit = new ChaosArchivePageVisit(capturedAt, modeText);
            page.State.ArchivePage = visit;
        }

        visit.Mode = modeText;
        visit.OffPageFrames = 0;
        visit.TargetName = page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
        var readings = ReadArchiveColumns(page, slots);
        visit.UpdateSnapshot(readings, page.FrameSequence, capturedAt, page.Frame);
        visit.ConfirmDeletions(slots.Select(slot => slot.Value).ToArray());
        return visit;
    }

    /// <summary>
    /// 存档价值（TB）模式的存档记录：按阈值逐个判断，没有整局判定；队伍位次已知时只在记录里标出
    /// 刷存档主战员的存档是第 位次+1 列（列号固定，不影响删除）。
    /// </summary>
    private static ChaosArchivePageVisit ObserveArchiveValueModePage(
        ChaosModePage page,
        IReadOnlyList<ArchiveSlot> slots,
        int threshold)
    {
        var visit = ObserveArchivePage(page, slots, ChaosArchiveRetentionLogic.ArchiveValueChoice);
        visit.Threshold = threshold;
        visit.SetVerdict(
            ChaosArchiveVerdictKind.ArchiveValue,
            threshold <= 0 ? "保留大于多少TB的存档设置为0，保留全部存档" : $"保留大于{threshold}TB的存档，其余删除");
        NoteArchiveTargetPosition(visit, page.State.ResolveFinishedRunEvidence());
        return visit;
    }

    /// <summary>
    /// 记录里的刷存档主战员队伍位次；位次已知时刷存档主战员的存档就是第 位次+1 列（列号固定），三种保留条件都记下。
    /// 只用于记录，删不删由调用方决定。
    /// </summary>
    private static void NoteArchiveTargetPosition(ChaosArchivePageVisit visit, ChaosArchiveEvidence? evidence)
    {
        if (evidence is null)
        {
            return;
        }

        visit.TargetPosition = evidence.TargetMemberPosition;
        visit.TargetPositionConflict = evidence.TargetMemberPositionConflict;
        if (evidence.TargetMemberPosition is { } position)
        {
            visit.SetTarget(position, ArchiveTargetByPosition);
        }
    }

    /// <summary>
    /// 帧前处理每帧调用：有未写出的存档记录、且连续 <see cref="ArchivePageLeaveFrames"/> 帧既不在这个页面
    /// 也没有删除确认弹窗时，写出记录并清掉页面状态（本页定下的保留列也随之丢弃）。
    /// </summary>
    private static void FlushArchivePageRecordIfLeft(ChaosModePage page)
    {
        var visit = page.State.ArchivePage;
        if (visit is null)
        {
            return;
        }

        if (IsDataCollectedPage(page) || HasDeleteConfirmText(page))
        {
            visit.OffPageFrames = 0;
            return;
        }

        visit.OffPageFrames++;
        if (visit.OffPageFrames < ArchivePageLeaveFrames)
        {
            return;
        }

        page.State.ArchivePage = null;
        WriteArchivePageRecord(page.Context, visit, "left-page");
    }

    private static bool HasDeleteConfirmText(ChaosModePage page)
        => page.Recognized.Lines.Any(line =>
            DeleteConfirmWords.Any(word => line.Text.Contains(word, StringComparison.Ordinal)));

    /// <summary>写出一条存档记录（和页面截图）。任何异常都只记 warning，不影响帧循环。</summary>
    private static void WriteArchivePageRecord(TaskContext context, ChaosArchivePageVisit visit, string endReason)
    {
        try
        {
            string? screenshot = null;
            if (visit.SnapshotFrame is { } frame && context.ArchiveScreenshots is { } sink)
            {
                screenshot = sink.Save(new ArchiveScreenshotRequest(
                    context.SessionId,
                    context.RunId,
                    visit.SnapshotAt ?? visit.StartedAt,
                    frame));
            }

            var line = visit.BuildRecord(context.SessionId, context.RunId, DateTimeOffset.Now, endReason, screenshot);
            context.LogSink?.Log(context.SessionId, line, ArchiveRecordLogTag);
            context.LogInfo(
                screenshot is null ? visit.Summarize() : $"{visit.Summarize()}；截图 {screenshot}",
                "activity");
        }
        catch (Exception exception)
        {
            context.LogInfo($"存档记录写出失败：{exception.GetType().Name}: {exception.Message}", "warning");
        }
    }
}
