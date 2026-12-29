using System.Text.RegularExpressions;

namespace Kes.Tasks;

/// <summary>事件选项获得的东西里，刷取需要的是哪一类。</summary>
public enum EventOptionNeedKind
{
    /// <summary>获得的装备命中生效的「装备1/2/3号位优先级」。</summary>
    Equipment,

    /// <summary>「获得…卡牌[名称]」的卡名命中「奖励页卡牌列表」。</summary>
    Card,

    /// <summary>「赋予…闪光」，并且选项文字命中「闪光优先级」。</summary>
    Flash
}

/// <summary>
/// 被拉黑词命中、但获得的东西是刷取需要的事件选项：需要的是什么（<see cref="Name"/>）、
/// 命中的是哪一项设置（<see cref="MatchedPriority"/>）。
/// </summary>
public sealed record EventOptionFarmingNeed(EventOptionNeedKind Kind, string Name, string MatchedPriority)
{
    /// <summary>日志用：装备「森林回声」/ 卡牌「夺取的果实」/ 闪光「…」。</summary>
    public string Describe()
        => Kind switch
        {
            EventOptionNeedKind.Equipment => $"装备「{Name}」",
            EventOptionNeedKind.Card => $"卡牌「{Name}」",
            _ => $"闪光「{Name}」"
        };
}

/// <summary>
/// 事件选项描述的规则判断（纯文字，不看画面）。
/// </summary>
public static class ChaosEventOptionRules
{
    // 有意差异（实机 2026-12-28 23:28，用户 2026-12-29 更正；Python 没有）：被「拉黑任务」命中的选项，
    // 只有它获得的东西是刷取需要的才不过滤（「因为获得某种东西而必须强制获得咒术卡牌的事件，如果这个东西是
    // 刷取需要的，就无视拉黑属性获得」）。只认下面三种写法（简繁字形都认），关键词必须在同一个分句里
    // （中间不能隔着逗号、句号、分号、感叹号）：
    //   1. 装备：「获得 … 装备」。方括号里的装备名（「获得装备[森林回声]」）或「获得」所在分句里的文字
    //      和生效的装备优先级关键词做子序列匹配（与事件页装备优先级同样的匹配方式）。
    //      「随机获得稀有~传说装备」这种没有具体装备名的不算需要。
    //   2. 卡牌：「获得 … 卡牌[名称]」。卡名按奖励页的匹配方式（互相包含）和「奖励页卡牌列表」比较。
    //      紧跟在「咒术卡牌」后面的方括号名字（「强制获得咒术卡牌[污染征兆]」）是被强制塞进来的咒术卡本身，不算获得的东西。
    //      OCR 常丢右括号，所以只要求有左括号和至少一个字。
    //   3. 闪光：「赋予 … 闪光」，选项文字命中「闪光优先级」某一项（子序列，去掉空白；一般不会命中）。
    private const string SameClause = @"[^，,。；;！!]*?";

    private static readonly char[] ClauseBreaks = ['，', ',', '。', '；', ';', '！', '!'];

    private static readonly Regex EquipmentGainPattern = new(
        $"(获得|獲得){SameClause}(装备|裝備)(\\s*[\\[【](?<name>[^\\]】，,。；;！!]+))?",
        RegexOptions.CultureInvariant);

    private static readonly Regex FlashGrantPattern = new(
        $"(赋予|賦予){SameClause}(闪光|閃光)",
        RegexOptions.CultureInvariant);

    private static readonly Regex NamedCardGainPattern = new(
        $"(获得|獲得)(?<before>{SameClause})(卡牌|卡片)\\s*[\\[【](?<name>[^\\]】，,。；;！!]+)",
        RegexOptions.CultureInvariant);

    private static readonly string[] CurseCardWords = ["咒术", "咒術"];
    private static readonly string[] RandomWords = ["随机", "隨機"];

