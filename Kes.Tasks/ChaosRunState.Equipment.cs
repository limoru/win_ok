namespace Kes.Tasks;

/// <summary>
/// 批次 W5：决定把待安装装备装给刷存档主战员（不跟踪刷存档主战员时是第 1 号）、点了那一行之后记下的决定。
/// </summary>
/// <param name="CandidateKey">装备位 + OCR 名（同 <see cref="ChaosRunState.TeammateEquipmentCandidateKey"/> 的写法）。</param>
/// <param name="MemberIndex">点的那一行（安装页行下标，0 起）。</param>
/// <param name="TargetLabel">日志用：「刷存档主战员（第3号）」/「第1号主战员」。</param>
/// <param name="CandidateName">按生效优先级规范后的装备名。</param>
/// <param name="CurrentName">点击前该装备位记录的装备名（可能为空）。</param>
/// <param name="CurrentQuality">点击前按实时颜色刷新后的该装备位品质（可能为空）。</param>
/// <param name="Reason">点击前判定要装的原因（如「品质史诗高于普通」）。</param>
/// <param name="Reuses">确认没成功、回到选人后已经沿用这个决定再点了几次。</param>
public sealed record EquipmentTargetInstallDecision(
    string CandidateKey,
    int MemberIndex,
    string TargetLabel,
    string CandidateName,
    IReadOnlyList<string> Priority,
    int? Rank,
    string CurrentName,
    string CurrentQuality,
    string Reason,
    int Reuses);

/// <summary>装备规则（独特装备、混沌装备不符重开）的单局状态。</summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// Python node_status["chaos_equipment_escape"]：混沌装备不符重开安排的退出时机，
    /// 取值 ""（没安排）/ <see cref="ChaosEquipmentLogic.ChaosEscapeAfterFirstBoss"/> / <see cref="ChaosEquipmentLogic.ChaosEscapeNow"/>。
    /// 换层（reset_layer_status）保留，新一局（reset_mission_status）清空。
    /// </summary>
    public string ChaosEquipmentEscape { get; set; } = string.Empty;

    /// <summary>
    /// Python node_status["chaos_equipment_seen"]：本层已写过「不重开」日志的混沌装备国服名。
    /// 不在 node_status 初始值里，所以换层也清空。
    /// </summary>
    public List<string> ChaosEquipmentSeen { get; } = [];

    /// <summary>
    /// 装备处理里 Python <c>random.choice</c> 的随机来源（转交其他主战员、二选一兜底）。
    /// 不随单局重置；测试可替换成固定序列。
    /// </summary>
    public Random EquipmentRandom { get; set; } = Random.Shared;

    /// <summary>
    /// ⚙「不需要的装备分给队友」：刚点了哪一行其他主战员（安装装备页行下标，0 起），正在等确认。
    /// 确认失败（确认按钮仍为灰色 / 确认后没离开本页 / 等不到确认按钮）时这一行记进
    /// <see cref="TeammateEquipmentRejectedMembers"/>；离开安装页（装上了）时清空。
    /// </summary>
    public int? PendingTeammateEquipmentMember { get; set; }

    /// <summary>点了队友那一行之后，已经看到几帧灰色确认按钮（第 2 帧仍为灰色才判定这名队友接收不了）。</summary>
    public int TeammateEquipmentGreyConfirmFrames { get; set; }

    /// <summary>当前这件待安装装备（装备位 + OCR 名），换了一件就清空 <see cref="TeammateEquipmentRejectedMembers"/>。</summary>
    public string TeammateEquipmentCandidateKey { get; set; } = string.Empty;

    /// <summary>当前这件装备已经分配失败过的其他主战员行；都失败了就退回「提炼」。</summary>
    public HashSet<int> TeammateEquipmentRejectedMembers { get; } = [];

    /// <summary>清掉「不需要的装备分给队友」的跨帧记录（装上了、提炼了、离开安装页、新一局）。</summary>
    public void ResetTeammateEquipment()
    {
        PendingTeammateEquipmentMember = null;
        TeammateEquipmentGreyConfirmFrames = 0;
        TeammateEquipmentCandidateKey = string.Empty;
        TeammateEquipmentRejectedMembers.Clear();
    }

    /// <summary>
    /// 批次 W5（实机 2026-12-29 00:11:20–24）：已决定装给刷存档主战员、点了那一行之后的决定。确认没成功、
    /// 回到选人时沿用它，不按选中高亮改变后的装备位取色重新判定品质；装上了、离开安装页、换了一件装备、新一局时清空。
    /// </summary>
    public EquipmentTargetInstallDecision? TargetInstallDecision { get; set; }

    /// <summary>点了刷存档主战员那一行之后，已经看到几帧灰色确认按钮（第 2 帧仍为灰色才判定没选中）。</summary>
    public int TargetInstallGreyConfirmFrames { get; set; }

    /// <summary>清掉 <see cref="TargetInstallDecision"/> 和灰色确认计数。</summary>
    public void ResetTargetInstallDecision()
    {
        TargetInstallDecision = null;
        TargetInstallGreyConfirmFrames = 0;
    }

    private void ResetEquipmentRules()
    {
        ChaosEquipmentEscape = string.Empty;
        ChaosEquipmentSeen.Clear();
        ResetTeammateEquipment();
        ResetTargetInstallDecision();
    }
}
