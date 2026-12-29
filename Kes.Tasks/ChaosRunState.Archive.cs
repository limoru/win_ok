namespace Kes.Tasks;

/// <summary>刷存档主战员队伍位次的一次观测结果（<see cref="ChaosRunState.ObserveTargetMemberPosition"/>）。</summary>
public enum ChaosTargetPositionObservation
{
    /// <summary>本局第一次观测到，已记下。</summary>
    Recorded,

    /// <summary>和已记下的位次相同。</summary>
    Unchanged,

    /// <summary>和已记下的位次不同：本局位次按未知处理。</summary>
    Conflict,

    /// <summary>本局已经冲突过，或位次不在 0..2：不再记录。</summary>
    Ignored
}

/// <summary>
/// ⚙「存档保留条件」用的单局记录：每张卡最后一次闪光、刷存档主战员的队伍位次、
/// 程序是否从这一局开头就在运行，以及上一局结束时的快照（「探险结果」先于「存储数据收集完成」出现时，
/// 单局状态已经被重置）。
/// </summary>
public sealed partial class ChaosRunState
{
    private int? _targetMemberPosition;

    /// <summary>本局每张卡最后一次闪光（卡名 → 记录）。跨层保留，新一局清空。</summary>
    public Dictionary<string, ChaosFlashRecord> FlashRecords { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 刷存档主战员在队伍里的位次（0..2，安装装备页 / 卡牌分配页认出 3 个主战员标签且头像匹配成功时记下）。
    /// 多次观测不一致时为 null（见 <see cref="TargetMemberPositionConflict"/>）。跨层保留，新一局清空。
    /// 「存储数据收集完成」页三个存档的顺序和队伍顺序一致，第 位次+1 列就是刷存档主战员的存档。
    /// </summary>
    public int? TargetMemberPosition => TargetMemberPositionConflict ? null : _targetMemberPosition;

    /// <summary>本局第一次观测到的位次（冲突后仍保留，只用于日志）。</summary>
    public int? FirstObservedTargetMemberPosition => _targetMemberPosition;

    /// <summary>本局观测到过两个不同的位次：位次按未知处理。</summary>
    public bool TargetMemberPositionConflict { get; private set; }

    /// <summary>
    /// 程序从这一局开头就在运行：任务开始后至少经历过一次单局重置（「进入」或「探险结果」）。
    /// 任务中途接手的那一局为 false，这一局的装备和闪光记录可能不全。跨层保留。
    /// </summary>
    public bool MissionObservedFromStart { get; private set; }

    /// <summary>最近一次单局重置前、有进度的那一局的记录；新一局有进度后不再使用。</summary>
    public ChaosArchiveEvidence? LastFinishedRunEvidence { get; private set; }

    /// <summary>
    /// 页面级状态：这一次进入「存储数据收集完成」页面的存档记录和本页定下的保留列。
    /// 不随单局 / 单层重置清空；离开这个页面时由帧前处理写出记录并清掉（ChaosModeTask.ArchivePage.cs）。
    /// </summary>
    public ChaosArchivePageVisit? ArchivePage { get; set; }

    /// <summary>这一局已经有进度（走过节点、打过关底Boss、记录过装备、闪光或队伍位次）。</summary>
    public bool HasMissionProgress
        => NodeCount > 0
           || PassFinalBossCount > 0
           || EquipmentNames.Any(name => !string.IsNullOrWhiteSpace(name))
           || FlashRecords.Count > 0
           || _targetMemberPosition is not null;

    public void RecordFlash(ChaosFlashRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        FlashRecords[record.CardName] = record;
    }

    /// <summary>
    /// 记一次刷存档主战员的队伍位次观测（0..2）。第一次记下；之后相同不变；不同则本局位次按未知处理。
    /// </summary>
    public ChaosTargetPositionObservation ObserveTargetMemberPosition(int position)
    {
        if (position is < 0 or > 2 || TargetMemberPositionConflict)
        {
            return ChaosTargetPositionObservation.Ignored;
        }

        if (_targetMemberPosition is null)
        {
            _targetMemberPosition = position;
            return ChaosTargetPositionObservation.Recorded;
        }

        if (_targetMemberPosition == position)
        {
            return ChaosTargetPositionObservation.Unchanged;
        }

        TargetMemberPositionConflict = true;
        return ChaosTargetPositionObservation.Conflict;
    }

    public ChaosArchiveEvidence CaptureArchiveEvidence()
        => new(
            MissionObservedFromStart,
            EquipmentNames.ToArray(),
            EquipmentDescriptions.ToArray(),
            EquipmentQualities.ToArray(),
            FlashRecords.Values.ToArray(),
            TargetMemberPosition,
            TargetMemberPositionConflict);

    /// <summary>
    /// 「存储数据收集完成」页面要判断的那一局：这一局还有进度（还没被重置）就用当前记录，
    /// 否则用上一局结束时的快照；都没有返回 null。
    /// </summary>
    public ChaosArchiveEvidence? ResolveFinishedRunEvidence()
        => HasMissionProgress ? CaptureArchiveEvidence() : LastFinishedRunEvidence;

    private ArchiveTracking CaptureArchiveTracking()
        => new(FlashRecords, MissionObservedFromStart, LastFinishedRunEvidence, _targetMemberPosition, TargetMemberPositionConflict);

    private void RestoreArchiveTracking(ArchiveTracking kept)
    {
        FlashRecords = kept.Flashes;
        MissionObservedFromStart = kept.Observed;
        LastFinishedRunEvidence = kept.Last;
        _targetMemberPosition = kept.Position;
        TargetMemberPositionConflict = kept.PositionConflict;
    }

    /// <summary>ResetMission 开头调用：有进度的一局先存快照，再由 ResetAll 清空。</summary>
    private ChaosArchiveEvidence? SnapshotFinishedRunBeforeMissionReset()
        => HasMissionProgress ? CaptureArchiveEvidence() : LastFinishedRunEvidence;

    /// <summary>ResetMission 末尾调用：重置之后开始的每一局都是从开头看到的。</summary>
    private void CompleteMissionResetArchiveTracking(ChaosArchiveEvidence? lastFinished)
    {
        FlashRecords = new Dictionary<string, ChaosFlashRecord>(StringComparer.Ordinal);
        _targetMemberPosition = null;
        TargetMemberPositionConflict = false;
        MissionObservedFromStart = true;
        LastFinishedRunEvidence = lastFinished;
    }

    private void ResetArchiveTracking()
    {
        FlashRecords = new Dictionary<string, ChaosFlashRecord>(StringComparer.Ordinal);
        _targetMemberPosition = null;
        TargetMemberPositionConflict = false;
        MissionObservedFromStart = false;
        LastFinishedRunEvidence = null;
    }

    private readonly record struct ArchiveTracking(
        Dictionary<string, ChaosFlashRecord> Flashes,
        bool Observed,
        ChaosArchiveEvidence? Last,
        int? Position,
        bool PositionConflict);
}