    /// <summary>
    /// 被拉黑的选项获得的东西里刷取需要的那一样（先看装备，再看卡牌，最后看闪光）；null = 不需要，照常拉黑。
    /// </summary>
    /// <param name="equipmentPriority">生效的装备 1、2、3 号位优先级（按顺序拼在一起）。</param>
    /// <param name="rewardCardList">⚙「奖励页卡牌列表」。</param>
    /// <param name="flashPriority">⚙「闪光优先级」。</param>
    public static EventOptionFarmingNeed? FindFarmingNeed(
        string? description,
        IEnumerable<string> equipmentPriority,
        IReadOnlyList<string> rewardCardList,
        IReadOnlyList<string> flashPriority)
    {
        ArgumentNullException.ThrowIfNull(equipmentPriority);
        ArgumentNullException.ThrowIfNull(rewardCardList);
        ArgumentNullException.ThrowIfNull(flashPriority);
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        return FindNeededEquipment(description, equipmentPriority)
               ?? FindNeededCard(description, rewardCardList)
               ?? FindNeededFlash(description, flashPriority);
    }

    /// <summary>
    /// 「获得…卡牌[名称]」里获得的卡名（按出现顺序）。紧跟在「咒术卡牌」后面的名字是强制塞进来的咒术卡，不算。
    /// </summary>
    public static IReadOnlyList<string> GainedCardNames(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return [];
        }

        var names = new List<string>();
        foreach (Match match in NamedCardGainPattern.Matches(description))
        {
            var before = match.Groups["before"].Value.TrimEnd();
            if (CurseCardWords.Any(word => before.EndsWith(word, StringComparison.Ordinal)))
            {
                continue;
            }

            var name = match.Groups["name"].Value.Trim();
            if (name.Length > 0)
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>选项是不是「赋予…闪光」。</summary>
    public static bool GrantsFlash(string? description)
        => !string.IsNullOrWhiteSpace(description) && FlashGrantPattern.IsMatch(description);

    /// <summary>
    /// 在无视拉黑留下来的选项里，按「奖励页卡牌列表」的顺序找获得这张卡的选项，没有再按「闪光优先级」的顺序找
    /// 「赋予…闪光」的选项；同一项从左到右取第一个。返回下标，-1 表示没有。
    /// </summary>
    public static int FindNeededCardOrFlashOption(
        IReadOnlyList<string> descriptions,
        IReadOnlyList<string> rewardCardList,
        IReadOnlyList<string> flashPriority,
        out EventOptionFarmingNeed? need)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        ArgumentNullException.ThrowIfNull(rewardCardList);
        ArgumentNullException.ThrowIfNull(flashPriority);
        foreach (var entry in rewardCardList.Where(entry => !string.IsNullOrWhiteSpace(entry)))
        {
            for (var index = 0; index < descriptions.Count; index++)
            {
                var name = GainedCardNames(descriptions[index])
                    .FirstOrDefault(card => ChaosShopLogic.MatchCardPriority(card, [entry]) is not null);
                if (name is not null)
                {
                    need = new EventOptionFarmingNeed(EventOptionNeedKind.Card, name, entry.Trim());
                    return index;
                }
            }
        }

        foreach (var keyword in NormalizeFlashPriority(flashPriority))
        {
            for (var index = 0; index < descriptions.Count; index++)
            {
                if (GrantsFlash(descriptions[index])
                    && ChaosCardRecognition.IsSubsequence(keyword, descriptions[index]))
                {
                    need = new EventOptionFarmingNeed(EventOptionNeedKind.Flash, keyword, keyword);
                    return index;
                }
            }
        }

        need = null;
        return -1;
    }

