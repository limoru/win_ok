using System.Diagnostics;
using System.Text.Json;
using Automation.Core.Targeting;

namespace Kes.Tasks;

/// <summary>
/// 路由样本采集（预测式区域 OCR 的第一步，只收集不影响现有行为）：
/// 每次点击发出后记一行 JSON：什么时候、哪个 route、什么动作、点了相对坐标哪里、帧序号、当时的 PageStateKey。
/// 与 branch-prediction.jsonl 的 from/to route 按时间+帧序号对齐，即可统计
/// 「某 route 点击后 → 到哪个 route → 下一屏第一下大概点哪」。
///
/// 和 branch-prediction.jsonl 一样走日志通道（tag <see cref="RouteSampleLogTag"/>），由界面的日志写入器
/// 异步写到同一目录的 logs\route-samples.jsonl；任务本身不碰文件，单元测试也不会往诊断文件里写假数据。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>界面按这个 tag 把样本写进 logs\route-samples.jsonl（见 MainWindowViewModel）。</summary>
    public const string RouteSampleLogTag = "route-sample";

    private sealed record RouteClickSample(
        DateTimeOffset At,
        string Route,
        string Action,
        double X,
        double Y,
        long Frame,
        string StateKey);

    /// <param name="timing">批次 W7：点击的分段计时；这里补上写路由样本（smp）和采集 OnClick（col）两段。</param>
    private static void WriteClickSample(ChaosModePage page, RelativePoint point, string message, ClickTiming? timing = null)
    {
        var started = Stopwatch.GetTimestamp();
        page.State.LastClickRelativeX = point.X;
        page.State.LastClickRelativeY = point.Y;
        var sample = new RouteClickSample(
            DateTimeOffset.Now,
            page.State.CurrentRouteId ?? string.Empty,
            message ?? string.Empty,
            Math.Round(point.X, 3),
            Math.Round(point.Y, 3),
            page.FrameSequence,
            page.Observation?.StateKey.Value ?? string.Empty);
        page.Context.LogInfo(JsonSerializer.Serialize(sample, BranchLogJsonOptions), RouteSampleLogTag);
        var sampled = Stopwatch.GetTimestamp();
        if (timing is not null)
        {
            timing.SampleMs = Stopwatch.GetElapsedTime(started, sampled).TotalMilliseconds;
            timing.BeforeCollectMs = Stopwatch.GetElapsedTime(timing.Started, sampled).TotalMilliseconds;
        }

        // 分支预测数据采集的 action 记录（ChaosModeTask.Collect.cs）；随后的 MarkInputDispatched 不再重复记。
        page.Collector?.OnClick(page, point, message ?? string.Empty, timing);
        if (timing is not null)
        {
            timing.CollectMs = Stopwatch.GetElapsedTime(sampled).TotalMilliseconds;
        }
    }
}
