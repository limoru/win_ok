using Automation.Core.Targeting;

namespace Automation.Core.Runtime;

/// <summary>
/// <see cref="TaskContext"/> 里最近一次输入的耗时（只计时，不影响输入本身）。
/// </summary>
/// <param name="Sequence">这个上下文发出的第几次输入（从 1 起）。</param>
/// <param name="Kind">输入种类（<see cref="InputCallKinds"/>）。</param>
/// <param name="CallMs">等输入通道发完（<c>IInputSink.ClickAsync</c> 等）的毫秒数。</param>
/// <param name="MarkMs">记下「输入完成时间」（之后的帧必须在它之后拍）的毫秒数。</param>
/// <param name="Sink">输入通道自己的细分（找窗口、PostMessage …）；通道不提供（测试替身）时为 null。</param>
public sealed record InputTiming(
    long Sequence,
    string Kind,
    double CallMs,
    double MarkMs,
    InputCallStats? Sink);
