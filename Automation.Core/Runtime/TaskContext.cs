using System.Diagnostics;
using Automation.Core.Configuration;
using Automation.Core.DeveloperTools;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Automation.Core.Runtime;

public sealed class TaskContext
{
    private static readonly IReadOnlyDictionary<string, object> EmptyTaskConfig =
        new Dictionary<string, object>(StringComparer.Ordinal);

    private readonly object _frameGate = new();
    private readonly Queue<string> _recentLogs = new();
    private const int MaxRecentLogs = 100;
    private DateTimeOffset _minimumNextFrameCapturedAt = DateTimeOffset.MinValue;
    private InputTiming? _lastInput;
    private long _inputCount;

    public TaskContext(
        string sessionId,
        UiProfile uiProfile,
        TargetCapabilities capabilities,
        IFrameSource frames,
        IInputSink input,
        IActivityReporter? activity = null,
        ITaskLogSink? logSink = null,
        IReadOnlyDictionary<string, object>? taskConfig = null,
        IOcrProvider? ocr = null,
        TaskConfigSchema? taskConfigSchema = null,
        IFeatureMatcher? featureMatcher = null,
        IRuntimeFeatureTemplateStore? runtimeFeatureTemplates = null,
        IDecisionSnapshotSink? decisionSnapshots = null,
        ITaskStopRequestSink? stopRequestSink = null,
        ITaskPauseRequestSink? pauseRequestSink = null,
        IFrameSampleArchiveSink? frameSamples = null,
        string? runId = null,
        IArchiveScreenshotSink? archiveScreenshots = null,
        IBranchCollectFrameSink? collectFrames = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("A session id is required.", nameof(sessionId));
        }

