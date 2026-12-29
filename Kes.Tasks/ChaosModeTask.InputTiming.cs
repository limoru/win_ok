using System.Diagnostics;
using Automation.Core.Diagnostics;
using Automation.Core.Runtime;
using Automation.Core.Targeting;

namespace Kes.Tasks;

/// <summary>
/// 批次 W7：点击 / 拖动 / 滚动 / 按键的耗时细分（只计时，不改变输入的顺序和时机）。
/// 实机 2026-12-28 每次点击 <c>[click] sent … input≈807ms</c> 几乎是常数，这里把它拆开：
/// 点击前日志、TaskContext 等输入通道（通道里再拆成等串行锁、找窗口、PostMessage / 前台 SendInput）、
/// 记输入完成时间、写路由样本、采集 OnClick。写进 analysis 日志的 <c>[click] sent</c> / <c>[input] sent</c> 行
/// 和采集 action 记录的 <c>in</c>（字段见 18-frame-branch-prediction.md）。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>一次点击在 <see cref="ClickPointAsync"/> 里的分段计时（只在帧循环线程上用）。</summary>
    private sealed class ClickTiming(long started)
    {
        /// <summary>开始计时（点击前日志之前）的 Stopwatch 时间戳，即原来 <c>input=</c> 的起点。</summary>
        public long Started { get; } = started;

        public double LogMs { get; set; }

        /// <summary>TaskContext 记下的这次点击（含输入通道的细分）。</summary>
        public InputTiming? Input { get; set; }

        public double? SampleMs { get; set; }

        /// <summary>从 <see cref="Started"/> 到开始采集 OnClick。</summary>
        public double? BeforeCollectMs { get; set; }

        public double? CollectMs { get; set; }

        /// <summary>点击前日志写完、马上要调用输入时调用。</summary>
        public void LogsWritten() => LogMs = Stopwatch.GetElapsedTime(Started).TotalMilliseconds;
    }

    /// <summary>
    /// <c>[click] sent</c> 行 <c>input=NNNms</c> 之后的细分，例如
    /// <c> log=0.1 call=801.7 via=post gate=0.0 res=801.3(win=143 q=21 name=3.2 pq=1 path=797.0 hit=797.9) post=0.2 mark=0.0 smp=0.1 col=0.2</c>。
    /// </summary>
    private static string FormatClickTiming(ClickTiming timing)
        => $" log={InputTimingFormat.Tenths(timing.LogMs)}"
           + InputTimingFormat.FormatInput(timing.Input)
           + $" smp={(timing.SampleMs is { } sample ? InputTimingFormat.Tenths(sample) : "-")}"
           + $" col={(timing.CollectMs is { } collect ? InputTimingFormat.Tenths(collect) : "-")}";

    /// <summary>
    /// 拖动、滚动、按键（非点击）发出后由 <see cref="ChaosModePage.MarkInputDispatched"/> 调用：写一行
    /// <c>[input] sent kind=… msg="…" input=NNNms</c> + 细分。点击已经在 <c>[click] sent</c> 行里写过，这里跳过；
    /// 同一次输入只写一次。
    /// </summary>
    private static void LogNonClickInputSent(ChaosModePage page, string description, ref long loggedSequence)
    {
        var input = page.Context.LastInput;
        if (input is null
            || input.Sequence == loggedSequence
            || string.Equals(input.Kind, InputCallKinds.Click, StringComparison.Ordinal))
        {
            return;
        }

        loggedSequence = input.Sequence;
        page.Context.LogInfo(
            $"[input] sent kind={input.Kind} msg=\"{description}\" input={input.CallMs + input.MarkMs:0}ms"
            + InputTimingFormat.FormatInput(input),
            "analysis");
    }

    /// <summary>action 记录的 <c>in</c>：点击用 ClickPointAsync 测得的各段；非点击只有 TaskContext 和输入通道的各段。</summary>
    private static BranchCollectInputTiming? BuildCollectInputTiming(
        InputTiming? input,
        ClickTiming? click,
        long collectStarted)
    {
        if (input is null && click is null)
        {
            return null;
        }

        return new BranchCollectInputTiming
        {
            Kind = input?.Kind ?? InputCallKinds.Click,
            LogMs = click?.LogMs,
            CallMs = input?.CallMs,
            MarkMs = input?.MarkMs,
            Sink = input?.Sink,
            SampleMs = click?.SampleMs,
            TotalMs = click is not null ? click.BeforeCollectMs : input!.CallMs + input.MarkMs,
            CollectStartedTimestamp = collectStarted
        };
    }
}
