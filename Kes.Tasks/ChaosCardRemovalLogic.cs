using Automation.Core.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 批次 R：「移除卡牌列表」（卡名 + 次数）的配额计算（用户规则，Python 没有）。
/// 卡名匹配沿用选卡的整词规则 <see cref="ChaosShopLogic.MatchesPriorityName"/>。
/// </summary>
public static class ChaosCardRemovalLogic
{
    /// <summary>同名（去首尾空白后）合并次数，按卡名第一次出现的顺序；空白卡名忽略。</summary>
    public static IReadOnlyList<CountedListItem> BuildQuota(IEnumerable<CountedListItem> items)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var name = item.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                continue;
            }

            if (!counts.TryGetValue(name, out var existing))
            {
                order.Add(name);
                existing = 0;
            }

            counts[name] = existing + Math.Max(CountedListValue.MinimumCount, item.Count);
        }

        return order.Select(name => new CountedListItem(name, counts[name])).ToArray();
    }

    /// <summary>合计次数 = 这一局按列表最多删几张。</summary>
    public static int TotalCount(IReadOnlyList<CountedListItem> quota)
        => quota.Sum(item => item.Count);

    /// <summary>
    /// 还没删够的卡名和剩余次数（扣掉本局已删次数和本次已点中、等确认的次数），按列表顺序。
    /// </summary>
    public static IReadOnlyList<CountedListItem> Remaining(
        IReadOnlyList<CountedListItem> quota,
        IReadOnlyDictionary<string, int> removed,
        IEnumerable<PendingRemovedCard> pending)
    {
        var pendingByName = pending
            .Where(card => card.ListName.Length > 0)
            .GroupBy(card => card.ListName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return quota
            .Select(item => item with
            {
                Count = item.Count
                        - (removed.TryGetValue(item.Name, out var done) ? done : 0)
                        - (pendingByName.TryGetValue(item.Name, out var waiting) ? waiting : 0)
            })
            .Where(item => item.Count > 0)
            .ToArray();
    }

    /// <summary>
    /// OCR 卡名算在列表哪个卡名下：先找还没删够的，都删够了再找已删够的（照样记账，次数只会更多）；
    /// 都不匹配返回 null。
    /// </summary>
    public static string? MatchListName(
        IReadOnlyList<CountedListItem> quota,
        IReadOnlyDictionary<string, int> removed,
        string cardName)
    {
        var name = cardName?.Trim() ?? string.Empty;
        var matches = quota
            .Where(item => ChaosShopLogic.MatchesPriorityName(name, item.Name))
            .ToArray();
        return matches
                   .FirstOrDefault(item => (removed.TryGetValue(item.Name, out var done) ? done : 0) < item.Count)
                   ?.Name
               ?? matches.FirstOrDefault()?.Name;
    }
}
