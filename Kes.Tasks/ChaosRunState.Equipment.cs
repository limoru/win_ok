namespace Kes.Tasks;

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

    private void ResetEquipmentRules()
    {
        ChaosEquipmentEscape = string.Empty;
        ChaosEquipmentSeen.Clear();
    }
}
