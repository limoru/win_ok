using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 卡名容错的保护名单：卡牌词典（card_dictionary.json，含闪光版本的基础名）和装备词典里的名字（4 字以上）。
/// 容错规则允许配置名错一个字（<see cref="ChaosShopLogic.ContainsWithOneSubstitution"/>），但有些真实存在的卡 /
/// 装备本来就只差一个字（黑云剑一式 / 黑云剑三式、黑云奥义：残 / 灭 / 诛、恶木枝桠 / 神木枝桠、净化之枪 / 净化之火……）。
/// OCR 读到的正是这样一个「只差一个字的另一个真名」时，容错不能算命中，否则会把列表外的卡当成目标卡。
/// 2026-12-30 按 12-28/29 三次实机日志核对：词典 462 个 4 字以上的名字里有 12 对会被容错混淆。
/// 读词典失败时名单为空（容错照旧，只少了这层保护）。
/// </summary>
internal static partial class ChaosKnownNames
{
    /// <summary>
    /// 词典里没有、但实机日志里稳定读到过的真实名字（12-29：「未命中闪光优先级，随机选择「循环之刃」」、
    /// 商店商品「致命射击」），分别和词典里的「循环之环」「致命一击」只差一个字。
    /// </summary>
    private static readonly string[] Supplement = ["循环之刃", "致命射击"];

    private static readonly Lazy<string[]> Names = new(() => Load(ChaosFeatureAssets.GetDefaultPath()));

    private static readonly ConcurrentDictionary<string, string[]> ConfusableCache = new(StringComparer.Ordinal);

    /// <summary>
    /// <paramref name="text"/> 里是否完整出现了一个和 <paramref name="token"/> 等长、正好差一个字的已知真名
    /// （出现了就说明 OCR 读到的是那张卡，不是 token 读错了一个字）。
    /// </summary>
    internal static bool ContainsConfusableName(string text, string token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token))
        {
            return false;
        }

        foreach (var other in ConfusableCache.GetOrAdd(token, FindConfusables))
        {
            if (text.Contains(other, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> All => Names.Value;

    private static string[] FindConfusables(string token)
        => Names.Value
            .Where(name => name.Length == token.Length
                           && !string.Equals(name, token, StringComparison.Ordinal)
                           && DiffersByOne(name, token))
            .ToArray();

    private static bool DiffersByOne(string first, string second)
    {
        var differences = 0;
        for (var index = 0; index < first.Length && differences <= 1; index++)
        {
            if (first[index] != second[index])
            {
                differences++;
            }
        }

        return differences == 1;
    }

    internal static string[] Load(string assetDirectory)
    {
        var names = new HashSet<string>(Supplement, StringComparer.Ordinal);
        try
        {
            var cardPath = Path.Combine(assetDirectory, "card_dictionary.json");
            if (File.Exists(cardPath))
            {
                using var cards = JsonDocument.Parse(File.ReadAllText(cardPath));
                if (cards.RootElement.TryGetProperty("operators", out var operators)
                    && operators.ValueKind == JsonValueKind.Array)
                {
                    foreach (var member in operators.EnumerateArray())
                    {
                        AddStrings(names, member, "startCards");
                        AddStrings(names, member, "sparkCards");
                        if (member.TryGetProperty("cards", out var memberCards)
                            && memberCards.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var card in memberCards.EnumerateArray())
                            {
                                AddName(names, card);
                                if (card.TryGetProperty("flash", out var flashes)
                                    && flashes.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var flash in flashes.EnumerateArray())
                                    {
                                        AddName(names, flash);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            foreach (var equipment in ChaosEquipmentCatalog.Load(Path.Combine(assetDirectory, "equipment_dictionary.json")).Definitions)
            {
                Add(names, equipment.Name);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or JsonException or InvalidOperationException)
        {
            // 词典读不出来：只用补充名单。
        }

        return names.Where(name => name.Length >= ChaosShopLogic.FuzzyNameMinimumLength).ToArray();
    }

    private static void AddStrings(HashSet<string> names, JsonElement owner, string property)
    {
        if (owner.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in values.EnumerateArray())
            {
                AddName(names, value);
            }
        }
    }

    /// <summary>字符串，或带 name 的对象。</summary>
    private static void AddName(HashSet<string> names, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            Add(names, element.GetString());
        }
        else if (element.ValueKind == JsonValueKind.Object
                 && element.TryGetProperty("name", out var name)
                 && name.ValueKind == JsonValueKind.String)
        {
            Add(names, name.GetString());
        }
    }

    /// <summary>去掉空白和闪光版本的括号后缀（「破碎（装甲）」→「破碎」）。</summary>
    private static void Add(HashSet<string> names, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var name = Whitespace().Replace(FlashSuffix().Replace(raw, string.Empty), string.Empty);
        if (name.Length > 0)
        {
            names.Add(name);
        }
    }

    [GeneratedRegex(@"[（(][^）)]*[）)]")]
    private static partial Regex FlashSuffix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
