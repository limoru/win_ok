namespace Kes.Tasks;

/// <summary>
/// 路线选择与休息（批次 F1b）的单局状态。Python 对应 node_status 里由
/// handle_route_selection / handle_rest 写入的字段；已有的 FlashOrRest、Shop、NodeCount、
/// EnterNewNode、ReachFinalBoss、NodeType 仍在 ChaosRunState.cs。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// 本节点已经休息或冥想过：点击后看到了确认按钮（Python handle_rest 把 flash_or_rest 置 False 的时刻，
    /// utils.py:4967/4981）。C# 专有：任务在节点中途接入时 <c>EnsureShopRestNodeState</c> 会把
    /// FlashOrRest 补成 true，这个标记保证已经用掉的休息节点不会被补回来。进入路线选择页面时清零。
    /// </summary>
    public bool RestConsumedThisNode { get; set; }

    /// <summary>
    /// Python reset_layer_status / reset_mission_status 都把 flash_or_rest 重置为初始值 False，
    /// 这里的配套标记跟着清零（ResetAll 调用，ResetLayer / ResetMission 不保留）。
    /// </summary>
    private void ResetRouteRestState()
    {
        RestConsumedThisNode = false;
    }
}
