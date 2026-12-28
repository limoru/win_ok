namespace Kes.Tasks;

/// <summary>
/// 批次 F3：事件任务页面（Python handle_event_task）与命运选择（handle_destiny_choice）用到的单局状态。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// 事件任务页面、命运选择页面里 Python <c>random.choice</c> 的随机源。
    /// 测试可替换成固定序列；不随 <see cref="ResetAll"/> 清零。
    /// </summary>
    public Random EventRandom { get; set; } = Random.Shared;

    /// <summary>Python reset_all_status / reset_mission_status / reset_layer_status 都会清掉的事件状态。</summary>
    private void ResetEventState()
    {
        // Python node_status["precision_memory_visited"]：三种重置都回到 False。
        PrecisionMemoryVisitedNode = -1;
    }
}
