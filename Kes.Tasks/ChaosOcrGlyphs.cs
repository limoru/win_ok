using Automation.Core.Runtime;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 简中服 OCR 结果里偶尔出现的繁体字形换回简体（实机 2026-12-29：2.6% 的 OCR 行带 GB2312 以外的字形，
/// 卡名「主廚的御用助手」58 次，导致「闪光卡牌列表」里的「主厨的御用助手」选不到）。
/// 只换 GB2312 以外的字形（简体中文不会用到它们），合法的简体文字一个字都不改；繁中服（⚙「游戏语言」= 繁体中文）不处理。
/// </summary>
internal static partial class ChaosOcrGlyphs
{
    private const string GameLanguageKey = "游戏语言";
    private const string TraditionalLanguage = "繁体中文";

    private static readonly Dictionary<char, char> Map = BuildMap();

    public static bool IsSimplifiedGame(TaskContext context)
        => !string.Equals(
            context.GetTaskConfig(GameLanguageKey, "简体中文").Trim(),
            TraditionalLanguage,
            StringComparison.Ordinal);

    public static OcrFrameResult NormalizeForGame(TaskContext context, OcrFrameResult recognized)
    {
        if (recognized.Lines.Count == 0 || !IsSimplifiedGame(context) || !NeedsConversion(recognized.Text))
        {
            return recognized;
        }

        var lines = recognized.Lines
            .Select(line => NeedsConversion(line.Text) ? line with { Text = ToSimplified(line.Text) } : line)
            .ToArray();
        return recognized with { Text = ToSimplified(recognized.Text), Lines = lines };
    }

    public static string ToSimplified(string text)
    {
        if (string.IsNullOrEmpty(text) || !NeedsConversion(text))
        {
            return text;
        }

        var chars = text.ToCharArray();
        for (var index = 0; index < chars.Length; index++)
        {
            if (Map.TryGetValue(chars[index], out var simplified))
            {
                chars[index] = simplified;
            }
        }

        return new string(chars);
    }

    private static bool NeedsConversion(string text)
    {
        foreach (var character in text)
        {
            if (Map.ContainsKey(character))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<char, char> BuildMap()
    {
        var map = new Dictionary<char, char>(TraditionalGlyphs.Length);
        for (var index = 0; index < TraditionalGlyphs.Length && index < SimplifiedGlyphs.Length; index++)
        {
            map[TraditionalGlyphs[index]] = SimplifiedGlyphs[index];
        }

        return map;
    }
}
