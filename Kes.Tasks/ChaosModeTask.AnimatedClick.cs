using System.Globalization;
using System.Text;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 批次 W6（实机 2026-12-28 23:48）：动画页面（闪光效果页、休息页，调用处传 <c>animatedPage: true</c>）点击前的
/// 第一道复核（<see cref="EnsureClickScreenStillCurrentAsync"/>：帧龄超过 500 ms 时重新截图核对）不再按整屏差异判断换页。
/// 闪光效果页的卡面特效和背后的模糊战斗画面让整屏差异到 35.7–39.2（23:48:02 / 09 / 12 三次「选择 target 卡牌」
/// 都被这一道拦下，阈值 35，没有连续放行的兜底），改为比较决策帧上固定界面文字（锚点）的笔画像素
/// （<see cref="FrameAnchorDifference"/>）：锚点平均差异超过 <see cref="AnimatedAnchorChangeThreshold"/> 才算换页。
/// 决策帧上找不到锚点时退回整屏差异，但用更高的 <see cref="AnimatedPageCorroborationMaeThreshold"/>。
/// 两种判断都保留「连续 3 次判定已换页仍点击」的兜底（与第二道检查共用 ConsecutiveStaleClickBlocks），不会停摆。
/// 有意差异（实机 2026-12-28）：Python 没有点击前复核。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>
    /// 锚点笔画像素平均亮度差超过它算换页。同一页的锚点文字不动（差异接近 0；同布局的两张不同闪光页实测见
    /// AnimatedClickAnchorScreenshotTests），换页后笔画像素变成背景或别的控件，差异在 60 以上。
    /// </summary>
    internal const double AnimatedAnchorChangeThreshold = 40.0;

    /// <summary>
    /// 找不到锚点时的整屏阈值：高于闪光页动画实测的 39.2，低于闪光页 ↔ 战斗页切换实测的 66–69
    /// （analysis.log 23:47:59 #118 mae 68.8、23:48:16 #137 mae 66.2）。
    /// </summary>
    internal const double AnimatedPageCorroborationMaeThreshold = 50.0;

    /// <summary>每次最多比较几个锚点。</summary>
    private const int MaxAnimatedClickAnchors = 4;

    /// <summary>
    /// 动画页面上不会动的界面文字。位置是文字中心的范围（0–1 相对坐标），依据：第一晚 collect 数据
    /// （issues-1229\a\logs\collect，flash-effect 114 帧、rest 111 帧）的 OCR 行位置，以及截图
    /// TestAssets\FrameBus\flash-effect-selection.png、TestAssets\W6\*.png。
    /// <list type="bullet">
    /// <item>闪光效果页：右上「查看原件」（82/114 帧，两种布局下框分别固定在 (0.861, 0.032)-(0.923, 0.070) 和
    /// (0.869, 0.111)-(0.935, 0.150)）、「查看之前的闪光」（32 帧，(0.826, 0.112)-(0.930, 0.148)）、
    /// 顶部标题「请决定闪光效果。」（31 帧，(0.423, 0.108)-(0.579, 0.152)）、底部「长按卡牌以查看信息。」
    /// （31 帧，(0.424, 0.910)-(0.577, 0.950)）、底部「闪光：&lt;名字&gt;」（83 帧，(0.41–0.42, 0.85)-(0.58–0.59, 0.91)）。
    /// 每一帧至少有其中一个。卡面（y 0.23–0.77）一直在上下浮动（「驱魔之势」y 0.231–0.252），不当锚点。</item>
    /// <item>休息页：整个营地场景连同「德朗商店」「料理制作」「训练」「冥想」牌子一起左右晃（「德朗商店」x 506–527 px、
    /// 「冥想」x 1263–1312 px），不能当锚点；只有右下角按钮「派遣支援」/「离开」/「跳过」在界面层上固定
    /// （「派遣支援」框 (1413–1416, 812–815) px）。</item>
    /// </list>
    /// </summary>
    private static readonly AnimatedClickAnchorRule[] AnimatedClickAnchorRules =
    [
        new("查看原件", false, 0.70, 1.00, 0.00, 0.25),
        new("查看之前的闪光", false, 0.70, 1.00, 0.00, 0.25),
        new("请决定闪光效果", false, 0.30, 0.70, 0.05, 0.25),
        new("长按卡牌以查看信息", false, 0.30, 0.70, 0.80, 1.00),
        new("闪光：", true, 0.30, 0.70, 0.80, 1.00),
        new("派遣支援", false, 0.80, 1.00, 0.85, 1.00),
        new("离开", false, 0.80, 1.00, 0.85, 1.00),
        new("跳过", false, 0.80, 1.00, 0.85, 1.00)
    ];

    /// <summary>决策帧 OCR 行里的锚点（按 <see cref="AnimatedClickAnchorRules"/> 的顺序，同一条规则只取一行，最多 4 个）。</summary>
    internal static IReadOnlyList<OcrTextLine> FindAnimatedPageAnchors(IReadOnlyList<OcrTextLine> lines, int width, int height)
    {
        var anchors = new List<OcrTextLine>(MaxAnimatedClickAnchors);
        if (width <= 0 || height <= 0)
        {
            return anchors;
        }

        foreach (var rule in AnimatedClickAnchorRules)
        {
            foreach (var line in lines)
            {
                if (!rule.Matches(line, width, height) || anchors.Contains(line))
                {
                    continue;
                }

                anchors.Add(line);
                break;
            }

            if (anchors.Count >= MaxAnimatedClickAnchors)
            {
                break;
            }
        }

        return anchors;
    }

    /// <summary>动画页面的第一道复核：有锚点按锚点、没有锚点按更高的整屏阈值判断是否已经换页。</summary>
    internal static AnimatedClickVerdict JudgeAnimatedClick(
        BgraFrame decision,
        BgraFrame fresh,
        IReadOnlyList<OcrTextLine> anchors,
        double screenChange)
    {
        var measured = new List<AnimatedClickAnchorChange>(anchors.Count);
        foreach (var anchor in anchors)
        {
            var change = FrameAnchorDifference.Measure(
                decision,
                fresh,
                anchor.Region.X,
                anchor.Region.Y,
                anchor.Region.Width,
                anchor.Region.Height);
            if (double.IsFinite(change.Change))
            {
                measured.Add(new AnimatedClickAnchorChange(anchor.Text.Trim(), change.Change));
            }
        }

        if (measured.Count > 0)
        {
            var mean = measured.Average(item => item.Change);
            return new AnimatedClickVerdict(
                mean > AnimatedAnchorChangeThreshold,
                UsedAnchors: true,
                mean,
                AnimatedAnchorChangeThreshold,
                measured,
                screenChange);
        }

        return new AnimatedClickVerdict(
            double.IsNaN(screenChange) || screenChange > AnimatedPageCorroborationMaeThreshold,
            UsedAnchors: false,
            screenChange,
            AnimatedPageCorroborationMaeThreshold,
            measured,
            screenChange);
    }

    /// <summary>
    /// <see cref="EnsureClickScreenStillCurrentAsync"/> 在动画页面上的判断：没换页（或连续 3 次判定换页，为避免停摆）返回 true。
    /// 日志写明用的是锚点还是整屏阈值：<c>[click] verify-anchor-ok / verify-anchor-changed</c>、
    /// <c>verify-animated-ok / verify-animated-changed</c>，兜底放行是 <c>verify-*-force</c>。
    /// </summary>
    private static bool VerifyAnimatedPageStillCurrent(
        ChaosModePage page,
        BgraFrame fresh,
        string message,
        TimeSpan age,
        double screenChange)
    {
        var anchors = FindAnimatedPageAnchors(page.Recognized.Lines, page.Frame.Width, page.Frame.Height);
        var verdict = JudgeAnimatedClick(page.Frame, fresh, anchors, screenChange);
        var tag = verdict.UsedAnchors ? "verify-anchor" : "verify-animated";
        var detail = verdict.Describe();
        if (!verdict.Changed)
        {
            page.Context.LogInfo(
                $"[click] {tag}-ok msg=\"{message}\" 帧龄={age.TotalMilliseconds:0}ms {detail}",
                "analysis");
            return true;
        }

        page.State.ConsecutiveStaleClickBlocks++;
        var blocks = page.State.ConsecutiveStaleClickBlocks;
        if (blocks >= ClickFreshnessMaxBlocks)
        {
            page.Context.LogInfo(
                $"[click] {tag}-force msg=\"{message}\" 帧龄={age.TotalMilliseconds:0}ms {detail}，连续 {blocks} 次判定已换页，为避免停摆仍执行点击。",
                "analysis");
            page.Context.LogInfo(
                $"动画页面连续 {blocks} 次判定已换页（{detail}），为避免停摆仍执行点击「{message}」。",
                "warning");
            return true;
        }

        page.Context.LogInfo(
            $"[click] {tag}-changed msg=\"{message}\" 帧龄={age.TotalMilliseconds:0}ms {detail}，判定已换页，放弃本次点击，等新帧重新判断（连续第 {blocks} 次）。",
            "analysis");
        page.State.LastClickBlocked = true;
        return false;
    }

    /// <summary>一条锚点规则：文字（去空白后包含 / 以它开头）和文字中心所在的范围。</summary>
    private sealed record AnimatedClickAnchorRule(
        string Text,
        bool Prefix,
        double Left,
        double Right,
        double Top,
        double Bottom)
    {
        public bool Matches(OcrTextLine line, int width, int height)
        {
            var text = Normalize(line.Text);
            if (text.Length == 0
                || !(Prefix
                    ? text.StartsWith(Text, StringComparison.Ordinal)
                    : text.Contains(Text, StringComparison.Ordinal)))
            {
                return false;
            }

            var centerX = (line.Region.X + (line.Region.Width / 2d)) / width;
            var centerY = (line.Region.Y + (line.Region.Height / 2d)) / height;
            return centerX >= Left && centerX <= Right && centerY >= Top && centerY <= Bottom;
        }

        private static string Normalize(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                if (!char.IsWhiteSpace(character))
                {
                    builder.Append(character == ':' ? '：' : character);
                }
            }

            return builder.ToString();
        }
    }
}

