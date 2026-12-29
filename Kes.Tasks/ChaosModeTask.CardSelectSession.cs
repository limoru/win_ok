using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 批次 W1（实机 2026-12-28 / 29）：选卡页（移除 / 复制 / 闪光 / 灵光）的会话边界与底部提交按钮。
/// <list type="bullet">
/// <item>「已选中、待确认」状态只属于置上它的那个选卡页：提示文字变了或隔太久，就是另一个页面，不能继承
/// （23:32 冥想后的「赋予闪光」页直接沿用了 23:30 复制页留下的待确认状态）。</item>
/// <item>底部提交按钮按这一页实际的动作词找（「赋予闪光」「重新闪光」「闪光」「复制」「移除」，以及「确认」），
/// 灰色（未激活）时不点，连续两帧还是灰的就回到选卡步骤。</item>
/// <item>冥想后的「待冥想卡」窗口在选卡页上不计时，不会被选卡页内部的滚动帧耗尽。</item>
/// </list>
/// 有意差异（实机 2026-12-28）：Python 的选卡页没有“待确认”状态（提交由 handle_flash / handle_reflash /
/// handle_grant_flash / handle_copy 各自点），C# 这里自己闭环，所以要自己管会话边界。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>选卡页底部提交按钮连续几帧是灰色（未激活）就认为卡没选上，回到选卡步骤。</summary>
    private const int CardSelectionGreyConfirmFrames = 2;

    private const string CardSelectionGreyConfirmKey = "card-selection-confirm-grey";

    /// <summary>
    /// 冥想后「优先重新闪光待冥想的卡」的窗口（帧数）。批次 W1 起在选卡页上不计时，
    /// 只数选卡页以外的帧（见 <see cref="KeepMeditationTargetWindowOnCardSelectPage"/>）。
    /// </summary>
    private const int SnowMeditationTargetWindowFrames = 12;

    /// <summary>
    /// 选卡页提交按钮的动作词（按页面动作）。实机日志里出现过的右下角按钮：「赋予闪光」「重新闪光」「复制」「移除」；
    /// 「闪光」来自 Python handle_flash（同一位置的通用闪光按钮）。繁中字形由 <see cref="GameText"/> 补上。
    /// </summary>
    internal static IReadOnlyList<string> SelectCardSubmitWords(string action)
        => action switch
        {
            "闪光" or "灵光" => ["赋予闪光", "重新闪光", "闪光"],
            "复制" => ["复制"],
            "移除" => ["移除"],
            _ => []
        };

    /// <summary>
    /// 纯函数版（便于用真实截图的 OCR 结果测试）：在 <see cref="SelectCardActionButtonRegion"/> 里找
    /// 文字（清理后）正好是某个动作词的框，取最靠右的一个（左边是「取消 / 跳过」）。
    /// </summary>
    internal static OcrTextLine? FindSelectCardSubmitButton(
        IReadOnlyList<OcrTextLine> lines,
        int frameWidth,
        int frameHeight,
        IReadOnlyList<string> words)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || words.Count == 0)
        {
            return null;
        }

        return lines
            .Where(line => SelectCardActionButtonRegion.Contains(line, frameWidth, frameHeight))
            .Where(line => words.Any(word => CleanMatch(line.Text, word)))
            .OrderByDescending(line => line.Region.X + line.Region.Width)
            .FirstOrDefault();
    }

    /// <summary>选卡页的提交按钮：先找通用「确认」，再找这一页的动作词（含繁中字形）。</summary>
    private static OcrTextLine? FindSelectCardSubmitButton(ChaosModePage page, string action)
    {
        var footerConfirm = FindFooterConfirmBox(page);
        if (footerConfirm is not null)
        {
            return footerConfirm;
        }

        var words = SelectCardSubmitWords(action)
            .SelectMany(word => GameText(page, word))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return FindSelectCardSubmitButton(page.Recognized.Lines, page.Frame.Width, page.Frame.Height, words);
    }

    /// <summary>选卡页提交按钮是否已激活（灰色 = 还没选中卡）。</summary>
    internal static bool IsSelectCardSubmitButtonActive(BgraFrame frame, OcrTextLine line)
        => IsButtonActive(frame, line);

    /// <summary>
    /// 待确认状态属于哪个选卡页：提示原文（清理后）一样或只差一个字（OCR 抖动），并且这个页面
    /// 最近 <see cref="CardSelectSessionMaxGapFrames"/> 帧内还被选卡处理器看到过。
    /// </summary>
    internal static bool IsSameCardSelectionPage(
        string pendingPrompt,
        long pendingFrameSequence,
        string currentPrompt,
        long currentFrameSequence)
    {
        if (currentFrameSequence - pendingFrameSequence > CardSelectSessionMaxGapFrames)
        {
            return false;
        }

        var pending = CleanText(pendingPrompt);
        var current = CleanText(currentPrompt);
        return pending.Length > 0
               && (string.Equals(pending, current, StringComparison.Ordinal)
                   || EditDistanceWithin(current, pending, 1));
    }

    /// <summary>选卡完成、要点提交时调用：记下这个“待确认”属于哪个页面。</summary>
    private static void MarkPendingCardSelectionConfirm(ChaosModePage page, string promptText)
    {
        page.State.PendingCardSelectionConfirm = true;
        page.State.PendingCardSelectionConfirmPrompt = promptText;
        page.State.PendingCardSelectionConfirmFrameSequence = page.FrameSequence;
        page.State.ResetRecognitionMiss(CardSelectionConfirmMissKey);
        page.State.ResetRecognitionMiss(CardSelectionGreyConfirmKey);
    }

    /// <summary>
    /// 新的选卡页不继承旧页面的「已选中、待确认」：提示不同或隔太久，就清掉待确认状态和上一页的选卡会话。
    /// 返回 true 表示清掉了（本帧按新页面从头选卡）。
    /// </summary>
    private static bool DropPendingCardSelectionConfirmFromOtherPage(ChaosModePage page, string promptText)
    {
        var state = page.State;
        if (!state.PendingCardSelectionConfirm)
        {
            return false;
        }

        if (IsSameCardSelectionPage(
                state.PendingCardSelectionConfirmPrompt,
                state.PendingCardSelectionConfirmFrameSequence,
                promptText,
                page.FrameSequence))
        {
            state.PendingCardSelectionConfirmFrameSequence = page.FrameSequence;
            return false;
        }

        page.Context.LogInfo(
            $"上一个选卡页（「{state.PendingCardSelectionConfirmPrompt}」，帧 #{state.PendingCardSelectionConfirmFrameSequence}）留下的待确认状态"
            + $"不属于当前页面（「{promptText}」，帧 #{page.FrameSequence}），已清除，按新页面重新选卡。",
            "activity");
        state.ClearPendingCardSelectionConfirm();
        state.ResetRecognitionMiss(CardSelectionConfirmMissKey);
        state.ResetRecognitionMiss(CardSelectionGreyConfirmKey);
        state.ResetCardSelectSession();
        return true;
    }

    /// <summary>
    /// 提交按钮是灰的：不点。第一帧先等（刚点的卡可能还没亮起来），连续
    /// <see cref="CardSelectionGreyConfirmFrames"/> 帧还是灰的就回到选卡步骤（清掉待确认、单选锁和选卡会话）。
    /// 返回 true 表示本帧等待；false 表示已回到选卡步骤，调用方本帧继续选卡。
    /// </summary>
    private static bool WaitOrReturnToSelectionOnGreySubmit(ChaosModePage page, string action, OcrTextLine button)
    {
        var state = page.State;
        var greyFrames = state.IncrementRecognitionMiss(CardSelectionGreyConfirmKey);
        var buttonText = button.Text.Trim();
        var center = new RelativePoint(
            (button.Region.X + (button.Region.Width / 2d)) / page.Frame.Width,
            (button.Region.Y + (button.Region.Height / 2d)) / page.Frame.Height);
        if (greyFrames < CardSelectionGreyConfirmFrames)
        {
            page.Context.LogInfo(
                $"卡牌{action}：底部「{buttonText}」按钮是灰的（未激活，位置 ({center.X:0.000}, {center.Y:0.000})），"
                + $"本帧不点，等选中生效（{greyFrames}/{CardSelectionGreyConfirmFrames} 帧）。",
                "activity");
            return true;
        }

        page.Context.LogInfo(
            $"卡牌{action}：底部「{buttonText}」按钮连续 {greyFrames} 帧是灰的，说明卡牌没有选中，不点它，回到选卡步骤。",
            "warning");
        state.ClearPendingCardSelectionConfirm();
        state.ResetRecognitionMiss(CardSelectionConfirmMissKey);
        state.ResetRecognitionMiss(CardSelectionGreyConfirmKey);
        state.ResetCardSelectSession();
        state.SingleSelectLatchKey = string.Empty;
        state.SingleSelectLatchFrameSequence = 0;
        return false;
    }

    /// <summary>冥想后「待冥想卡」窗口是否还有效。</summary>
    private static bool IsMeditationTargetActive(ChaosModePage page)
        => page.State.SnowMeditationTargetCard.Length > 0
           && page.FrameSequence - page.State.SnowMeditationTargetFrameSequence <= SnowMeditationTargetWindowFrames;

    /// <summary>
    /// 批次 W1（实机 2026-12-29 00:00 分析）：冥想后的选卡页上「待冥想卡」窗口不计时。选卡页内部的滚动、
    /// 等待确认、动作门压掉的帧都在消耗这 12 帧（23:32 那次第 13 帧就过期了），所以只要窗口还有效，
    /// 每个选卡帧都把起点挪到当前帧；离开选卡页之后才继续数。
    /// </summary>
    private static void KeepMeditationTargetWindowOnCardSelectPage(ChaosModePage page)
    {
        if (IsMeditationTargetActive(page))
        {
            page.State.SnowMeditationTargetFrameSequence = page.FrameSequence;
        }
    }
}
