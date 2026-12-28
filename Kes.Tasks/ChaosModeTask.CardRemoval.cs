using Automation.Core.Configuration;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 批次 R：删卡规则（用户规则，取代 Python select_card 的移除分支）。
/// <list type="bullet">
/// <item>「移除卡牌列表」是「卡名 + 次数」，合计次数 = 这一局按列表最多删几张；删够的卡名不再删。</item>
/// <item>选卡时记下点中的卡名（<see cref="ChaosRunState.PendingRemovedCards"/>），点「移除」确认时再记账，取消不记。</item>
/// <item>商店删卡页只删列表里还没删够的卡，找不到就点「跳过 / 取消」。</item>
/// <item>事件删卡页先删列表卡；列表删够或页面上没有时，删「刷存档主战员」以外主战员的基础卡。咒术卡不删。</item>
/// </list>
/// </summary>
public sealed partial class ChaosModeTask
{
    private const string TargetMemberNameConfigKey = "刷存档主战员";

    /// <summary>选卡页左侧主战员头像（target_member_in_select_card）的识别阈值，与 Python 刷空档同排规则一致。</summary>
    private const double TargetMemberRowAvatarThreshold = 0.6;

    /// <summary>卡牌中心 y 与头像中心 y 相差不超过这个值算同一排（= 该主战员的卡）。</summary>
    private const double TargetMemberRowMaxDeltaY = 0.25;

    /// <summary>「移除卡牌列表」规整后的配额（同名合并、空白忽略）。</summary>
    private static IReadOnlyList<CountedListItem> GetRemovalQuota(ChaosModePage page)
        => ChaosCardRemovalLogic.BuildQuota(
            page.Context.Config.GetCountedList(ChaosModeConfigSchema.RemovalCardListKey));

    /// <summary>还没删够的卡名和剩余次数；<paramref name="includePending"/> 时再扣掉本次已点中、等确认的卡。</summary>
    private static IReadOnlyList<CountedListItem> GetRemainingRemovalQuota(ChaosModePage page, bool includePending)
        => ChaosCardRemovalLogic.Remaining(
            GetRemovalQuota(page),
            page.State.RemovedListCardCounts,
            includePending ? page.State.PendingRemovedCards : []);

    /// <summary>
    /// 列表里的卡本局都删够了（列表为空也算删够：合计次数 0）。
    /// 商店不再花信用点删卡；事件里含「删除 / 移除」的选项排到最后。
    /// </summary>
    private static bool IsRemovalQuotaExhausted(ChaosModePage page)
        => GetRemainingRemovalQuota(page, includePending: false).Count == 0;

    /// <summary>
    /// 移除选卡（Down 阶段）：按列表顺序，点本页还没删够的列表卡，每个卡名最多点剩余次数张。
    /// 名称匹配沿用 <see cref="ChaosShopLogic.MatchesPriorityName"/>（与原来的选卡规则相同）。
    /// </summary>
    private static async ValueTask<int> ClickRemovalListCardsAsync(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards,
        SelectCardPass pass,
        string label,
        CancellationToken cancellationToken)
    {
        var remaining = GetRemainingRemovalQuota(page, includePending: true);
        if (remaining.Count == 0)
        {
            page.Context.LogDebug($"{label}: 「移除卡牌列表」本局都已删够，本页不按列表选卡");
            return 0;
        }

        var total = 0;
        foreach (var entry in remaining)
        {
            if (page.State.CardSelectSelected >= page.State.CardSelectCount || pass.Blocked)
            {
                break;
            }

            total += await ClickCardsAsync(
                    page,
                    cards,
                    card => ChaosShopLogic.MatchesPriorityName(card.Name.Trim(), entry.Name),
                    pass,
                    isRemove: true,
                    $"{label}: 命中移除卡牌列表「{entry.Name}」（本局还可删{entry.Count}次），点击目标卡牌",
                    cancellationToken,
                    removalListName: entry.Name,
                    maxClicks: entry.Count)
                .ConfigureAwait(false);
        }

        return total;
    }

