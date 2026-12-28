using System.Globalization;
using System.Text.Json;

namespace Automation.Core.Configuration;

/// <summary>「名称 + 次数」列表的一项，例如「移除卡牌列表」里的卡名和本局最多删除次数。</summary>
public sealed record CountedListItem(string Name, int Count);

/// <summary>
/// 「名称 + 次数」列表（<see cref="TaskConfigValueKind.CountedList"/>）的读取规则。
/// 保存格式是 JSON 对象数组 <c>[{"name":"剑幕","count":1}]</c>；
/// 旧方案里存的是字符串数组 <c>["剑幕"]</c>，读成每项 1 次。
/// </summary>
public static class CountedListValue
{
    /// <summary>每项最少 1 次（0 或负数按 1 读）。</summary>
    public const int MinimumCount = 1;

    /// <summary>
    /// 读取运行配置、方案文件或默认值里的列表。支持：
    /// <see cref="CountedListItem"/> 序列、字符串序列（旧格式，每项 1 次）、
    /// JSON 数组（元素是字符串或 <c>{"name","count"}</c> 对象），以及混合了这几种元素的 object 序列。
    /// 单个字符串、数字等不是列表的值返回 false。
    /// </summary>
    public static bool TryRead(object? value, out IReadOnlyList<CountedListItem> items)
    {
        switch (value)
        {
            case null:
            case string:
                items = Array.Empty<CountedListItem>();
                return false;
            case IEnumerable<CountedListItem> typed:
                items = typed.Select(item => Normalize(item.Name, item.Count)).ToArray();
                return true;
            case IEnumerable<string> names:
                items = names.Select(name => Normalize(name, MinimumCount)).ToArray();
                return true;
            case JsonElement { ValueKind: JsonValueKind.Array } array:
                items = array.EnumerateArray()
                    .Select(element => TryReadItem(element, out var item) ? item : null)
                    .OfType<CountedListItem>()
                    .ToArray();
                return true;
            case JsonElement:
                items = Array.Empty<CountedListItem>();
                return false;
            case System.Collections.IEnumerable sequence:
                var result = new List<CountedListItem>();
                foreach (var element in sequence)
                {
                    if (TryReadItem(element, out var item))
                    {
                        result.Add(item);
                    }
                }

                items = result;
                return true;
            default:
                items = Array.Empty<CountedListItem>();
                return false;
        }
    }

    /// <summary>次数夹到 [<see cref="MinimumCount"/>, <paramref name="maximum"/>]。</summary>
    public static IReadOnlyList<CountedListItem> Clamp(IEnumerable<CountedListItem> items, int? maximum)
        => items
            .Select(item => item with
            {
                Count = Math.Clamp(item.Count, MinimumCount, Math.Max(MinimumCount, maximum ?? int.MaxValue))
            })
            .ToArray();

    private static bool TryReadItem(object? element, out CountedListItem item)
    {
        switch (element)
        {
            case CountedListItem typed:
                item = Normalize(typed.Name, typed.Count);
                return true;
            case string name:
                item = Normalize(name, MinimumCount);
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } text:
                item = Normalize(text.GetString(), MinimumCount);
                return true;
            case JsonElement { ValueKind: JsonValueKind.Object } json:
                item = Normalize(ReadJsonName(json), ReadJsonCount(json));
                return true;
            case IReadOnlyDictionary<string, object?> dictionary:
                item = Normalize(
                    FindValue(dictionary, "name") as string,
                    TryReadCount(FindValue(dictionary, "count"), out var count) ? count : MinimumCount);
                return true;
            default:
                item = null!;
                return false;
        }
    }

    private static CountedListItem Normalize(string? name, int count)
        => new(name ?? string.Empty, Math.Max(MinimumCount, count));

    private static string ReadJsonName(JsonElement json)
    {
        foreach (var property in json.EnumerateObject())
        {
            if (string.Equals(property.Name, "name", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static int ReadJsonCount(JsonElement json)
    {
        foreach (var property in json.EnumerateObject())
        {
            if (!string.Equals(property.Name, "count", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var number))
            {
                return number;
            }

            if (property.Value.ValueKind == JsonValueKind.String
                && int.TryParse(property.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return MinimumCount;
    }

    private static object? FindValue(IReadOnlyDictionary<string, object?> dictionary, string key)
        => dictionary.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static bool TryReadCount(object? value, out int count)
    {
        switch (value)
        {
            case int number:
                count = number;
                return true;
            case long number when number is >= int.MinValue and <= int.MaxValue:
                count = (int)number;
                return true;
            case string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                count = parsed;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt32(out var fromJson):
                count = fromJson;
                return true;
            default:
                count = MinimumCount;
                return false;
        }
    }
}
