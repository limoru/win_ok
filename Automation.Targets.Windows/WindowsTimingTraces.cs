using System.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Targeting;

namespace Automation.Targets.Windows;

/// <summary>
/// 找目标窗口句柄（每次点击、每次抓帧都会找一次）。<paramref name="trace"/> 不为 null 时把耗时细分记进去；
/// 只计时，不改变查找本身。
/// </summary>
internal delegate nint WindowHandleResolver(WindowResolveTrace? trace);

/// <summary>
/// 批次 W7：一次找句柄的计数和耗时（Stopwatch 刻度）。由调用方新建、传给
/// <see cref="WindowsTargetDiscovery.TryResolveWindowHandle(TargetBinding, out nint, WindowResolveTrace?)"/>，只在调用线程上用。
/// </summary>
internal sealed class WindowResolveTrace
{
    public bool FixedHandle { get; set; }
    public bool CachedHandle { get; set; }
    public int Windows { get; set; }
    public int ProcessQueries { get; set; }
    public long ProcessNameTicks { get; set; }
    public int PathQueries { get; set; }
    public long ProcessPathTicks { get; set; }
    public long MatchTicks { get; set; }

    public WindowResolveStats ToStats(double totalMs, bool found)
        => new(
            totalMs,
            FixedHandle,
            Windows,
            ProcessQueries,
            TimingMath.Milliseconds(ProcessNameTicks),
            PathQueries,
            TimingMath.Milliseconds(ProcessPathTicks),
            TimingMath.Milliseconds(MatchTicks),
            found,
            CachedHandle);
}

internal static class TimingMath
{
    public static double Milliseconds(long ticks)
        => ticks * 1000d / Stopwatch.Frequency;

    public static double Since(long started, long now)
        => Milliseconds(now - started);
}

/// <summary>
/// 批次 W7：一次输入在 <see cref="WindowsInputDispatcher"/> 里的分段计时。各段首尾相接：
/// 进入 → 拿到串行锁 → 找到句柄 → PostMessage 发完（或失败）→ 前台 SendInput 发完。
/// </summary>
internal sealed class InputCallTimer(string kind)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _gateAcquired;
    private long _resolved;
    private long _mark;
    private double? _postMs;

    public string Kind { get; } = kind;

    public WindowResolveTrace Resolve { get; } = new();

    public void GateAcquired()
    {
        _gateAcquired = Stopwatch.GetTimestamp();
        _mark = _gateAcquired;
    }

    public void Resolved()
    {
        _resolved = Stopwatch.GetTimestamp();
        _mark = _resolved;
    }

    /// <summary>PostMessage 失败、要退回前台：记下 PostMessage 那一步花的时间。</summary>
    public void PostFailed()
    {
        var now = Stopwatch.GetTimestamp();
        _postMs = TimingMath.Since(_mark, now);
        _mark = now;
    }

    public InputCallStats Posted(long sequence)
    {
        var now = Stopwatch.GetTimestamp();
        return Build(sequence, InputCallMethods.Post, TimingMath.Since(_mark, now), null, now);
    }

    public InputCallStats SentForeground(long sequence)
    {
        var now = Stopwatch.GetTimestamp();
        return Build(sequence, InputCallMethods.Foreground, _postMs, TimingMath.Since(_mark, now), now);
    }

    private InputCallStats Build(long sequence, string method, double? postMs, double? foregroundMs, long now)
    {
        var resolveMs = TimingMath.Since(_gateAcquired, _resolved);
        return new InputCallStats(
            sequence,
            Kind,
            method,
            TimingMath.Since(_started, _gateAcquired),
            resolveMs,
            Resolve.ToStats(resolveMs, true),
            postMs,
            foregroundMs,
            TimingMath.Since(_started, now));
    }
}

/// <summary>
/// 批次 W7：一次抓帧在 <see cref="WindowsFrameSource"/> 抓帧循环里的分段计时。抓取 / 转换由具体抓帧方式累加；
/// 先试的方式失败或全黑时，<see cref="Failed"/> 把那次尝试的整段时间记成 fallback，并清掉它累加的抓取 / 转换。
/// </summary>
internal sealed class CaptureTimer(long started)
{
    private long _resolved;
    private long _grabTicks;
    private long _convertTicks;
    private long _fallbackTicks;
    private bool _fellBack;

    public WindowResolveTrace Resolve { get; } = new();

    public void Resolved() => _resolved = Stopwatch.GetTimestamp();

    public void AddGrab(long ticks) => _grabTicks += ticks;

    public void AddConvert(long ticks) => _convertTicks += ticks;

    /// <summary>从 <paramref name="attemptStarted"/> 开始的那次尝试没有出图（失败或全黑），换下一种方式。</summary>
    public void Failed(long attemptStarted)
    {
        _fallbackTicks += Stopwatch.GetTimestamp() - attemptStarted;
        _fellBack = true;
        _grabTicks = 0;
        _convertTicks = 0;
    }

    /// <summary>这一帧已经抓好：组装细分。只是诊断数据，出错返回 null，不能让这一帧丢掉。</summary>
    public FrameCaptureStats? TryBuild(
        WindowsCaptureMethod method,
        string wake,
        double waitMs,
        int waitPlanMs)
    {
        try
        {
            var now = Stopwatch.GetTimestamp();
            var resolveMs = TimingMath.Since(started, _resolved);
            return new FrameCaptureStats(
                method.ToString(),
                wake,
                waitMs,
                waitPlanMs,
                resolveMs,
                Resolve.ToStats(resolveMs, found: true),
                TimingMath.Milliseconds(_grabTicks),
                TimingMath.Milliseconds(_convertTicks),
                _fellBack ? TimingMath.Milliseconds(_fallbackTicks) : null,
                TimingMath.Since(started, now));
        }
        catch
        {
            return null;
        }
    }
}
