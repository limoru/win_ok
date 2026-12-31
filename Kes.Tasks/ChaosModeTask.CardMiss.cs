using Automation.Core.Diagnostics;

namespace Kes.Tasks;

/// <summary>
/// 「没找到配置的卡」现场截图（用户 2026-12-30 同意先收集再决定要不要加二次识别）：选卡页点「跳过 / 取消」
/// （闪光 / 复制 / 冥想 / 删卡都走这里）和复制卡牌选择跳过时，存一张原图到
/// <c>diagnostics\archives\archive-时间-card-miss-运行.png</c>（和存档页截图同一个目录，30 天后自动删），
/// 用来核对目标卡是不是真的不在画面里（12-29 主廚 那次就是 OCR 字形问题，卡其实在）。
/// 本帧读到的卡名已经由候选日志写在 technical.log 里。每次运行最多 <see cref="CardMissScreenshotLimit"/> 张。
/// 选卡页翻过整个列表才会走到这里，截图只是最后停下的那一屏。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>
    /// 选卡页顶部标题栏的下沿：卡名在它上面就是被列表滚到标题栏底下了，看不见，不补读。
    /// </summary>
    private const double DeckHeaderBottom = 0.10;

    /// <summary>
    /// 卡组页卡名补读（12-31 12:01 card-miss 截图查出来的漏读）：整屏 OCR 先缩到 960 宽再检测文字，
    /// 亮底上的长卡名（「主厨的御用助手」）偶尔整行漏检；把卡名那一条裁出来放大 2 倍再读一次
    /// （同一张截图放大 2 倍能读出完整卡名，原尺寸只读出「主厨」）。只在卡名为空时调用，每帧最多
    /// <see cref="ChaosCardRecognition.MissingNameRereadLimit"/> 张。
    /// </summary>
    private static Func<Automation.Core.Vision.FeatureSearchRegion, string> DeckCardNameReader(ChaosModePage page)
        => region =>
        {
            if (region.Top < DeckHeaderBottom)
            {
                return string.Empty;
            }

            var lines = RecognizeSmallRegion(page, new RelativeRegion(region.Left, region.Top, region.Right, region.Bottom), scale: 2);
            var name = string.Concat(lines.Select(line => line.Text.Trim()));
            if (name.Length > 0)
            {
                page.Context.LogDebug($"卡名区域整屏 OCR 没读到，放大补读为「{name}」。");
            }

            return name;
        };

    internal const int CardMissScreenshotLimit = 20;

    internal const string CardMissScreenshotLabel = "card-miss";

    private static void SaveCardMissScreenshot(ChaosModePage page, string label)
    {
        var state = page.State;
        if (state.CardMissScreenshots >= CardMissScreenshotLimit || page.Context.ArchiveScreenshots is not { } sink)
        {
            return;
        }

        state.CardMissScreenshots++;
        try
        {
            var capturedAt = page.FrameLease.CapturedAt == default ? DateTimeOffset.Now : page.FrameLease.CapturedAt;
            var path = sink.Save(new ArchiveScreenshotRequest(
                page.Context.SessionId,
                page.Context.RunId,
                capturedAt,
                page.Frame,
                CardMissScreenshotLabel));
            page.Context.LogInfo(
                $"{label}: 没找到配置的卡，现场截图 {path ?? "未保存"}（本次运行第 {state.CardMissScreenshots}/{CardMissScreenshotLimit} 张）",
                "activity");
        }
        catch (Exception exception)
        {
            page.Context.LogInfo($"{label}: 现场截图保存失败：{exception.GetType().Name}: {exception.Message}", "warning");
        }
    }
}
