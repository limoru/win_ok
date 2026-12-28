using System.Text.RegularExpressions;

namespace Kes.Tasks;

/// <summary>
/// 卡牌奖励、选卡、闪光效果的纯规则（批次 F2）。不读帧、不点击，便于单测。
/// </summary>
public static class ChaosCardFlowLogic
{
    /// <summary>Python handle_card_reward 刷新计数：整段文字是「一位数字 / 3」（可有空格）。</summary>
    private static readonly Regex RefreshCounterPattern = new(
        @"^\s*(\d)\s*/\s*3\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Python _get_card_reward_priority (utils.py:105)：卡牌奖励优先级，「刷初始卡牌」非空时放到最前面，
    /// 列表里与它相同的项去掉。卡牌奖励、卡牌分配、商店卡牌共用这一份优先级。
    /// </summary>
    public static IReadOnlyList<string> BuildCardRewardPriority(
        IReadOnlyList<string> rewardList,
        string? initialCardName)
    {
        ArgumentNullException.ThrowIfNull(rewardList);
        var initial = initialCardName?.Trim() ?? string.Empty;
        if (initial.Length == 0)
        {
            return rewardList;
        }

        return [initial, .. rewardList.Where(name => !string.Equals(name, initial, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Python handle_card_reward (utils.py:2402-2416)：逐个优先级名（从前往后），找第一张满足
    /// 「配置名非空、卡名包含配置名、编辑距离 ≤ 1」的卡（同时满足取最左边的）。
    /// </summary>
    public static (ChaosCardInfo Card, string Priority)? ChooseRewardCard(
        IReadOnlyList<ChaosCardInfo> cards,
        IReadOnlyList<string> priority)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(priority);
        foreach (var name in priority)
        {
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            foreach (var card in cards)
            {
                if (card.Name.Contains(name, StringComparison.Ordinal)
                    && EditDistanceWithin(name, card.Name, 1))
                {
                    return (card, name);
                }
            }
        }

        return null;
    }

    /// <summary>Python _edit_distance：两个字符串的编辑距离是否 ≤ maxDistance。</summary>
    public static bool EditDistanceWithin(string first, string second, int maxDistance)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (Math.Abs(first.Length - second.Length) > maxDistance)
        {
            return false;
        }

        if (first.Length == 0 || second.Length == 0)
        {
            return Math.Max(first.Length, second.Length) <= maxDistance;
        }

        var previous = new int[second.Length + 1];
        var current = new int[second.Length + 1];
        for (var column = 0; column <= second.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= first.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= second.Length; column++)
            {
                var cost = first[row - 1] == second[column - 1] ? 0 : 1;
                current[column] = Math.Min(
                    Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[second.Length] <= maxDistance;
    }

    /// <summary>
    /// Python _matching_meditation_card_names (utils.py:2920)：返回和页面上某张卡匹配的冥想配置名。
    /// 匹配 = 卡名（去首尾空白）非空，卡名和配置名有一个包含另一个，且编辑距离 ≤ 1。
    /// </summary>
    public static IReadOnlyList<string> MatchingMeditationCardNames(
        IEnumerable<string> configuredNames,
        IReadOnlyList<ChaosCardInfo> cards)
    {
        ArgumentNullException.ThrowIfNull(configuredNames);
        ArgumentNullException.ThrowIfNull(cards);
        var matched = new List<string>();
        foreach (var configured in configuredNames)
        {
            foreach (var card in cards)
            {
                var recognized = card.Name.Trim();
                if (recognized.Length > 0
                    && (configured.Contains(recognized, StringComparison.Ordinal)
                        || recognized.Contains(configured, StringComparison.Ordinal))
                    && EditDistanceWithin(configured, recognized, 1))
                {
                    matched.Add(configured);
                    break;
                }
            }
        }

        return matched;
    }

    /// <summary>
    /// Python select_card filter_flash_priority_cards (utils.py:1514-1524)：「卡名：:描述」里按顺序出现
    /// 某个闪光优先级项（去首尾空白后非空）就返回该项，否则 null。这里只去首尾空白，
    /// 和 handle_view_original 去掉全部空白不同（Python 两处写法不同，照抄）。
    /// </summary>
    public static string? MatchFlashPriorityKeyword(ChaosCardInfo card, IReadOnlyList<string> flashPriority)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(flashPriority);
        var combined = $"{card.Name}：:{card.Description}";
        foreach (var keyword in flashPriority)
        {
            var trimmed = keyword?.Trim() ?? string.Empty;
            if (trimmed.Length > 0 && ChaosCardRecognition.IsSubsequence(trimmed, combined))
            {
                return trimmed;
            }
        }

        return null;
    }

    /// <summary>Python select_card「从下往上」：卡名中心 y 从大到小，同一高度 x 从大到小。</summary>
    public static IReadOnlyList<ChaosCardInfo> OrderBottomToTop(IEnumerable<ChaosCardInfo> cards)
        => cards.OrderByDescending(card => card.Y).ThenByDescending(card => card.X).ToArray();

    /// <summary>Python handle_card_reward (utils.py:2432)：解析「n/3」刷新计数。</summary>
    public static bool TryParseRefreshCounter(string? text, out int remaining)
    {
        remaining = 0;
        if (text is null)
        {
            return false;
        }

        var match = RefreshCounterPattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        remaining = (int)char.GetNumericValue(match.Groups[1].Value[0]);
        return remaining >= 0;
    }
}
