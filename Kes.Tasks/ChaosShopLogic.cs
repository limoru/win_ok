using System.Text.RegularExpressions;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 德朗商店和卡牌选择页的纯决策逻辑。这里不读取帧，也不执行点击。
/// </summary>
public static class ChaosShopLogic
{
    /// <summary>Python SHOP_REMOVE_CARD_LIMIT (utils.py:5337)：非专业模式下商店删卡的固定上限。</summary>
    public const int ShopRemovalLimit = 5;

    /// <summary>Python _neutral_card_limit (utils.py:361)：卡厄思模式每局最多 3 张中立牌。</summary>
    public const int NeutralCardLimit = 3;

    /// <summary>
    /// C# 已有的付费刷新配置键，对应 Python「商店刷新信用点阈值」（utils.py:5916）：
    /// 当前信用点严格大于该值才付费刷新。C# 额外约定 0 = 只用免费刷新（兼容已保存的旧配置）。
    /// </summary>
    public const string PaidRefreshCreditThresholdKey = "商店付费刷新信用点下限";

    /// <summary>Python 「商店刷新信用点阈值」默认值 (ChaosMode.py:61)，配置不是整数时也用它兜底。</summary>
    public const int DefaultPaidRefreshCreditThreshold = 300;

    // Python 顶部资源栏信用点区域与兜底点 (utils.py:337、347)。
    private const double CreditBandLeft = 0.675;
    private const double CreditBandRight = 0.815;
    private const double CreditBandTop = 0.025;
    private const double CreditBandBottom = 0.085;

    private static readonly (double X, double Y)[] CreditFallbackPoints =
    [
        (0.794, 0.054),
        (0.763, 0.054),
        (0.734, 0.053),
        (0.697, 0.054)
    ];

    private static readonly Regex RefreshCountPattern = new(@"(\d+)\s*[/／]\s*(\d+)", RegexOptions.CultureInvariant);
    private static readonly Regex ShelfNameNoisePattern = new(@"[^\u4e00-\u9fffa-zA-Z0-9]", RegexOptions.CultureInvariant);

    /// <summary>
    /// Python _get_current_credit (utils.py:331)：顶部资源栏 x 0.675–0.815、y 0.025–0.085 内
    /// 去掉首尾空白和逗号后全是数字的文字里取最靠右的；一个都没有时看 4 个固定点，取其中最大的数。
    /// 返回 null 表示区域和固定点都没读到数字（Python 此时返回 0，调用方据此决定是否再做小区域识别）。
    /// </summary>
    public static int? ReadCurrentCredit(
        IReadOnlyList<OcrTextLine> lines,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return null;
        }

        var best = (X: double.MinValue, Value: (int?)null);
        foreach (var line in lines)
        {
            var (centerX, centerY) = Center(line, frameWidth, frameHeight);
            if (centerX < CreditBandLeft || centerX > CreditBandRight
                || centerY < CreditBandTop || centerY > CreditBandBottom
                || !TryParseCreditDigits(line.Text, out var value))
            {
                continue;
            }

            // 信用点始终位于顶部资源栏最右侧的数字框；同一 x 时保留先出现的（Python 稳定排序）。
            if (best.Value is null || centerX > best.X)
            {
                best = (centerX, value);
            }
        }

        if (best.Value is not null)
        {
            return best.Value;
        }

        int? credit = null;
        foreach (var (x, y) in CreditFallbackPoints)
        {
            var line = FindLineAtPoint(lines, frameWidth, frameHeight, x, y);
            if (line is not null && TryParseCreditDigits(line.Text, out var value))
            {
                credit = Math.Max(credit ?? 0, value);
            }
        }

