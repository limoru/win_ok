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

    /// <summary>
    /// 批次 W2（实机 2026-12-29 00:07）：点选（选中+确认）事件选项时，页面上全部选项文字的签名
    /// （见 ChaosModeTask.BuildEventOptionPageSignature）。回到选项页时用它判断「选项文字完全相同」。
    /// </summary>
    public string PendingEventOptionPageSignature { get; set; } = string.Empty;

    /// <summary>点选事件选项的那一帧帧号；只有之后的帧才算「已离开选项页」的证据。</summary>
    public long PendingEventOptionFrameSequence { get; set; }

    /// <summary>
    /// 点选（选中+确认）之后，至少出现过一帧不是事件选项页（本帧路由里没有 event-task）。
    /// 再看到同一选项页时，就是「点过之后又回到了同一页」。
    /// </summary>
    public bool PendingEventOptionLeftPage { get; set; }

    /// <summary>
    /// 本选项页会话里已经试过（点过之后又回到同一页）的选项键。只在选项文字签名等于
    /// <see cref="TriedEventOptionPageSignature"/> 的页面上生效；换了页面（选项文字变了）、
    /// 到了路线选择页（新节点）、清空事件选项状态或重置单局/层时清空。
    /// </summary>
    public HashSet<string> TriedEventOptionKeys { get; } = new(StringComparer.Ordinal);

    /// <summary><see cref="TriedEventOptionKeys"/> 所属选项页的签名。</summary>
    public string TriedEventOptionPageSignature { get; set; } = string.Empty;

    /// <summary>清掉「点过之后回到同一页」的跟踪状态（不动 PendingEventOptionKey / Attempts）。</summary>
    public void ResetEventOptionReturnTracking()
    {
        PendingEventOptionPageSignature = string.Empty;
        PendingEventOptionFrameSequence = 0;
        PendingEventOptionLeftPage = false;
        TriedEventOptionKeys.Clear();
        TriedEventOptionPageSignature = string.Empty;
    }

    /// <summary>Python reset_all_status / reset_mission_status / reset_layer_status 都会清掉的事件状态。</summary>
    private void ResetEventState()
    {
        // Python node_status["precision_memory_visited"]：三种重置都回到 False。
        PrecisionMemoryVisitedNode = -1;
        ResetEventOptionReturnTracking();
    }
}
