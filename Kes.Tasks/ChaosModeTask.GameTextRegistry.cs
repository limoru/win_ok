using System.Reflection;

namespace Kes.Tasks;

/// <summary>
/// Marks a static field of type <see cref="ChaosModeTask.GameTextEntry"/>[] that adds game-text
/// variants for <c>GameText</c>. Feature files declare their own table, so adding a term never
/// touches the central switch in ChaosModeTask.cs.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false)]
internal sealed class ChaosGameTextAttribute : Attribute
{
}

public sealed partial class ChaosModeTask
{
    /// <summary>
    /// One game term. <paramref name="Forms"/> are accepted on every client (simplified and
    /// traditional glyphs); <paramref name="TraditionalOnly"/> are extra wordings that only the
    /// traditional-Chinese client uses (see Python assets/game_text_map/zh_tw.py).
    /// </summary>
    internal readonly record struct GameTextEntry(
        string Simplified,
        string[] Forms,
        string[]? TraditionalOnly = null);

    private static readonly Lazy<IReadOnlyDictionary<string, GameTextEntry>> RegisteredGameTexts =
        new(CollectRegisteredGameTexts);

    /// <summary>Fallback for terms that the central switch in <c>GameText</c> does not list.</summary>
    private static IReadOnlyList<string> RegisteredGameText(string simplified, bool traditional)
    {
        if (!RegisteredGameTexts.Value.TryGetValue(simplified, out var entry))
        {
            return [simplified];
        }

        var forms = entry.Forms.Contains(simplified, StringComparer.Ordinal)
            ? entry.Forms
            : [simplified, .. entry.Forms];
        return traditional && entry.TraditionalOnly is { Length: > 0 } extra
            ? [.. forms, .. extra]
            : forms;
    }

    private static IReadOnlyDictionary<string, GameTextEntry> CollectRegisteredGameTexts()
    {
        var result = new Dictionary<string, GameTextEntry>(StringComparer.Ordinal);
        var fields = typeof(ChaosModeTask)
            .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(field => field.GetCustomAttribute<ChaosGameTextAttribute>() is not null)
            .OrderBy(field => field.MetadataToken);
        foreach (var field in fields)
        {
            if (field.GetValue(null) is not GameTextEntry[] entries)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (!result.TryAdd(entry.Simplified, entry))
                {
                    throw new InvalidOperationException(
                        $"GameText「{entry.Simplified}」重复登记（{field.Name}）。");
                }
            }
        }

        return result;
    }

    internal static IReadOnlyCollection<string> GetRegisteredGameTextKeys()
        => RegisteredGameTexts.Value.Keys.ToArray();
}
