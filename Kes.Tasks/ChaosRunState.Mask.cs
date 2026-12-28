namespace Kes.Tasks;

/// <summary>
/// 「回荡在银河中的歌声」面具卡牌刻印页（Python #18 handle_chaos_mask_engraving）与
/// 面具卡牌获得页（Python #23 handle_mask_card）的过程状态（批次 B2a）。
/// <para>
/// Python node_status 里只有 <c>target_mask_card_position</c>，已在 ChaosRunState.cs
/// （<see cref="TargetMaskCardPosition"/>，reset_layer_status 保留、reset_mission_status 清回 -1）。
/// 这里的字段是 C# 把 Python 一次调用里的多步操作（点刻印槽后再读、长按卡牌后看详情页、
/// 等动画后重新识别）拆到多帧执行时需要的过程状态，Python 没有对应的 node_status 键，
/// 所以由 ResetAll 清零，ResetLayer / ResetMission 都不保留。
/// </para>
/// <para>
/// 「隔太久」用墙钟时间判断：后台抓帧循环会不断推进帧序号，两次决策之间差多少帧并不固定。
/// </para>
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// 刻印页替换模式本轮已经点过的刻印槽：0 = 还没点，1 = 刻印1，2 = 刻印2。
    /// 下一帧读到的「已有刻印描述」就是这一槽的描述。
    /// </summary>
    public int MaskEngravingSelectedSlot { get; set; }

    /// <summary>点刻印槽的时间；隔太久没回到这一页就当本轮已中断，从刻印1重新开始。</summary>
    public DateTimeOffset MaskEngravingSlotClickedAt { get; set; }

    /// <summary>面具卡牌页识别到不足 3 张面具卡时已经等待重试的次数（Python <c>for _ in range(2)</c>）。</summary>
    public int MaskCardRecognitionRetries { get; set; }

    public DateTimeOffset MaskCardRecognitionRetryAt { get; set; }

    /// <summary>归属检测：已长按、下一帧要在卡牌详情里找目标主战员头像的卡（从 0 起；-1 = 没有）。</summary>
    public int MaskCardProbePendingIndex { get; set; } = -1;

    /// <summary>长按所在的帧：只有之后的帧才是长按后的画面。</summary>
    public long MaskCardProbeFrameSequence { get; set; }

    /// <summary>最近一次长按的时间。</summary>
    public DateTimeOffset MaskCardProbeAt { get; set; }

    /// <summary>长按时识别到的面具卡张数（Python 循环的 <c>len(mask_cards)</c>）。</summary>
    public int MaskCardProbeCardCount { get; set; }

    /// <summary>本轮归属检测下一张要长按的卡（从左到右，从 0 起）。</summary>
    public int MaskCardProbeNextIndex { get; set; }

    /// <summary>
    /// 本轮归属检测已经做完（找到了，或每张都看过）。Python 每次进入处理器、位置仍是 -1 时都重新检测一遍，
    /// 所以点卡 / 刷新 / 跳过之后清掉，下一次进页面重新检测。
    /// </summary>
    public bool MaskCardProbeDone { get; set; }

    /// <summary>本轮归属检测已经开始（长按过至少一张，或已经做完）。</summary>
    public bool IsMaskCardProbeActive()
        => MaskCardProbePendingIndex >= 0 || MaskCardProbeNextIndex > 0 || MaskCardProbeDone;

    public void ResetMaskEngravingFlow()
    {
        MaskEngravingSelectedSlot = 0;
        MaskEngravingSlotClickedAt = default;
    }

    public void ResetMaskCardFlow()
    {
        MaskCardRecognitionRetries = 0;
        MaskCardRecognitionRetryAt = default;
        MaskCardProbePendingIndex = -1;
        MaskCardProbeFrameSequence = 0;
        MaskCardProbeAt = default;
        MaskCardProbeCardCount = 0;
        MaskCardProbeNextIndex = 0;
        MaskCardProbeDone = false;
    }

    /// <summary>ResetAll 调用。</summary>
    private void ResetMaskState()
    {
        ResetMaskEngravingFlow();
        ResetMaskCardFlow();
    }
}