        return credit;
    }

    /// <summary>Python find_box_at_point (utils.py:466)：包含该点的文字框里面积最小的。</summary>
    public static OcrTextLine? FindLineAtPoint(
        IReadOnlyList<OcrTextLine> lines,
        int frameWidth,
        int frameHeight,
        double relativeX,
        double relativeY)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var pixelX = relativeX * frameWidth;
        var pixelY = relativeY * frameHeight;
        OcrTextLine? best = null;
        foreach (var line in lines)
        {
            var region = line.Region;
            if (pixelX < region.X || pixelX > region.X + region.Width
                || pixelY < region.Y || pixelY > region.Y + region.Height)
            {
                continue;
            }

            if (best is null
                || (long)region.Width * region.Height < (long)best.Region.Width * best.Region.Height)
            {
                best = line;
            }
        }

        return best;
    }

    /// <summary>Python <c>str.isdigit()</c>：非空且每个字符都是数字。</summary>
    public static bool IsAllDigits(string? text)
        => !string.IsNullOrEmpty(text) && text.All(char.IsDigit);

    /// <summary>纯数字文字转整数（兼容全角数字）；不是纯数字或超出范围返回 null。</summary>
    public static int? ParseAllDigits(string? text)
    {
        if (!IsAllDigits(text))
        {
            return null;
        }

        long value = 0;
        foreach (var character in text!)
        {
            var digit = (int)char.GetNumericValue(character);
            if (digit is < 0 or > 9)
            {
                return null;
            }

            value = (value * 10) + digit;
            if (value > int.MaxValue)
            {
                return null;
            }
        }

        return (int)value;
    }

    /// <summary>
    /// Python handle_shop 价格就近查找 (utils.py:5588)：价格框不在固定点时，在信用点图标右侧
    /// 中心 x ∈ [icon_x+0.040, icon_x+0.155]、y ∈ [icon_y−0.025, icon_y+0.025] 内、能解析出价格的
    /// 文字里从最右边往左取第一个（折扣商品的折后价在原价右边）。
    /// </summary>
    public static OcrTextLine? FindNearbyPriceLine(
        IReadOnlyList<OcrTextLine> lines,
        int frameWidth,
        int frameHeight,
        double iconX,
        double iconY)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return null;
        }

        // OrderByDescending 是稳定排序，与 Python sorted(reverse=True) 一样保留同 x 的原始顺序。
        return lines
            .OrderByDescending(line => line.Region.X)
            .FirstOrDefault(line =>
            {
                var (centerX, centerY) = Center(line, frameWidth, frameHeight);
                return centerX >= iconX + 0.040 && centerX <= iconX + 0.155
                       && centerY >= iconY - 0.025 && centerY <= iconY + 0.025
                       && ChaosModeTask.ParseDiscountedPrice(line.Text) is not null;
            });
    }

    /// <summary>
    /// Python 货架签名 (utils.py:5599)：每个商品 (序号, 名称只留汉字/字母/数字, 价格)。
    /// </summary>
    public static IReadOnlyList<string> BuildShelfSignature(
        IReadOnlyList<(int Index, string Name, int? Price)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items
            .Select(item =>
                $"{item.Index}|{ShelfNameNoisePattern.Replace(item.Name ?? string.Empty, string.Empty)}|{item.Price?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "None"}")
            .ToArray();
    }

    /// <summary>
    /// Python utils.py:5604：没有上次签名、商品数变了、或逐个比对 ≥ 2 个商品不同时，视为换了货架。
    /// 只差 1 个商品时不算（Python 原样行为：买走一件不重置）。
    /// </summary>
    public static bool IsShelfChanged(
        IReadOnlyList<string>? previous,
        IReadOnlyList<string> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (previous is null || previous.Count != current.Count)
        {
            return true;
        }

        var differences = 0;
        for (var index = 0; index < current.Count; index++)
        {
            if (!string.Equals(previous[index], current[index], StringComparison.Ordinal))
            {
                differences++;
            }
        }

        return differences >= 2;
    }

    /// <summary>Python 剩余刷新次数 <c>(\d+)\s*[/／]\s*(\d+)</c> (utils.py:5903)。</summary>
    public static bool TryParseRefreshCount(string? text, out int remaining, out int total)
    {
        remaining = 0;
        total = 0;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var match = RefreshCountPattern.Match(text);
        if (!match.Success
            || ParseAllDigits(match.Groups[1].Value) is not int parsedRemaining
            || ParseAllDigits(match.Groups[2].Value) is not int parsedTotal)
        {
            return false;
        }

        remaining = parsedRemaining;
        total = parsedTotal;
        return true;
    }

    // 独特装备规则只在 ChaosEquipmentLogic / ChaosEquipmentCatalog 里实现一份（批次 B1）。
    // 下面几个入口保留给商店代码和 ChaosShopParityTests，只做转调，避免两份实现各自演变。

    /// <summary>Python get_equipment_rarity (utils.py:228)。</summary>
    public static string? EquipmentRarity(string? name, ChaosEquipmentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.GetRarity(name);
    }

    /// <summary>Python _is_unique_equipment (utils.py:2730)。</summary>
    public static bool IsUniqueEquipment(string? name, string? quality, ChaosEquipmentCatalog catalog)
        => ChaosEquipmentLogic.IsUniqueEquipment(name, quality, catalog);

    /// <summary>Python _held_unique_slots (utils.py:2750)。</summary>
    public static IReadOnlySet<int> HeldUniqueSlots(
        IReadOnlyList<string> equipmentNames,
        IReadOnlyList<string> equipmentQualities,
        ChaosEquipmentCatalog catalog)
        => ChaosEquipmentLogic.HeldUniqueSlots(equipmentNames, equipmentQualities, catalog).ToHashSet();

    /// <summary>Python _equipment_priority (utils.py:2709)。</summary>
    public static IReadOnlyList<string> EffectiveEquipmentPriority(
        int slot,
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        IReadOnlyList<string> equipmentNames,
        IReadOnlyList<string> equipmentQualities,
        ChaosEquipmentCatalog catalog)
        => ChaosEquipmentLogic.EffectivePriority(rawPriorities, slot, equipmentNames, equipmentQualities, catalog);

    /// <summary>Python _shop_unique_block_reason (utils.py:2690)。返回空串表示不限制。</summary>
    public static string ShopUniqueBlockReason(
        string itemName,
        IReadOnlyList<IReadOnlyList<string>> rawPriorities,
        IReadOnlyList<string> equipmentNames,
        IReadOnlyList<string> equipmentQualities,
        ChaosEquipmentCatalog catalog)
        => ChaosEquipmentLogic.ShopUniqueBlockReason(
            equipmentNames,
            equipmentQualities,
            itemName,
            rawPriorities,
            catalog);

    private static bool TryParseCreditDigits(string? text, out int value)
    {
        var parsed = ParseAllDigits((text ?? string.Empty).Trim().Replace(",", string.Empty, StringComparison.Ordinal));
        value = parsed ?? 0;
        return parsed is not null;
    }

    private static (double X, double Y) Center(OcrTextLine line, int frameWidth, int frameHeight)
        => ((line.Region.X + (line.Region.Width / 2d)) / frameWidth,
            (line.Region.Y + (line.Region.Height / 2d)) / frameHeight);

    public static IReadOnlySet<int> BindCardTypeIndexes(
        IReadOnlyList<FeatureBox> creditIcons,
        IReadOnlyList<FeatureBox> cardTypeFeatures,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(creditIcons);
        ArgumentNullException.ThrowIfNull(cardTypeFeatures);
        if (creditIcons.Count == 0 || frameWidth <= 0 || frameHeight <= 0)
        {
            return new HashSet<int>();
        }

        // Python handle_shop (utils.py:5471-5485)：按像素中心距离绑定最近的信用点图标
        // （相对坐标距离在 16:9 画面上会把纵向距离放大，和 Python 选出的图标可能不同）。
        var indexes = new HashSet<int>();
        foreach (var feature in cardTypeFeatures)
        {
            var featureX = feature.X + (feature.Width / 2d);
            var featureY = feature.Y + (feature.Height / 2d);
            var closestIndex = Enumerable.Range(0, creditIcons.Count)
                .OrderBy(index => Math.Pow(creditIcons[index].X + (creditIcons[index].Width / 2d) - featureX, 2)
                                  + Math.Pow(creditIcons[index].Y + (creditIcons[index].Height / 2d) - featureY, 2))
                .First();
            indexes.Add(closestIndex);
        }

        return indexes;
    }

    public static string? MatchCardPriority(
        string? itemName,
        IReadOnlyList<string> cardPriority)
    {
        ArgumentNullException.ThrowIfNull(cardPriority);
        var candidate = itemName?.Trim() ?? string.Empty;
        if (candidate.Length == 0)
        {
            return null;
        }

        return cardPriority.FirstOrDefault(
                   name => !string.IsNullOrWhiteSpace(name)
                           && (candidate.Contains(name, StringComparison.Ordinal)
                               || name.Contains(candidate, StringComparison.Ordinal)))
               // 卡名容错：精确都没命中时，4 字以上的配置名允许 OCR 错一个字（见 ContainsWithOneSubstitution）。
               ?? cardPriority.FirstOrDefault(
                   name => !string.IsNullOrWhiteSpace(name)
                           && IsFuzzyNameMatch(candidate, name.Trim()));
    }

    public static bool IsNeutralLimitReached(int neutralCardCount)
        => neutralCardCount >= NeutralCardLimit;

    public static IReadOnlyList<int> SelectCardIndexes(
        IReadOnlyList<ChaosCardInfo> cards,
        IReadOnlyList<string> priority,
        int count,
        bool isRemoveAction,
        bool preferBaseCards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(priority);
        if (cards.Count == 0 || count <= 0)
        {
            return Array.Empty<int>();
        }

        var targetCount = Math.Min(count, cards.Count);
        var selected = SelectPriorityCardIndexes(cards, priority, targetCount).ToList();
        var used = selected.ToHashSet();

        if (isRemoveAction && selected.Count < targetCount)
        {
            SelectFallback(
                cards,
                selected,
                used,
                targetCount,
                card => card.Type.Contains("咒术", StringComparison.Ordinal)
                        || card.Type.Contains("诅咒", StringComparison.Ordinal));
        }

        if (isRemoveAction && preferBaseCards && selected.Count < targetCount)
        {
            SelectFallback(
                cards,
                selected,
                used,
                targetCount,
                card => card.Type.Contains("基础", StringComparison.Ordinal));
        }

        if (selected.Count < targetCount)
        {
            SelectFallback(cards, selected, used, targetCount, _ => true);
        }

        return selected;
    }

    public static IReadOnlyList<int> SelectPriorityCardIndexes(
        IReadOnlyList<ChaosCardInfo> cards,
        IReadOnlyList<string> priority,
        int count)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(priority);
        if (cards.Count == 0 || count <= 0)
        {
            return Array.Empty<int>();
        }

        var targetCount = Math.Min(count, cards.Count);
        var selected = new List<int>(targetCount);
        var used = new HashSet<int>();
        foreach (var target in priority.Where(name => !string.IsNullOrWhiteSpace(name)))
        {
            for (var index = 0; index < cards.Count && selected.Count < targetCount; index++)
            {
                if (used.Contains(index))
                {
                    continue;
                }

                var cardName = cards[index].Name.Trim();
                if (!MatchesPriorityName(cardName, target))
                {
                    continue;
                }

                selected.Add(index);
                used.Add(index);
            }
        }

        return selected;
    }

    /// <summary>
    /// Whether an OCR card name refers to a configured priority entry.
    ///
    /// The configuration is read as: whitespace separates tokens, and every token is a
    /// contiguous run of characters that must appear **whole** inside the OCR name. A single
    /// character is never used as evidence.
    ///
    /// That rule exists because OCR regularly returns fragments: a card read as "之" used to
    /// match the configured entry "水之伞" through plain containment, and the bot destroyed a
    /// card the user never listed. Writing "展开极光 200%" in the configuration makes
    /// "展开极光" its own token; "展开极光200%" without a space is one indivisible token and
    /// will not match a plain "展开极光" read.
    /// </summary>
    internal static bool MatchesPriorityName(string cardName, string target)
    {
        if (string.IsNullOrWhiteSpace(cardName) || string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        foreach (var token in target.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            // Single characters carry no identity: they are OCR noise far more often than names.
            if (token.Length < 2)
            {
                continue;
            }

            if (cardName.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // 卡名容错（用户 2026-12-30 同意）：OCR 把一个字认错时（「卡牌复制」→「朱牌复制」这类），
        // 4 个字以上的配置词允许正好一个字不同（只算替换，不算增删，避免「缕光芒」/「一缕光芒」这类互相包含的卡混淆）。
        foreach (var token in target.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsFuzzyNameMatch(cardName, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 卡名容错：错一个字算命中，但 OCR 读到的如果正好是另一个只差一个字的真实卡名 / 装备名
    /// （黑云剑一式 对 黑云剑三式，见 <see cref="ChaosKnownNames"/>），那是另一张卡，不算。
    /// </summary>
    internal static bool IsFuzzyNameMatch(string text, string token)
        => ContainsWithOneSubstitution(text, token)
           && !ChaosKnownNames.ContainsConfusableName(text, token);

    /// <summary>容错匹配的最短配置词长度：短于这个长度的卡名错一个字就可能是另一张卡。</summary>
    internal const int FuzzyNameMinimumLength = 4;

    /// <summary>
    /// <paramref name="text"/> 里有一段和 <paramref name="token"/> 等长、正好一个字不同的连续文字
    /// （token 至少 <see cref="FuzzyNameMinimumLength"/> 个字；完全相同不算，交给精确匹配）。
    /// </summary>
    internal static bool ContainsWithOneSubstitution(string text, string token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)
            || token.Length < FuzzyNameMinimumLength || text.Length < token.Length)
        {
            return false;
        }

        for (var start = 0; start + token.Length <= text.Length; start++)
        {
            var differences = 0;
            for (var offset = 0; offset < token.Length && differences <= 1; offset++)
            {
                if (text[start + offset] != token[offset])
                {
                    differences++;
                }
            }

            if (differences == 1)
            {
                return true;
            }
        }

        return false;
    }

    private static readonly char[] TokenSeparators = [' ', '\t', '\u3000', '\n', '\r'];

    public static IReadOnlyList<int> SelectFallbackCardIndexes(
        IReadOnlyList<ChaosCardInfo> cards,
        int count,
        bool preferBaseCards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (cards.Count == 0 || count <= 0)
        {
            return Array.Empty<int>();
        }

        var targetCount = Math.Min(count, cards.Count);
        var selected = new List<int>(targetCount);
        var used = new HashSet<int>();
        SelectFallback(
            cards,
            selected,
            used,
            targetCount,
            card => card.Type.Contains("咒术", StringComparison.Ordinal)
                    || card.Type.Contains("诅咒", StringComparison.Ordinal));
        if (preferBaseCards && selected.Count < targetCount)
        {
            SelectFallback(
                cards,
                selected,
                used,
                targetCount,
                card => card.Type.Contains("基础", StringComparison.Ordinal));
        }

        if (selected.Count < targetCount)
        {
            SelectFallback(cards, selected, used, targetCount, _ => true);
        }

        return selected;
    }

    private static void SelectFallback(
        IReadOnlyList<ChaosCardInfo> cards,
        List<int> selected,
        HashSet<int> used,
        int targetCount,
        Func<ChaosCardInfo, bool> predicate)
    {
        foreach (var index in Enumerable.Range(0, cards.Count)
                     .Where(index => !used.Contains(index) && predicate(cards[index]))
                     .OrderByDescending(index => cards[index].Y)
                     .ThenByDescending(index => cards[index].X))
        {
            selected.Add(index);
            used.Add(index);
            if (selected.Count >= targetCount)
            {
                return;
            }
        }
    }
}