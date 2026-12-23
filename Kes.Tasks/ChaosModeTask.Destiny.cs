using Automation.Core.DeveloperTools;
using Automation.Core.Vision;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    // Python handle_destiny_choice (utils.py:2083)：命运选择奖励页面。
    private static async ValueTask<bool> HandleDestinyChoiceAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var prompt = FindBoxAtPoint(page, 0.499, 0.932);
        if (prompt is null || !ContainsAny(page, prompt, "请选择你的命运"))
        {
            return false;
        }

        page.Context.LogInfo("检测到命运选择奖励，进行相应操作。", "activity");

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.DestinyChoiceReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        // 三张命运卡的标题（掌控/主宰/共情）位于卡面中下部，y≈0.55~0.62；
        // 原来的 0.474~0.600 太窄，标题被裁掉，日志反复“未识别到可选命运标题”。
        // 命运卡选中之后确认按钮会变橙：这一页由本处理器闭环完成"选卡 → 确认"，
        // 不再依赖 confirm 路由（它现在是最后兜底，轮不到）。
        var confirmState = FindFooterConfirmButtonState(page);
        if (confirmState.State == ConfirmButtonState.Enabled && confirmState.Point is not null)
        {
            page.Context.LogInfo("命运已选中，点击确认。", "activity");
            await ClickPointAsync(page, confirmState.Point.Value, "确认选择的命运", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var titleRegion = new RelativeRegion(0.14, 0.45, 0.86, 0.68);
        var titles = page.Recognized.Lines
            .Where(line => titleRegion.Contains(line, page.Frame.Width, page.Frame.Height))
            .Where(line => line.Text.Trim().Length > 1)
            .Where(line => !MatchesAny(page, line, "确认")
                           && !MatchesAny(page, line, "返回")
                           && !MatchesAny(page, line, "跳过")
                           && !line.Text.Contains("请选择你的命运", StringComparison.Ordinal)
                           && !line.Text.Contains("請選擇你的命運", StringComparison.Ordinal))
            .ToArray();
        if (titles.Length == 0)
        {
            page.Context.LogInfo("命运选择页面未识别到可选命运标题。", "warning");
            return false;
        }

        var chosen = titles.Length == 1
            ? titles[0]
            : titles[Random.Shared.Next(titles.Length)];
        page.Context.LogInfo($"随机选择命运: {chosen.Text}", "activity");
        await ClickTextAsync(page, chosen, $"选择命运「{chosen.Text}」", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }
}