    /// <summary>
    /// Python utils.py:4289-4296：逐个关键词（从前往后），每个关键词从左到右找描述以它为子序列的选项。
    /// 空白关键词被跳过（有意差异：Python 的空字符串会直接选中最左边的选项）。返回下标，-1 表示没有。
    /// 按关键词顺序找，所以「装备优先级 + 任务优先级」拼成一个列表找，和先找装备优先级、没有再找任务优先级结果相同。
    /// </summary>
    public static int FindByPriority(
        IReadOnlyList<string> descriptions,
        IEnumerable<string> priorities,
        out string matchedKeyword)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        ArgumentNullException.ThrowIfNull(priorities);
        foreach (var keyword in priorities.Where(keyword => !string.IsNullOrWhiteSpace(keyword)))
        {
            for (var index = 0; index < descriptions.Count; index++)
            {
                if (ChaosCardRecognition.IsSubsequence(keyword, descriptions[index]))
                {
                    matchedKeyword = keyword;
                    return index;
                }
            }
        }

        matchedKeyword = string.Empty;
        return -1;
    }

    private static EventOptionFarmingNeed? FindNeededEquipment(string description, IEnumerable<string> equipmentPriority)
    {
        var gains = EquipmentGainTexts(description).ToArray();
        if (gains.Length == 0)
        {
            return null;
        }

        foreach (var keyword in equipmentPriority.Where(keyword => !string.IsNullOrWhiteSpace(keyword)))
        {
            foreach (var (text, named) in gains)
            {
                if (ChaosCardRecognition.IsSubsequence(keyword, text))
                {
                    return new EventOptionFarmingNeed(EventOptionNeedKind.Equipment, named ? text : keyword.Trim(), keyword.Trim());
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 「获得…装备」获得的装备：有方括号时是方括号里的装备名；没有方括号时是从「获得」到分句末尾的文字
    /// （「获得森林回声装备」「获得装备森林回声」）。分句里有「随机」又没有装备名的（「随机获得稀有~传说装备」）跳过。
    /// </summary>
    private static IEnumerable<(string Text, bool Named)> EquipmentGainTexts(string description)
    {
        foreach (Match match in EquipmentGainPattern.Matches(description))
        {
            var name = match.Groups["name"];
            if (name.Success && name.Value.Trim().Length > 0)
            {
                yield return (name.Value.Trim(), true);
                continue;
            }

            var clauseStart = description.LastIndexOfAny(ClauseBreaks, match.Index) + 1;
            var clauseEnd = description.IndexOfAny(ClauseBreaks, match.Index);
            if (clauseEnd < 0)
            {
                clauseEnd = description.Length;
            }

            var clause = description[clauseStart..clauseEnd];
            if (RandomWords.Any(word => clause.Contains(word, StringComparison.Ordinal)))
            {
                continue;
            }

            yield return (description[match.Index..clauseEnd], false);
        }
    }

    private static EventOptionFarmingNeed? FindNeededCard(string description, IReadOnlyList<string> rewardCardList)
    {
        foreach (var name in GainedCardNames(description))
        {
            var matched = ChaosShopLogic.MatchCardPriority(name, rewardCardList);
            if (matched is not null)
            {
                return new EventOptionFarmingNeed(EventOptionNeedKind.Card, name, matched.Trim());
            }
        }

        return null;
    }

    private static EventOptionFarmingNeed? FindNeededFlash(string description, IReadOnlyList<string> flashPriority)
    {
        if (!GrantsFlash(description))
        {
            return null;
        }

        var keyword = NormalizeFlashPriority(flashPriority)
            .FirstOrDefault(keyword => ChaosCardRecognition.IsSubsequence(keyword, description));
        return keyword is null ? null : new EventOptionFarmingNeed(EventOptionNeedKind.Flash, keyword, keyword);
    }

    /// <summary>闪光优先级去掉全部空白后非空的项（同闪光效果页 <see cref="ChaosCardRecognition.MatchesFlashPriority"/>）。</summary>
    private static IEnumerable<string> NormalizeFlashPriority(IReadOnlyList<string> flashPriority)
        => flashPriority
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Select(keyword => string.Concat(keyword.Where(character => !char.IsWhiteSpace(character))))
            .Where(keyword => keyword.Length > 0);
}