    /// <summary>
    /// 事件删卡（不是商店打开的选卡移除页）列表卡不够时：从下往上点本页可以删的基础卡
    /// （卡牌类型含「基础」，繁中「基本」）。咒术卡不删。
    /// </summary>
    private static async ValueTask<int> ClickEventRemovalBaseCardsAsync(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards,
        SelectCardPass pass,
        string label,
        string reason,
        CancellationToken cancellationToken)
    {
        if (page.State.CardSelectSelected >= page.State.CardSelectCount)
        {
            return 0;
        }

        var allowed = ResolveRemovableBaseCardFilter(page, label);
        if (allowed is null)
        {
            return 0;
        }

        return await ClickCardsAsync(
                page,
                ChaosCardFlowLogic.OrderBottomToTop(cards),
                card => IsBaseCard(page, card) && !IsHexDeckCard(card) && allowed(card),
                pass,
                isRemove: true,
                reason,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsHexDeckCard(ChaosCardInfo card)
        => card.FeatureName is "hex_in_deck" or "hex_in_deck_tw";

    /// <summary>
    /// 本页哪些基础卡可以删（返回 null = 本页的基础卡都不删）：
    /// ⚙「刷存档主战员」没配置 → 任何主战员的都可以；配置了 → 找选卡页左侧他的头像
    /// （target_member_in_select_card，区域 (0.079, 0.092)-(0.209, 0.675)，阈值 0.6），
    /// 卡牌中心 |y − 头像 y| ≤ 0.25 的是他的卡，不删；本页找不到头像（或本局没有保存头像）时本页都不删。
    /// </summary>
    private static Func<ChaosCardInfo, bool>? ResolveRemovableBaseCardFilter(
        ChaosModePage page,
        string label,
        string cardKind = "基础卡")
    {
        var targetName = page.Context.GetTaskConfig(TargetMemberNameConfigKey, string.Empty)?.Trim() ?? string.Empty;
        if (targetName.Length == 0)
        {
            page.Context.LogDebug($"{label}: 未配置刷存档主战员，任何主战员的{cardKind}都可以删");
            return static _ => true;
        }

        if (!page.State.SaveTargetMember)
        {
            page.Context.LogInfo(
                $"{label}: 本局还没有刷存档主战员「{targetName}」的头像，无法区分谁的{cardKind}，本页{cardKind}不删",
                "activity");
            return null;
        }

        var avatar = FindFeatureOne(
            page,
            TargetMemberInSelectCardFeature,
            SelectCardMemberColumnRegion,
            TargetMemberRowAvatarThreshold);
        if (avatar is null)
        {
            page.Context.LogInfo(
                $"{label}: 本页未找到刷存档主战员「{targetName}」的头像，本页{cardKind}可能是他的，不删",
                "activity");
            return null;
        }

        var avatarY = avatar.CenterY(page.Frame.Height);
        page.Context.LogInfo(
            $"{label}: 找到刷存档主战员「{targetName}」头像，相似度={avatar.Confidence:0.0000}，中心Y={avatarY:0.0000}，"
            + $"跳过同排（|Δy|≤{TargetMemberRowMaxDeltaY:0.00}）的卡",
            "activity");
        return card => Math.Abs(card.Y - avatarY) > TargetMemberRowMaxDeltaY;
    }

    /// <summary>
    /// 点了「移除」（#28 HandleRemoveAsync / #29 HandleThreeChoiceCardRemoveAsync）：把这次删掉的列表卡记到卡名下。
    /// 优先用选卡时记下的卡名；本工具没有点过卡（例如页面上的卡是游戏预先选中的）时，
    /// 看本帧金边选中的卡按同一套卡名规则匹配，最多记 <paramref name="removed"/> 张。
    /// </summary>
    private static void CreditRemovedListCards(ChaosModePage page, int removed)
    {
        var state = page.State;
        var quota = GetRemovalQuota(page);
        var credited = new List<string>();
        if (state.PendingRemovedCards.Count > 0)
        {
            credited.AddRange(state.PendingRemovedCards
                .Where(card => card.ListName.Length > 0)
                .Select(card => card.ListName));
        }
        else if (page.Context.FeatureMatcher is not null
                 && ChaosCardRemovalLogic.Remaining(quota, state.RemovedListCardCounts, []).Count > 0)
        {
            var selected = ChaosCardRecognition
                .RecognizeDeck(page.Frame, page.Recognized, page.Context.FeatureMatcher)
                .Where(card => card.Selected)
                .Take(Math.Max(1, removed));
            foreach (var card in selected)
            {
                var listName = ChaosCardRemovalLogic.MatchListName(quota, state.RemovedListCardCounts, card.Name);
                if (listName is not null)
                {
                    credited.Add(listName);
                }
            }
        }

        foreach (var listName in credited)
        {
            var done = (state.RemovedListCardCounts.TryGetValue(listName, out var count) ? count : 0) + 1;
            state.RemovedListCardCounts[listName] = done;
            var configured = quota.FirstOrDefault(item => string.Equals(item.Name, listName, StringComparison.Ordinal))?.Count ?? 0;
            page.Context.LogInfo($"移除卡牌列表「{listName}」本局已删{done}/{configured}次", "activity");
        }

        var exhausted = ChaosCardRemovalLogic.Remaining(quota, state.RemovedListCardCounts, []).Count == 0;
        if (exhausted && quota.Count > 0 && !state.RemovalListExhaustedLogged)
        {
            page.Context.LogInfo(
                $"「移除卡牌列表」本局都已删够（合计{ChaosCardRemovalLogic.TotalCount(quota)}次）：商店不再删卡，事件里含删除/移除的选项排到最后",
                "activity");
        }

        state.RemovalListExhaustedLogged = exhausted;
    }
}