/// <summary>一个锚点的笔画差异。</summary>
internal readonly record struct AnimatedClickAnchorChange(string Text, double Change);

/// <summary>动画页面第一道复核的结论：是否已换页、用的是锚点还是整屏阈值、比较的数值。</summary>
internal sealed record AnimatedClickVerdict(
    bool Changed,
    bool UsedAnchors,
    double Value,
    double Threshold,
    IReadOnlyList<AnimatedClickAnchorChange> Anchors,
    double ScreenChange)
{
    /// <summary>日志里的判断说明，例如「动画页面按锚点判断：「查看原件」1.2、「闪光：卡利戈」0.8，平均 1.0 ≤ 40（整屏差异 39.2 不作数）」。</summary>
    public string Describe()
    {
        var comparison = Changed ? ">" : "≤";
        var screen = double.IsNaN(ScreenChange) ? "-" : ScreenChange.ToString("0.0", CultureInfo.InvariantCulture);
        if (UsedAnchors)
        {
            var anchors = string.Join(
                "、",
                Anchors.Select(anchor => $"「{anchor.Text}」{anchor.Change.ToString("0.0", CultureInfo.InvariantCulture)}"));
            return $"动画页面按锚点判断：{anchors}，平均 {Value.ToString("0.0", CultureInfo.InvariantCulture)} {comparison} {Threshold:0}"
                   + $"（整屏差异 {screen} 不作数）";
        }

        return $"动画页面没有可用锚点，按动画页面整屏阈值判断：整屏差异 {screen} {comparison} {Threshold:0}";
    }
}
