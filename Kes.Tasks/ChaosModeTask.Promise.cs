using Automation.Core.Runtime;
using Automation.Core.Targeting;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    private static readonly RelativeRegion PromiseCardRegion = new(0.24, 0.45, 0.74, 0.70);

    private static readonly RelativeRegion PromiseRefreshRegion = new(0.20, 0.75, 0.70, 0.86);

    private static readonly RelativePoint PromiseConfirmFallback = new(0.885, 0.905);

    /// <summary>凝结于雪上的约定：两种约定都会被铭记，所以这里只决定是否刷新再确认。</summary>
    private static bool IsSnowPromisePage(ChaosModePage page)
        => page.Recognized.Lines.Any(line =>
            line.Text.Contains("都将被铭记", StringComparison.Ordinal)
            || line.Text.Contains("都將被銘記", StringComparison.Ordinal));

    private static async ValueTask<bool> HandleSnowPromiseAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var priority = page.Context.Config
            .GetStringList("约定优先级")
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToArray();
        var candidates = ReadPromiseCandidates(page);
        page.Context.LogDebug(
            "约定候选：" + string.Join(
                " | ",
                candidates.Select(candidate => $"{candidate.Name}：{TruncateForLog(candidate.Description, 30)}")));

        if (priority.Length > 0)
        {
            (string Name, string Description)? matched = null;
            foreach (var candidate in candidates)
            {
                if (priority.Any(name => MatchesPromisePriority(candidate, name)))
                {
                    matched = candidate;
                    break;
                }
            }

            if (matched is not null)
            {
                page.Context.LogInfo($"约定命中优先级「{matched.Value.Name}」，直接确认。", "activity");
                return await ConfirmPromiseAsync(page, cancellationToken).ConfigureAwait(false);
            }

            var refresh = FindPromiseRefreshPoint(page);
            if (refresh is not null)
            {
                page.State.SnowPromiseRefreshPoints.Add(refresh.Value.X);
                page.Context.LogInfo(
                    $"约定未命中优先级（{string.Join("、", priority)}），点击重新搜索。",
                    "activity");
                await ClickPointAsync(page, refresh.Value, "重新搜索约定", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            page.Context.LogInfo(
                $"约定未命中优先级「{string.Join("、", priority)}」，重新搜索已用完，点击确认。",
                "warning");
        }

        return await ConfirmPromiseAsync(page, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<bool> ConfirmPromiseAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var state = FindFooterConfirmButtonState(page);
        var point = state.State == ConfirmButtonState.Enabled && state.Point is not null
            ? state.Point.Value
            : PromiseConfirmFallback;
        page.Context.LogInfo("确认约定（两种约定都会被铭记）。", "activity");
        await ClickPointAsync(page, point, "确认约定", cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static IReadOnlyList<(string Name, string Description)> ReadPromiseCandidates(
        ChaosModePage page)
    {
        var lines = page.Recognized.Lines
            .Where(line => PromiseCardRegion.Contains(line, page.Frame.Width, page.Frame.Height))
            .OrderBy(line => line.Region.X)
            .ToArray();
        var result = new List<(string, string)>();
        for (var index = 0; index < lines.Length; index++)
        {
            var text = lines[index].Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            // 每张卡：第一行是名称（牺牲/强迫），其余是描述
            if (text.Length <= 6 && !text.Contains('，', StringComparison.Ordinal))
            {
                var description = index + 1 < lines.Length ? lines[index + 1].Text.Trim() : string.Empty;
                result.Add((text, description));
            }
        }

        return result;
    }

    private static RelativePoint? FindPromiseRefreshPoint(ChaosModePage page)
    {
        var refresh = page.Recognized.Lines
            .Where(line => PromiseRefreshRegion.Contains(line, page.Frame.Width, page.Frame.Height))
            .Where(line => line.Text.Contains("重新搜索", StringComparison.Ordinal)
                           || line.Text.Contains("重新搜尋", StringComparison.Ordinal))
            .FirstOrDefault(line => !page.State.SnowPromiseRefreshPoints.Any(
                used => Math.Abs(used - ((line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width)) < 0.02));
        return refresh is null
            ? null
            : new RelativePoint(
                (refresh.Region.X + (refresh.Region.Width / 2d)) / page.Frame.Width,
                (refresh.Region.Y + (refresh.Region.Height / 2d)) / page.Frame.Height);
    }

    private static bool MatchesPromisePriority((string Name, string Description) candidate, string priority)
    {
        var keyword = string.Concat(priority.Where(character => !char.IsWhiteSpace(character)));
        var haystack = $"{candidate.Name}：{candidate.Description}";
        return keyword.Length > 0 && ChaosCardRecognition.IsSubsequence(keyword, haystack);
    }
}
