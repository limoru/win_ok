using System.Collections.Concurrent;
using System.Text.Json;

namespace Kes.Tasks.Configuration;

public sealed record ChaosEquipmentDefinition(
    int Id,
    string Name,
    int? Slot,
    string Rarity);

/// <summary>
/// Python 装备词典的只读副本，用于根据 OCR 名称确定装备槽位。
/// </summary>
public sealed class ChaosEquipmentCatalog
{
    /// <summary>词典稀有度「独特」：同一主战员 1/2/3 号位一共只能装一件（r.unique-equipment）。</summary>
    public const string UniqueRarity = "独特";

    private readonly IReadOnlyList<ChaosEquipmentDefinition> _definitions;

    /// <summary>
    /// 按规范化名字缓存的稀有度查询结果（null 也缓存），对应 Python <c>_EQUIPMENT_RARITY_CACHE</c>。
    /// </summary>
    private readonly ConcurrentDictionary<string, string?> _rarityCache = new(StringComparer.Ordinal);

    private ChaosEquipmentCatalog(IReadOnlyList<ChaosEquipmentDefinition> definitions)
    {
        _definitions = definitions;
    }

    public static ChaosEquipmentCatalog Empty { get; } = new([]);

    public static ChaosEquipmentCatalog Default { get; } = Load(
        Path.Combine(ChaosFeatureAssets.GetDefaultPath(), "equipment_dictionary.json"));

    public IReadOnlyList<ChaosEquipmentDefinition> Definitions => _definitions;

    public static ChaosEquipmentCatalog FromDefinitions(
        IEnumerable<ChaosEquipmentDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        return new ChaosEquipmentCatalog(definitions.ToArray());
    }

    public static ChaosEquipmentCatalog Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return Empty;
        }

        // Python _load_equipment_dictionary (utils.py:168)：读文件或解析出错时整本词典当空，不影响主流程。
        try
        {
            return LoadDefinitions(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or JsonException or InvalidOperationException)
        {
            return Empty;
        }
    }

    private static ChaosEquipmentCatalog LoadDefinitions(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("equipments", out var equipments)
            || equipments.ValueKind != JsonValueKind.Array)
        {
            return Empty;
        }

        var definitions = new List<ChaosEquipmentDefinition>();
        foreach (var item in equipments.EnumerateArray())
        {
            // Python：id 不是整数、name 不是非空字符串的条目跳过；条目本身不是对象时整本当空（TryGetProperty 抛异常）。
            if (!item.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.Number
                || !idElement.TryGetInt32(out var id)
                || !item.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var name = nameElement.GetString();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            // slot 不是整数当「未标注装备位」；rarity 不是非空字符串当未知（空串）。
            int? slot = null;
            if (item.TryGetProperty("slot", out var slotElement)
                && slotElement.ValueKind == JsonValueKind.Number
                && slotElement.TryGetInt32(out var parsedSlot))
            {
                slot = parsedSlot;
            }

            var rarity = item.TryGetProperty("rarity", out var rarityElement)
                         && rarityElement.ValueKind == JsonValueKind.String
                ? rarityElement.GetString() ?? string.Empty
                : string.Empty;
            definitions.Add(new ChaosEquipmentDefinition(id, name, slot, rarity));
        }

        return new ChaosEquipmentCatalog(definitions);
    }

    /// <summary>
    /// Python _equipment_slot_by_dictionary (utils.py:3043)：按文件顺序取第一个与 OCR 名双向包含的条目的装备位。
    /// 有意差异：规范化后不足 2 个字直接返回 null（Python 不限长度），避免单字 OCR 噪声命中任意装备。
    /// </summary>
    public int? FindSlot(string? ocrName)
    {
        var normalizedOcrName = Normalize(ocrName);
        if (normalizedOcrName.Length < 2)
        {
            return null;
        }

        foreach (var definition in _definitions)
        {
            if (definition.Slot is null)
            {
                continue;
            }

            var normalizedDictionaryName = Normalize(definition.Name);
            if (normalizedDictionaryName.Length > 0
                && (normalizedOcrName.Contains(normalizedDictionaryName, StringComparison.Ordinal)
                    || normalizedDictionaryName.Contains(normalizedOcrName, StringComparison.Ordinal)))
            {
                return definition.Slot;
            }
        }

        return null;
    }

    public bool TryFind(string? ocrName, out ChaosEquipmentDefinition? definition)
    {
        var normalizedOcrName = Normalize(ocrName);
        if (normalizedOcrName.Length == 0)
        {
            definition = null;
            return false;
        }

        foreach (var candidate in _definitions)
        {
            var normalizedDictionaryName = Normalize(candidate.Name);
            if (normalizedDictionaryName.Length > 0
                && (normalizedOcrName.Contains(normalizedDictionaryName, StringComparison.Ordinal)
                    || normalizedDictionaryName.Contains(normalizedOcrName, StringComparison.Ordinal)))
            {
                definition = candidate;
                return true;
            }
        }

        definition = null;
        return false;
    }

    /// <summary>
    /// Python get_equipment_rarity (utils.py:229)：按名字查词典稀有度（稀有 / 传说 / 独特）。
    /// 名字完全一致的条目优先；否则按双向包含匹配，所有命中条目稀有度一致时才采信。
    /// 未收录、或名字太短命中多种稀有度时返回 null（未知，调用方自己兜底）。
    /// </summary>
    public string? GetRarity(string? name)
    {
        var normalized = Normalize(name);
        if (normalized.Length == 0)
        {
            return null;
        }

        return _rarityCache.GetOrAdd(normalized, LookupRarity);
    }

    /// <summary>词典稀有度是不是「独特」；查不到时返回 null。</summary>
    public bool? IsUniqueByRarity(string? name)
        => GetRarity(name) is { } rarity
            ? string.Equals(rarity, UniqueRarity, StringComparison.Ordinal)
            : null;

    private string? LookupRarity(string normalized)
    {
        string? exact = null;
        var partial = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in _definitions)
        {
            var normalizedDictionaryName = Normalize(definition.Name);
            if (normalizedDictionaryName.Length == 0 || string.IsNullOrEmpty(definition.Rarity))
            {
                continue;
            }

            if (string.Equals(normalizedDictionaryName, normalized, StringComparison.Ordinal))
            {
                exact = definition.Rarity;
                break;
            }

            if (normalized.Contains(normalizedDictionaryName, StringComparison.Ordinal)
                || normalizedDictionaryName.Contains(normalized, StringComparison.Ordinal))
            {
                partial.Add(definition.Rarity);
            }
        }

        if (exact is not null)
        {
            return exact;
        }

        return partial.Count == 1 ? partial.First() : null;
    }

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return string.Concat(value.Where(char.IsLetterOrDigit));
    }
}
