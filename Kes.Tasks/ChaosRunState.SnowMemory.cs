namespace Kes.Tasks;

/// <summary>
/// 凝结于雪上的约定 · 铭刻记忆：对应 Python node_status 里的
/// <c>memory_process_done</c> / <c>precision_memory_visited</c> / <c>memory_escape_pending</c>
/// 以及 task 属性 <c>_memory_escape_tried_esc</c>。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// Python 在 handle_route_selection 离开路线页（进入新节点）时把两个记忆标记清回 False（utils.py:4567）。
    /// C# 在同一时刻把 <see cref="NodeCount"/> 加一，所以这里记下标记所属的节点计数：
    /// 计数变化即视为已清零，不用改路线处理器。-1 表示未设置。
    /// </summary>
    public int MemoryProcessDoneNode { get; set; } = -1;

    public int PrecisionMemoryVisitedNode { get; set; } = -1;

    /// <summary>Python node_status["memory_process_done"]：本节点已加工过记忆，或当前记忆无需加工。</summary>
    public bool MemoryProcessDone
    {
        get => MemoryProcessDoneNode >= 0 && MemoryProcessDoneNode == NodeCount;
        set => MemoryProcessDoneNode = value ? NodeCount : -1;
    }

    /// <summary>Python node_status["precision_memory_visited"]：本节点已进入过精密加工记忆（记忆雕琢）页面。</summary>
    public bool PrecisionMemoryVisited
    {
        get => PrecisionMemoryVisitedNode >= 0 && PrecisionMemoryVisitedNode == NodeCount;
        set => PrecisionMemoryVisitedNode = value ? NodeCount : -1;
    }

    /// <summary>Python node_status["memory_escape_pending"]：铭刻记忆刷新用尽仍未命中，等待点菜单逃脱。换层保留。</summary>
    public bool MemoryEscapePending { get; set; }

    /// <summary>Python task._memory_escape_tried_esc：刷新用尽后已在选卡页点过一次右上角。换层保留。</summary>
    public bool MemoryEscapeTriedEsc { get; set; }

    /// <summary>
    /// C# 专用：记忆逃脱往命令总线发过逃脱指令（逃脱路由只在有指令时点「逃脱」）。
    /// 选到 target / 指定记忆而取消逃脱时，用它判断要不要撤回自己发的那条指令。换层保留。
    /// </summary>
    public bool MemoryEscapeCommandDispatched { get; set; }

    /// <summary>Python reset_all_status / reset_mission_status 的记忆部分。</summary>
    public void ResetSnowMemoryFlags()
    {
        MemoryProcessDoneNode = -1;
        PrecisionMemoryVisitedNode = -1;
        MemoryEscapePending = false;
        MemoryEscapeTriedEsc = false;
        MemoryEscapeCommandDispatched = false;
    }
}
