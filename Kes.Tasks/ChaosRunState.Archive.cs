namespace Kes.Tasks;

/// <summary>
/// ⚙「存档保留条件」用的单局记录：每张卡最后一次闪光、程序是否从这一局开头就在运行，
/// 以及上一局结束时的快照（「探险结果」先于「存储数据收集完成」出现时，单局状态已经被重置）。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>本局每张卡最后一次闪光（卡名 → 记录）。跨层保留，新一局清空。</summary>
    public Dictionary<string, ChaosFlashRecord> FlashRecords { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 程序从这一局开头就在运行：任务开始后至少经历过一次单局重置（「进入」或「探险结果」）。
    /// 任务中途接手的那一局为 false，这一局的装备和闪光记录可能不全。跨层保留。
    /// </summary>
    public bool MissionObservedFromStart { get; private set; }

    /// <summary>最近一次单局重置前、有进度的那一局的记录；新一局有进度后不再使用。</summary>
    public ChaosArchiveEvidence? LastFinishedRunEvidence { get; private set; }

    /// <summary>这一局已经有进度（走过节点、打过关底Boss、记录过装备或闪光）。</summary>
    public bool HasMissionProgress
        => NodeCount > 0
           || PassFinalBossCount > 0
           || EquipmentNames.Any(name => !string.IsNullOrWhiteSpace(name))
           || FlashRecords.Count > 0;

    public void RecordFlash(ChaosFlashRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        FlashRecords[record.CardName] = record;
    }

    public ChaosArchiveEvidence CaptureArchiveEvidence()
        => new(
            MissionObservedFromStart,
            EquipmentNames.ToArray(),
            EquipmentDescriptions.ToArray(),
            EquipmentQualities.ToArray(),
            FlashRecords.Values.ToArray());

    /// <summary>
    /// 「存储数据收集完成」页面要判断的那一局：这一局还有进度（还没被重置）就用当前记录，
    /// 否则用上一局结束时的快照；都没有返回 null。
    /// </summary>
    public ChaosArchiveEvidence? ResolveFinishedRunEvidence()
        => HasMissionProgress ? CaptureArchiveEvidence() : LastFinishedRunEvidence;

    private (Dictionary<string, ChaosFlashRecord> Flashes, bool Observed, ChaosArchiveEvidence? Last) CaptureArchiveTracking()
        => (FlashRecords, MissionObservedFromStart, LastFinishedRunEvidence);

    private void RestoreArchiveTracking((Dictionary<string, ChaosFlashRecord> Flashes, bool Observed, ChaosArchiveEvidence? Last) kept)
    {
        FlashRecords = kept.Flashes;
        MissionObservedFromStart = kept.Observed;
        LastFinishedRunEvidence = kept.Last;
    }

    /// <summary>ResetMission 开头调用：有进度的一局先存快照，再由 ResetAll 清空。</summary>
    private ChaosArchiveEvidence? SnapshotFinishedRunBeforeMissionReset()
        => HasMissionProgress ? CaptureArchiveEvidence() : LastFinishedRunEvidence;

    /// <summary>ResetMission 末尾调用：重置之后开始的每一局都是从开头看到的。</summary>
    private void CompleteMissionResetArchiveTracking(ChaosArchiveEvidence? lastFinished)
    {
        FlashRecords = new Dictionary<string, ChaosFlashRecord>(StringComparer.Ordinal);
        MissionObservedFromStart = true;
        LastFinishedRunEvidence = lastFinished;
    }

    private void ResetArchiveTracking()
    {
        FlashRecords = new Dictionary<string, ChaosFlashRecord>(StringComparer.Ordinal);
        MissionObservedFromStart = false;
        LastFinishedRunEvidence = null;
    }
}
