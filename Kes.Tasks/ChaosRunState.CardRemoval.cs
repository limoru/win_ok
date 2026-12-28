namespace Kes.Tasks;

/// <summary>
/// 本次移除选卡点中、等「移除」确认的一张卡：OCR 卡名，以及它算在「移除卡牌列表」哪个卡名下
/// （不是列表里的卡，例如事件删卡兜底删的基础卡，为空）。
/// </summary>
public readonly record struct PendingRemovedCard(string CardName, string ListName);

/// <summary>
/// 批次 R：「移除卡牌列表」按卡名记次数（用户规则，Python 没有）。
/// 选卡时把点中的卡记进 <see cref="PendingRemovedCards"/>，点「移除」确认时再记到
/// <see cref="RemovedListCardCounts"/>；中途取消就清掉、不记。
/// 已删次数与 <see cref="RemovedCardCount"/> 的语义一致：换层保留，新一局清零。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>本局按「移除卡牌列表」卡名记的已删次数（商店、事件选卡移除页、三选一移除都算）。</summary>
    public Dictionary<string, int> RemovedListCardCounts { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>本次移除选卡点中的卡（按点击顺序），和 <see cref="PendingRemovedCardCount"/> 同生命周期。</summary>
    public List<PendingRemovedCard> PendingRemovedCards { get; private set; } = [];

    /// <summary>这一局「移除卡牌列表」都删够的状态（只用于状态变化时写一次日志）。</summary>
    public bool RemovalListExhaustedLogged { get; set; }

    /// <summary>
    /// 事件删卡页翻完都没有可删的卡、也没有「跳过 / 取消」的次数。第一次只等待（可能是按钮这一帧没认出来），
    /// 选卡会话重新开始后仍是这样，就兜底删一张刷存档主战员以外主战员的卡（用户决定）。
    /// </summary>
    public int EventRemovalNoExitStrikes { get; set; }

    /// <summary>选卡取消或等待超时：待移除张数和卡名一起清掉，这次不记账。</summary>
    public void ClearPendingRemoval()
    {
        PendingRemovedCardCount = 0;
        PendingRemovedCards.Clear();
    }

    private CardRemovalSnapshot CaptureCardRemovalState()
        => new(
            new Dictionary<string, int>(RemovedListCardCounts, StringComparer.Ordinal),
            [.. PendingRemovedCards],
            RemovalListExhaustedLogged);

    private void RestoreCardRemovalState(CardRemovalSnapshot keep)
    {
        RemovedListCardCounts = keep.RemovedListCardCounts;
        PendingRemovedCards = keep.PendingRemovedCards;
        RemovalListExhaustedLogged = keep.RemovalListExhaustedLogged;
    }

    /// <summary>ResetAll 调用：新一局清零。</summary>
    private void ResetCardRemovalState()
    {
        RemovedListCardCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        PendingRemovedCards = [];
        RemovalListExhaustedLogged = false;
        EventRemovalNoExitStrikes = 0;
    }

    private readonly record struct CardRemovalSnapshot(
        Dictionary<string, int> RemovedListCardCounts,
        List<PendingRemovedCard> PendingRemovedCards,
        bool RemovalListExhaustedLogged);
}
