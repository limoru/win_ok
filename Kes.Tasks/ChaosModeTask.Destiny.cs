using System.Text.RegularExpressions;
using Automation.Core.DeveloperTools;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>
    /// Python handle_destiny_choice (utils.py:2194-2198)：三个命运位（从左到右）的文字区域和点击点。
    /// </summary>
    private static readonly (RelativeRegion Region, RelativePoint ClickPoint)[] DestinySlots =
    [
        (new RelativeRegion(0.130, 0.480, 0.370, 0.830), new RelativePoint(0.250, 0.630)),
        (new RelativeRegion(0.380, 0.480, 0.620, 0.830), new RelativePoint(0.500, 0.630)),
        (new RelativeRegion(0.630, 0.480, 0.870, 0.830), new RelativePoint(0.750, 0.630))
    ];

    /// <summary>三张都被拉黑、又找不到「跳过」文字时点的位置（Python utils.py:2234）。</summary>
    private static readonly RelativePoint DestinySkipFallbackPoint = new(0.762, 0.931);

    /// <summary>兜底标题行（Python utils.py:2260-2263）：文字中心 x 0.202–0.800、y 0.474–0.600。</summary>
    private static readonly RelativeRegion DestinyTitleFallbackRegion = new(0.202, 0.474, 0.800, 0.600);

    // 繁中客户端的提示词是「选择您的命运」（Python assets/game_text_map/zh_tw.py:30）；
    // 中心 switch 里的「请选择你的命运」只带繁体字形，这里补上另一种措辞。
    [ChaosGameText]
    private static readonly GameTextEntry[] DestinyGameTexts =
    [
        new("选择您的命运", ["选择您的命运", "選擇您的命運"])
    ];

    private static bool HasDestinyPrompt(ChaosModePage page)
        => FindBoxAtPoint(page, 0.499, 0.932) is { } prompt
           && (ContainsAny(page, prompt, "请选择你的命运") || ContainsAny(page, prompt, "选择您的命运"));

    // Python handle_destiny_choice (utils.py:2180)：命运选择奖励页面，支持拉黑命运与命运优先级。
    private static async ValueTask<bool> HandleDestinyChoiceAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!HasDestinyPrompt(page))
        {
            return false;
        }

        page.Context.LogInfo("检测到命运选择奖励，进行相应操作。", "activity");

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.DestinyChoiceReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // C# 增强：命运卡选中后底部确认按钮变橙，由本处理器直接点确认（Python 交给排在前面的 #22 handle_confirm）。
        var confirmState = FindFooterConfirmButtonState(page);
        if (confirmState.State == ConfirmButtonState.Enabled && confirmState.Point is not null)
        {
            page.Context.LogInfo("命运已选中，点击确认。", "activity");
            await ClickPointAsync(page, confirmState.Point.Value, "确认选择的命运", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python 在这里 sleep(2) 后重新整屏 OCR；C# 每次决策本来就用新帧的整帧 OCR（见报告「有意差异」）。
        var cards = ReadDestinyCards(page);
        if (cards.Count > 0)
        {
            return await ChooseDestinyCardAsync(page, cards, cancellationToken).ConfigureAwait(false);
        }

        // Python utils.py:2258-2272：三个命运位都没读到文字时，在标题行里随机选一个。
        var titles = page.Recognized.Lines
            .Where(line => DestinyTitleFallbackRegion.Contains(line, page.Frame.Width, page.Frame.Height))
            .Where(line => line.Text.Trim().Length > 1)
            .Where(line => !MatchesAny(page, line, "确认")
                           && !MatchesAny(page, line, "返回")
                           && !MatchesAny(page, line, "跳过"))
            .ToArray();
        if (titles.Length == 0)
        {
            page.Context.LogInfo("命运选择页面未识别到可选命运。", "warning");
            return false;
        }

        var chosenTitle = titles.Length == 1
            ? titles[0]
            : titles[page.State.EventRandom.Next(titles.Length)];
        page.Context.LogInfo($"随机选择命运: {chosenTitle.Text}", "activity");
        await ClickTextAsync(page, chosenTitle, $"选择命运「{chosenTitle.Text}」", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Python utils.py:2194-2203：逐个命运位读区域文字，非空就记为一张命运卡。</summary>
    private static IReadOnlyList<DestinyCard> ReadDestinyCards(ChaosModePage page)
    {
        var cards = new List<DestinyCard>(DestinySlots.Length);
        for (var index = 0; index < DestinySlots.Length; index++)
        {
            var (region, clickPoint) = DestinySlots[index];
            var text = RegionText(page, region).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            cards.Add(new DestinyCard(index + 1, text, RemoveDestinyWhitespace(text), clickPoint));
            page.Context.LogInfo($"命运选项{index + 1}: 「{text}」");
        }

        return cards;
    }

    /// <summary>Python utils.py:2205-2256：拉黑命运 → 全部拉黑点跳过；命运优先级 → 都没命中随机选。</summary>
    private static async ValueTask<bool> ChooseDestinyCardAsync(
        ChaosModePage page,
        IReadOnlyList<DestinyCard> cards,
        CancellationToken cancellationToken)
    {
        var priority = ReadDestinyKeywords(page, "命运优先级");
        var blacklist = ReadDestinyKeywords(page, "拉黑命运");
        var allowed = new List<DestinyCard>(cards.Count);
        foreach (var card in cards)
        {
            var hitBlack = blacklist.FirstOrDefault(keyword =>
                ChaosCardRecognition.IsSubsequence(keyword, card.Normalized));
            if (hitBlack is not null)
            {
                page.Context.LogInfo($"命运选项{card.Index}命中拉黑命运「{hitBlack}」，排除", "activity");
                continue;
            }

            allowed.Add(card);
        }

        if (allowed.Count == 0)
        {
            page.Context.LogInfo("所有命运均命中拉黑命运，点击跳过", "activity");
            // Python find_text(task, r'跳过')：全画面第一个包含「跳过」的文字。
            var skip = FindTextAnywhere(page, GameText(page, "跳过"));
            if (skip is not null)
            {
                await ClickTextAsync(page, skip, "跳过命运选择", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ClickPointAsync(page, DestinySkipFallbackPoint, "跳过命运选择", cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }

        DestinyCard? chosen = null;
        foreach (var keyword in priority)
        {
            chosen = allowed.FirstOrDefault(card => ChaosCardRecognition.IsSubsequence(keyword, card.Normalized));
            if (chosen is not null)
            {
                page.Context.LogInfo(
                    $"命运选项{chosen.Index}命中命运优先级「{keyword}」，选择: 「{chosen.Text}」",
                    "activity");
                break;
            }
        }

        if (chosen is null)
        {
            chosen = allowed.Count == 1
                ? allowed[0]
                : allowed[page.State.EventRandom.Next(allowed.Count)];
            page.Context.LogInfo(
                $"未命中命运优先级，从安全命运中随机选择命运{chosen.Index}: 「{chosen.Text}」",
                "activity");
        }

        // 实机 2026-12-29：命运卡有特效，被拦 2 次、8 秒内都重点成功。
        await ClickPointAsync(page, chosen.ClickPoint, $"选择命运{chosen.Index}", cancellationToken, animatedPage: true)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Python utils.py:2206-2215：只留非空的文字项，并去掉全部空白。</summary>
    private static IReadOnlyList<string> ReadDestinyKeywords(ChaosModePage page, string key)
        => page.Context.Config.GetStringList(key)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(RemoveDestinyWhitespace)
            .ToArray();

    private static string RemoveDestinyWhitespace(string value)
        => Regex.Replace(value, @"\s+", string.Empty);

    private sealed record DestinyCard(int Index, string Text, string Normalized, RelativePoint ClickPoint);
}
