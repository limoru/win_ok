namespace Kes.Tasks;

/// <summary>Phase of the cross-frame <c>select_card</c> session (Python utils.py:1479).</summary>
public enum CardSelectPhase
{
    /// <summary>No session.</summary>
    None,

    /// <summary>Python _scroll_to_target_member_for_card_removal：先把成员列表翻到目标主战员。</summary>
    TargetScroll,

    /// <summary>首次识别（sync_visible_selected、只有一页判断）。</summary>
    Begin,

    /// <summary>按配置卡名逐页向下找（r.select-card 1/3）。</summary>
    Down,

    /// <summary>事件删卡：逐页向上找刷存档主战员以外主战员的基础卡（批次 R，原 r.select-card 2/3 的基础牌分支）。</summary>
    Up,

    /// <summary>已选够，等待后续路由点「移除 / 复制 / 闪光」或确认。</summary>
    Done
}

/// <summary>
/// 卡牌奖励、选卡、闪光效果、卡牌分配的跨帧状态（批次 F2）。
/// Python 在一次调用里 sleep + 重新 OCR；C# 稳定模式每帧只用一张截图，所以把循环变量放在这里，
/// 下一帧继续。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// Python member_status["deck"] 里的卡牌条目（卡名 → 描述），由卡牌分配写入。
    /// 冥想状态 deck["冥想"] 沿用 <see cref="MeditationCards"/>。跨层保留，新一局清空。
    /// </summary>
    public Dictionary<string, string> MemberDeckCards { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>Python handle_card_reward 的 attempt（0..2）：等刷新计数显示出来。</summary>
    public int CardRewardRetryAttempt { get; set; }

    public long CardRewardRetryFrameSequence { get; set; }

    /// <summary>Python handle_view_original 的 attempt（0..2）：等闪光特效稳定。</summary>
    public int FlashEffectRetryAttempt { get; set; }

    public long FlashEffectRetryFrameSequence { get; set; }

    public CardSelectPhase CardSelectPhase { get; set; }

    public string CardSelectAction { get; set; } = string.Empty;

    public int CardSelectCount { get; set; }

    /// <summary>Python select_card 的 selected（本次选卡已选张数）。</summary>
    public int CardSelectSelected { get; set; }

    public bool CardSelectSinglePage { get; set; }

    public int CardSelectDownScrolls { get; set; }

    public int CardSelectUpScrolls { get; set; }

    public int CardSelectTargetScrolls { get; set; }

    /// <summary>最近一次推进选卡会话的帧号；隔太久说明页面已经换过，重新开始。</summary>
    public long CardSelectFrameSequence { get; set; }

    public void ResetCardSelectSession()
    {
        CardSelectPhase = CardSelectPhase.None;
        CardSelectAction = string.Empty;
        CardSelectCount = 0;
        CardSelectSelected = 0;
        CardSelectSinglePage = false;
        CardSelectDownScrolls = 0;
        CardSelectUpScrolls = 0;
        CardSelectTargetScrolls = 0;
        CardSelectFrameSequence = 0;
    }

    public void ResetCardRewardRetry()
    {
        CardRewardRetryAttempt = 0;
        CardRewardRetryFrameSequence = 0;
    }

    public void ResetFlashEffectRetry()
    {
        FlashEffectRetryAttempt = 0;
        FlashEffectRetryFrameSequence = 0;
    }

    /// <summary>ResetAll 调用：清空本批次全部状态（含卡组）。</summary>
    private void ResetCardFlowState()
    {
        ResetCardSelectSession();
        ResetCardRewardRetry();
        ResetFlashEffectRetry();
        MemberDeckCards = new Dictionary<string, string>(StringComparer.Ordinal);
    }
}