        SessionId = sessionId;
        UiProfile = uiProfile;
        Capabilities = capabilities;
        Frames = frames ?? throw new ArgumentNullException(nameof(frames));
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Activity = activity;
        LogSink = logSink;
        TaskConfig = taskConfig ?? EmptyTaskConfig;
        Ocr = ocr;
        Config = new TaskConfigReader(taskConfigSchema, TaskConfig);
        FeatureMatcher = featureMatcher;
        RuntimeFeatureTemplates = runtimeFeatureTemplates;
        DecisionSnapshots = decisionSnapshots;
        StopRequestSink = stopRequestSink;
        PauseRequestSink = pauseRequestSink;
        FrameSamples = frameSamples;
        RunId = string.IsNullOrWhiteSpace(runId) ? sessionId : runId;
        ArchiveScreenshots = archiveScreenshots;
        CollectFrames = collectFrames;
    }

    public string SessionId { get; }
    public UiProfile UiProfile { get; }
    public TargetCapabilities Capabilities { get; }
    public IFrameSource Frames { get; }
    public IInputSink Input { get; }

    /// <summary>
    /// Reports structured progress to the session runtime. GUI binds to the latest
    /// snapshot instead of parsing free-form log text.
    /// </summary>
    public IActivityReporter? Activity { get; }

    public ITaskLogSink? LogSink { get; }
    public IReadOnlyDictionary<string, object> TaskConfig { get; }
    public TaskConfigReader Config { get; }
    public IOcrProvider? Ocr { get; }
    public IFeatureMatcher? FeatureMatcher { get; }
    public IRuntimeFeatureTemplateStore? RuntimeFeatureTemplates { get; }
    public IDecisionSnapshotSink? DecisionSnapshots { get; }
    public ITaskStopRequestSink? StopRequestSink { get; }
    public ITaskPauseRequestSink? PauseRequestSink { get; }
    public IFrameSampleArchiveSink? FrameSamples { get; }
    public string RunId { get; }

    /// <summary>「存储数据收集完成」页面截图（每次进入一张）；测试和没有界面时为 null。</summary>
    public IArchiveScreenshotSink? ArchiveScreenshots { get; }

    /// <summary>分支预测采集的等待过程截图（diagnostics\collect-frames）；测试和没有界面时为 null。</summary>
    public IBranchCollectFrameSink? CollectFrames { get; }

    public T GetTaskConfig<T>(string key, T fallback)
        => Config.Get(key, fallback);

    /// <summary>
    /// 最后一次输入（点击、滑动、滚动、按键、文字）完成的时间；还没有输入过时为
    /// <see cref="DateTimeOffset.MinValue"/>。
    /// </summary>
    public DateTimeOffset LastInputCompletedAt => GetMinimumNextFrameCapturedAt();

    public bool RequestStop(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (StopRequestSink is null)
        {
            LogInfo("当前会话没有配置停止请求接收器，无法停止任务。", "warning");
            return false;
        }

        StopRequestSink.RequestStop(SessionId, reason.Trim());
        return true;
    }

    public bool RequestPause(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (PauseRequestSink is null)
        {
            LogInfo("当前会话没有配置暂停请求接收器，无法暂停任务。", "warning");
            return false;
        }

        return PauseRequestSink.RequestPause(SessionId, reason.Trim());
    }

    public ValueTask<FrameLease> GetLatestFrameAsync(CancellationToken cancellationToken = default)
        => Frames.GetLatestAsync(cancellationToken);

    /// <summary>
    /// Peek at the newest captured frame without consuming the source. Returns null when the
    /// source cannot peek (test doubles, unsupported providers) — callers must treat null as
    /// "cannot verify" and continue, never as "the screen changed".
    /// </summary>
    /// <summary>
    /// 主动抓一帧当前画面（消费者独占模型用）。只有真实帧源提供该能力，测试替身返回 null。
    /// </summary>
    public async ValueTask<FrameLease?> CaptureFrameNowAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => Frames is IFrameSourceCaptureNow captureNow
            ? await captureNow.CaptureNowAsync(timeout, cancellationToken).ConfigureAwait(false)
            : null;
    public FrameLease? TryPeekLatestFrame()
        => Frames is IFrameSourceSnapshot snapshot ? snapshot.TryPeekLatest() : null;

    /// <summary>
    /// 非阻塞取一张"比 afterSequence 新、且在最后一次输入之后拍摄"的缓存帧。
    /// 拿不到就返回 null，调用方再去主动抓帧；测试替身不支持该能力时同样返回 null。
    /// </summary>
    public FrameLease? TryTakeFreshFrame(long afterSequence)
        => Frames is IFrameSourceFreshFrame fresh
            ? fresh.TryTakeFresh(afterSequence, GetMinimumNextFrameCapturedAt())
            : null;

    public async ValueTask<FrameLease> GetNextFrameAsync(
        long afterSequence,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        var cursor = afterSequence;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("等待输入后的新画面超时。");
            }

            var frame = await Frames
                .WaitNextAsync(cursor, remaining, cancellationToken)
                .ConfigureAwait(false);
            var minimumCapturedAt = GetMinimumNextFrameCapturedAt();
            if (frame.CapturedAt >= minimumCapturedAt)
            {
                return frame;
            }

            cursor = Math.Max(cursor, frame.Sequence);
            frame.Dispose();
        }
    }

    // 批次 W7：每次输入只多读几次 Stopwatch（不改变输入的顺序和时机），结果放在 LastInput。
    public async ValueTask ClickRelativeAsync(
        RelativePoint point,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var sinkBefore = LastSinkSequence();
        await Input.ClickAsync(point.Clamp(), cancellationToken).ConfigureAwait(false);
        var sent = Stopwatch.GetTimestamp();
        MarkInputCompleted();
        RecordInput(InputCallKinds.Click, started, sent, sinkBefore);
    }

    public async ValueTask SwipeRelativeAsync(
        RelativePoint from,
        RelativePoint to,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var sinkBefore = LastSinkSequence();
        await Input
            .SwipeAsync(from.Clamp(), to.Clamp(), duration, cancellationToken)
            .ConfigureAwait(false);
        var sent = Stopwatch.GetTimestamp();
        MarkInputCompleted();
        RecordInput(InputCallKinds.Swipe, started, sent, sinkBefore);
    }

    public async ValueTask ScrollRelativeAsync(
        RelativePoint point,
        int wheelNotches,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var sinkBefore = LastSinkSequence();
        await Input.ScrollAsync(point.Clamp(), wheelNotches, cancellationToken).ConfigureAwait(false);
        var sent = Stopwatch.GetTimestamp();
        MarkInputCompleted();
        RecordInput(InputCallKinds.Scroll, started, sent, sinkBefore);
    }

    public async ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var sinkBefore = LastSinkSequence();
        await Input.KeyAsync(key, cancellationToken).ConfigureAwait(false);
        var sent = Stopwatch.GetTimestamp();
        MarkInputCompleted();
        RecordInput(InputCallKinds.Key, started, sent, sinkBefore);
    }

    public async ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var sinkBefore = LastSinkSequence();
        await Input.TextAsync(text, cancellationToken).ConfigureAwait(false);
        var sent = Stopwatch.GetTimestamp();
        MarkInputCompleted();
        RecordInput(InputCallKinds.Text, started, sent, sinkBefore);
    }

    /// <summary>
    /// 最近一次成功发出的输入的耗时（批次 W7）；还没有输入时为 null。输入通道实现了
    /// <see cref="IInputDiagnosticsProvider"/> 时带上通道自己的细分。
    /// </summary>
    public InputTiming? LastInput
    {
        get
        {
            lock (_frameGate)
            {
                return _lastInput;
            }
        }
    }

    public Task SleepAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay));
        }

        return Task.Delay(delay, cancellationToken);
    }

    public void LogInfo(string message, string? tag = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var logEntry = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{tag ?? "info"}] {message}";
        lock (_recentLogs)
        {
            _recentLogs.Enqueue(logEntry);
            while (_recentLogs.Count > MaxRecentLogs)
            {
                _recentLogs.Dequeue();
            }
        }

        LogSink?.Log(SessionId, message, tag);
    }

    public void LogDebug(string message)
        => LogInfo(message, "debug");

    public IReadOnlyList<string> GetRecentLogs()
    {
        lock (_recentLogs)
        {
            return _recentLogs.ToArray();
        }
    }
    private DateTimeOffset GetMinimumNextFrameCapturedAt()
    {
        lock (_frameGate)
        {
            return _minimumNextFrameCapturedAt;
        }
    }

    private void MarkInputCompleted()
    {
        lock (_frameGate)
        {
            _minimumNextFrameCapturedAt = DateTimeOffset.Now;
        }
    }

    private long LastSinkSequence()
        => (Input as IInputDiagnosticsProvider)?.LastCall?.Sequence ?? 0;

    /// <summary>
    /// 记下这次输入的耗时。通道的 LastCall 序号没有前进（通道不提供细分，或别的调用方插了进来）时不带通道细分。
    /// </summary>
    private void RecordInput(string kind, long started, long sent, long sinkSequenceBefore)
    {
        var marked = Stopwatch.GetTimestamp();
        var sink = (Input as IInputDiagnosticsProvider)?.LastCall;
        if (sink is not null && sink.Sequence <= sinkSequenceBefore)
        {
            sink = null;
        }

        lock (_frameGate)
        {
            _lastInput = new InputTiming(
                ++_inputCount,
                kind,
                Stopwatch.GetElapsedTime(started, sent).TotalMilliseconds,
                Stopwatch.GetElapsedTime(sent, marked).TotalMilliseconds,
                sink);
        }
    }
}
