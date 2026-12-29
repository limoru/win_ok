using System.Diagnostics;
using System.Reflection;
using Automation.Core.Diagnostics;
using Automation.Core.Dispatching;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 分支预测数据采集（实机连续运行，只收集、不影响任何决策）：
/// 每次运行开始一条 run 记录，每个经过完整路由的决策帧一条 frame 记录（整页 OCR 行、路由、耗时、
/// 上一次输入），每次真正发出的输入一条 action 记录。记录格式见 <see cref="BranchCollectRecorder"/>
/// 和 18-frame-branch-prediction.md「数据采集（实机连续运行）」。
///
/// 和 route-sample 一样走日志通道（tag <see cref="CollectLogTag"/>），由界面写到
/// logs\collect\collect-yyyyMMdd.jsonl；任务本身不碰文件，单元测试不会写出假数据。
/// 直接交给 <see cref="TaskContext.LogSink"/>，不进 <see cref="TaskContext.GetRecentLogs"/>
/// （决策快照里的「最近日志」不会被整页 OCR 行挤掉）。
/// 采集里的任何异常都吞掉，最多每 5 分钟记一条 warning，绝不影响帧循环。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>界面按这个 tag 把记录写进 logs\collect\collect-yyyyMMdd.jsonl（见 MainWindowViewModel）。</summary>
    public const string CollectLogTag = BranchCollectFormat.LogTag;

    private readonly BranchCollectSession _collect = new();

    /// <summary>
    /// 本帧的 frame 记录。所有参数都是本帧已经算好的值；这里只读不写，异常吞掉。
    /// </summary>
    private void CollectFrame(
        TaskContext context,
        IOcrProvider ocr,
        FrameLease frameLease,
        ChaosModePage page,
        string? consumerId,
        string source,
        bool stableMode,
        FramePublishResult publishResult,
        FrameChange frameChange,
        double frameWaitMs,
        double ocrMs,
        OcrCallStats ocrStats,
        double routeMs,
        double predicatesMs)
    {
        if (context.LogSink is null)
        {
            return;
        }

        try
        {
            // 复用识别结果的帧没有调用 OCR；测试替身不提供 OCR 统计。两种情况都写 null，不写过期的统计。
            var hasOcrStats = ocr is IOcrDiagnosticsProvider
                              && !string.Equals(source, BranchCollectSource.Reuse, StringComparison.Ordinal);
            var line = _collect.Recorder.BuildFrame(new BranchCollectFrameInfo
            {
                SessionId = context.SessionId,
                RunId = context.RunId,
                Sequence = frameLease.Sequence,
                CapturedAt = frameLease.CapturedAt,
                Width = page.Frame.Width,
                Height = page.Frame.Height,
                Stable = stableMode,
                Source = source,
                Route = consumerId,
                Routes = page.Observation.RouteIds,
                Publish = publishResult.Kind.ToString(),
                Fingerprint = page.Observation.Fingerprint.Value,
                Change = frameChange.Full,
                WaitMs = frameWaitMs,
                OcrMs = ocrMs,
                DetectMs = hasOcrStats ? ocrStats.DetectMs : null,
                RecognizeMs = hasOcrStats ? ocrStats.RecognizeMs : null,
                RouteMs = routeMs,
                PredicatesMs = predicatesMs,
                Boxes = hasOcrStats ? ocrStats.BoxCount : null,
                LineCount = hasOcrStats ? ocrStats.LineCount : null,
                // 批次 W7：这一帧的抓帧耗时细分（真实帧源才有）。
                Capture = (frameLease as IFrameCaptureDiagnostics)?.CaptureStats,
                Lines = page.Recognized.Lines
            });
            context.LogSink.Log(context.SessionId, line, CollectLogTag);
        }
        catch (Exception exception)
        {
            _collect.ReportFailure(context, exception);
        }
    }

    /// <summary>
    /// 一次输入之后的稳定模式等待（settle 记录 + 等待过程截图）。由 <see cref="BranchCollectSession.BeginSettle"/>
    /// 创建，只在帧循环线程上用；只记录，不改变等待。轮询帧在这里只留引用（不复制、不缩小），
    /// 缩小和写盘在 <see cref="IBranchCollectFrameSink"/> 的后台线程里做。
    /// </summary>
    private sealed class SettleTrace
    {
        private readonly List<BranchCollectSettlePoll> _polls = [];
        private readonly List<FrameSignature?> _pollSignatures = [];
        private readonly List<BranchCollectFrameShot>? _shots;
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly FrameSignature? _decisionSignature;
        private FrameSignature? _lastPollSignature;
        private FrameSignature? _finalSignature;
        private BgraFrame? _lastPollFrame;
        private bool _lastPollShot;
        private long _lastPollSequence = -1;

        public SettleTrace(
            BranchCollectSettleInfo info,
            FrameSignature? decisionSignature,
            BgraFrame? decisionFrame,
            bool passed,
            string? quotaKey)
        {
            Info = info;
            _decisionSignature = decisionSignature;
            Passed = passed;
            QuotaKey = quotaKey;
            Stop = info.Adaptive ? BranchCollectSettleStop.Deadline : BranchCollectSettleStop.Off;
            if (quotaKey is not null && decisionFrame is not null)
            {
                _shots = [new BranchCollectFrameShot(0, 0, decisionFrame)];
            }
        }

        /// <summary>开始时已知的字段（输入时间、决策帧、动作、设定值）；其余在 <see cref="Build"/> 里补。</summary>
        public BranchCollectSettleInfo Info { get; }

        /// <summary>开始取帧时「输入 + 设定值」已经过了。</summary>
        public bool Passed { get; }

        /// <summary>这次等待占用的截图名额（route + 动作）；不存截图为 null。</summary>
        public string? QuotaKey { get; }

        public bool Sampling => _shots is not null;

        /// <summary>
        /// 一次等待最多存几张（决策帧 + 轮询帧 + 最后的帧）：设定值很长、抓帧又快时轮询帧可能有二三十张，
        /// 每张整帧 5.8 MB 的引用要留到后台写完，所以只留前 10 张轮询帧（polls 里照样全记）。
        /// </summary>
        internal const int MaxShotsPerWait = 12;

        public IReadOnlyList<BranchCollectFrameShot> Shots => _shots ?? (IReadOnlyList<BranchCollectFrameShot>)[];

        public string Stop { get; set; }

        public bool Early { get; set; }

        public int Rejected { get; set; }

        /// <summary>最后那一帧是主动抓的：那次抓帧耗时（毫秒）。取的是后台抓帧循环的帧时保持 null。</summary>
        public double? FinalCaptureMsHint { get; set; }

        private long? FinalSequence { get; set; }

        private DateTimeOffset? FinalCapturedAt { get; set; }

        private double FinalChangeFromDecision { get; set; } = double.NaN;

        private double FinalChangeFromPrevious { get; set; } = double.NaN;

        private double? FinalCaptureMs { get; set; }

        /// <summary>一次自适应轮询（不论这一帧合不合格）。<paramref name="frame"/> 只在存截图时留引用。</summary>
        public void Poll(
            FrameLease captured,
            BgraFrame? frame,
            FrameSignature? signature,
            double changeFromDecision,
            double changeFromPrevious,
            double captureMs)
        {
            var milliseconds = (captured.CapturedAt - Info.InputAt).TotalMilliseconds;
            // 批次 W7：第 6 项是这张轮询帧的抓帧耗时细分（真实帧源才有）。
            _polls.Add(new BranchCollectSettlePoll(
                milliseconds,
                changeFromDecision,
                changeFromPrevious,
                captureMs,
                Capture: (captured as IFrameCaptureDiagnostics)?.CaptureStats));
            _pollSignatures.Add(signature);
            if (signature is not null)
            {
                _lastPollSignature = signature;
            }

            _lastPollSequence = captured.Sequence;
            _lastPollFrame = frame;
            _lastPollShot = false;
            // 留一个位置给最后拿去做决策的帧。
            if (_shots is not null && frame is not null && _shots.Count < MaxShotsPerWait - 1)
            {
                _lastPollShot = true;
                _shots.Add(new BranchCollectFrameShot(_shots.Count, RoundMilliseconds(milliseconds), frame));
            }
        }

        /// <summary>
        /// 最后拿去做决策的帧。提前结束时就是最后一张轮询帧（已经记过）；否则算一次与决策帧、最后一张轮询帧的差异，
        /// 存截图时把它也放进去。
        /// </summary>
        public void Final(FrameLease lease, double? captureMs)
        {
            FinalSequence = lease.Sequence;
            FinalCapturedAt = lease.CapturedAt;
            FinalCaptureMs = captureMs;
            if (lease.Sequence == _lastPollSequence && _polls.Count > 0)
            {
                var last = _polls[^1];
                FinalChangeFromDecision = last.ChangeFromDecision;
                FinalChangeFromPrevious = last.ChangeFromPrevious;
                FinalCaptureMs = captureMs ?? last.CaptureMs;
                _finalSignature = _lastPollSignature;
                // 轮询帧太多、最后一张没留：把它（就是决策用的帧）补上。
                if (_shots is not null && !_lastPollShot && _lastPollFrame is not null)
                {
                    _shots.Add(new BranchCollectFrameShot(_shots.Count, RoundMilliseconds(last.Milliseconds), _lastPollFrame));
                }

                return;
            }

            if (lease is not IBgraFrameLease bgra)
            {
                return;
            }

            var signature = FrameSignature.Compute(bgra.Frame);
            _finalSignature = signature;
            FinalChangeFromDecision = signature.MeanAbsoluteDifference(_decisionSignature);
            FinalChangeFromPrevious = signature.MeanAbsoluteDifference(_lastPollSignature);
            if (_shots is not null)
            {
                var milliseconds = RoundMilliseconds((lease.CapturedAt - Info.InputAt).TotalMilliseconds);
                _shots.Add(new BranchCollectFrameShot(_shots.Count, milliseconds, bgra.Frame));
            }
        }

        public BranchCollectSettleInfo Build(string end, string? images, int imageCount, string? imageSkip)
            => Info with
            {
                // 每张轮询帧与最后拿去做决策的帧比一次：离线判断「那时画面是不是已经是最后的样子」。
                Polls = _polls
                    .Select((poll, index) => poll with
                    {
                        ChangeFromFinal = _pollSignatures[index]?.MeanAbsoluteDifference(_finalSignature) ?? double.NaN
                    })
                    .ToArray(),
                Stop = Stop,
                End = end,
                Rejected = Rejected,
                FinalSequence = FinalSequence,
                FinalCapturedAt = FinalCapturedAt,
                FinalChangeFromDecision = FinalChangeFromDecision,
                FinalChangeFromPrevious = FinalChangeFromPrevious,
                FinalCaptureMs = FinalCaptureMs,
                WaitMs = Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
                Images = images,
                ImageCount = imageCount,
                ImageSkip = imageSkip
            };

        private static long RoundMilliseconds(double milliseconds)
            => double.IsFinite(milliseconds) ? (long)Math.Round(milliseconds, MidpointRounding.AwayFromZero) : 0;
    }

    /// <summary>
    /// 采集状态：记录构建器、当前消费者（action 记录的 route/key）、点击去重和失败限流。
    /// 消费者在 _frameActionGate 里串行执行，输入相关的字段只在消费者里读写；仍加锁以防万一。
    /// </summary>
    private sealed class BranchCollectSession
    {
        private static readonly TimeSpan FailureWarningInterval = TimeSpan.FromMinutes(5);
        private static readonly Lazy<string?> AppVersion = new(ResolveAppVersion);

        /// <summary>每次运行里，每个（动作 route + 归一化动作）最多存几次完整的等待过程截图。</summary>
        internal const int SettleImagesPerActionPerRun = 3;

        private readonly object _gate = new();
        private readonly Dictionary<string, int> _settleImageQuota = new(StringComparer.Ordinal);
        private string? _runSessionId;
        private string? _runId;
        private long _consumerSequence = -1;
        private string? _consumerRoute;
        private string? _consumerKey;
        private long _pendingClickSequence = -1;
        private string? _pendingClickMessage;
        private long _lastFailureWarningTimestamp;
        private int _failures;
        private string? _quotaRunId;
        private DateTimeOffset _lastSettledInput = DateTimeOffset.MinValue;
        private long _decisionSequence;
        private DateTimeOffset _decisionCapturedAt;
        private BgraFrame? _decisionFrame;
        private TaskContext? _lastTimedInputContext;
        private long _lastTimedInputSequence;

        public BranchCollectRecorder Recorder { get; } = new();

        /// <summary>
        /// 帧循环拿到一张决策帧时调用：记下序号和拍摄时间（settle 记录的 seq / dms）；截图存储接收时
        /// 再留这一帧的引用（等待过程截图的第 0 张）。
        /// </summary>
        public void RememberDecisionFrame(TaskContext context, FrameLease lease, BgraFrame frame)
        {
            if (context.LogSink is null)
            {
                return;
            }

            try
            {
                lock (_gate)
                {
                    _decisionSequence = lease.Sequence;
                    _decisionCapturedAt = lease.CapturedAt;
                    _decisionFrame = context.CollectFrames?.IsAccepting == true ? frame : null;
                }
            }
            catch (Exception exception)
            {
                ReportFailure(context, exception);
            }
        }

        /// <summary>
        /// 稳定模式取帧开始时调用：上一次输入之后还没记过等待，就开始记这一次。返回 null 表示不记
        /// （没有日志通道、还没有输入、这次输入已经记过、或采集出错）。
        /// </summary>
        public SettleTrace? BeginSettle(
            TaskContext context,
            DateTimeOffset inputAt,
            TimeSpan settle,
            bool adaptive,
            DateTimeOffset notBefore,
            FrameSignature? decisionSignature)
        {
            if (context.LogSink is null || inputAt == DateTimeOffset.MinValue)
            {
                return null;
            }

            try
            {
                var now = DateTimeOffset.Now;
                long decisionSequence;
                DateTimeOffset decisionCapturedAt;
                BgraFrame? decisionFrame;
                lock (_gate)
                {
                    if (inputAt == _lastSettledInput)
                    {
                        return null;
                    }

                    _lastSettledInput = inputAt;
                    decisionSequence = _decisionSequence;
                    decisionCapturedAt = _decisionCapturedAt;
                    decisionFrame = _decisionFrame;
                }

                var action = Recorder.FindInputAction(context.SessionId, context.RunId, inputAt);
                string? quotaKey = null;
                string? imageSkip = null;
                if (context.CollectFrames is not { IsAccepting: true } || decisionFrame is null)
                {
                    imageSkip = BranchCollectSettleImageSkip.Off;
                }
                else if (!TryReserveImageQuota(context.RunId, action, out quotaKey))
                {
                    imageSkip = BranchCollectSettleImageSkip.Quota;
                }

                var info = new BranchCollectSettleInfo
                {
                    SessionId = context.SessionId,
                    RunId = context.RunId,
                    InputAt = inputAt,
                    DecisionSequence = decisionSequence,
                    DecisionCapturedAt = decisionCapturedAt == default ? null : decisionCapturedAt,
                    Action = action,
                    SettleMs = (int)Math.Round(settle.TotalMilliseconds),
                    Adaptive = adaptive,
                    MinimumMs = adaptive ? (int)Math.Round(GetAdaptiveSettleMinimum(settle).TotalMilliseconds) : null,
                    AcquireStartedAt = now,
                    ImageSkip = imageSkip
                };
                return new SettleTrace(info, decisionSignature, decisionFrame, now >= notBefore, quotaKey);
            }
            catch (Exception exception)
            {
                ReportFailure(context, exception);
                return null;
            }
        }

        /// <summary>
        /// 取帧结束（拿到帧或超时）：存截图（排进后台队列）、发 settle 记录。<paramref name="frame"/> 为 null 表示超时。
        /// </summary>
        public void FinishSettle(TaskContext context, SettleTrace trace, FrameLease? frame)
        {
            try
            {
                string end;
                if (frame is null)
                {
                    end = BranchCollectSettleEnd.Timeout;
                }
                else
                {
                    trace.Final(frame, trace.FinalCaptureMsHint);
                    end = trace.Early
                        ? BranchCollectSettleEnd.Early
                        : trace.Passed ? BranchCollectSettleEnd.Passed : BranchCollectSettleEnd.Full;
                }

                string? images = null;
                var imageCount = 0;
                var imageSkip = trace.Info.ImageSkip;
                if (trace.Sampling && context.CollectFrames is { } sink)
                {
                    var action = trace.Info.Action;
                    var result = sink.TryEnqueue(new BranchCollectFrameBatch(
                        context.SessionId,
                        context.RunId,
                        trace.Info.InputAt,
                        action?.Route,
                        action?.Action ?? string.Empty,
                        trace.Info.DecisionSequence,
                        trace.Shots));
                    if (result.Status == BranchCollectFrameEnqueueStatus.Queued)
                    {
                        images = result.RelativeStem;
                        imageCount = trace.Shots.Count;
                    }
                    else
                    {
                        ReleaseImageQuota(trace.QuotaKey);
                        imageSkip = result.Status switch
                        {
                            BranchCollectFrameEnqueueStatus.QueueFull => BranchCollectSettleImageSkip.QueueFull,
                            BranchCollectFrameEnqueueStatus.LimitReached => BranchCollectSettleImageSkip.Limit,
                            _ => BranchCollectSettleImageSkip.Off
                        };
                    }
                }

                var line = Recorder.BuildSettle(trace.Build(end, images, imageCount, imageSkip));
                context.LogSink?.Log(context.SessionId, line, CollectLogTag);
            }
            catch (Exception exception)
            {
                ReportFailure(context, exception);
            }
        }

        /// <summary>同一次运行里每个（动作 route + 归一化动作）最多 <see cref="SettleImagesPerActionPerRun"/> 次。</summary>
        private bool TryReserveImageQuota(string runId, BranchCollectInputAction? action, out string? key)
        {
            key = (action?.Route ?? string.Empty) + "\u001f" + (action?.Action ?? string.Empty);
            lock (_gate)
            {
                if (!string.Equals(_quotaRunId, runId, StringComparison.Ordinal))
                {
                    _quotaRunId = runId;
                    _settleImageQuota.Clear();
                }

                _settleImageQuota.TryGetValue(key, out var used);
                if (used >= SettleImagesPerActionPerRun)
                {
                    key = null;
                    return false;
                }

                _settleImageQuota[key] = used + 1;
                return true;
            }
        }

        /// <summary>截图没排进队列（队列满、超上限、关了）：把名额还回去，后面的等待还能存。</summary>
        private void ReleaseImageQuota(string? key)
        {
            if (key is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_settleImageQuota.TryGetValue(key, out var used) && used > 0)
                {
                    _settleImageQuota[key] = used - 1;
                }
            }
        }

        /// <summary>每次运行（RunId）第一次取帧时写一条 run 记录。</summary>
        public void EnsureRun(TaskContext context, IOcrProvider ocr)
        {
            if (context.LogSink is null)
            {
                return;
            }

            try
            {
                lock (_gate)
                {
                    if (string.Equals(_runId, context.RunId, StringComparison.Ordinal)
                        && string.Equals(_runSessionId, context.SessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _runSessionId = context.SessionId;
                    _runId = context.RunId;
                }

                var ocrConfiguration = (ocr as IOcrDiagnosticsProvider)?.RuntimeConfiguration;
                var line = Recorder.BuildRun(new BranchCollectRunInfo(
                    DateTimeOffset.Now,
                    context.SessionId,
                    context.RunId,
                    AppVersion.Value,
                    Environment.ProcessorCount,
                    BranchCollectFormat.ParseOcrThreads(ocrConfiguration),
                    ocrConfiguration,
                    TryRead(() => IsStableMode(context)),
                    TryRead(() => (int)GetStableSettleDelay(context).TotalMilliseconds),
                    TryRead(() => IsAdaptiveSettleEnabled(context)),
                    TryReadText(() => context.GetTaskConfig(GameLanguageKey, "简体中文")),
                    TryReadText(() => context.GetTaskConfig(
                        ChaosModeConfigSchema.SeasonSelectorKey,
                        ChaosModeConfigSchema.NoSeasonContent))));
                context.LogSink.Log(context.SessionId, line, CollectLogTag);
            }
            catch (Exception exception)
            {
                ReportFailure(context, exception);
            }
        }

        /// <summary>消费者开始处理一帧之前调用：之后这一帧发出的输入记到这个 route / actionKey 下。</summary>
        public void BeginConsumer(ChaosModePage page, string consumerId, string? actionKey)
        {
            try
            {
                lock (_gate)
                {
                    _consumerSequence = page.FrameSequence;
                    _consumerRoute = consumerId;
                    _consumerKey = actionKey;
                }
            }
            catch (Exception exception)
            {
                ReportFailure(page.Context, exception);
            }
        }

        /// <summary>
        /// 点击已经发出（WriteClickSample 调用）。普通点击之后 ClickPointAsync 还会调用
        /// MarkInputDispatched（同一帧、同一描述），那次不再重复记录。
        /// </summary>
        public void OnClick(ChaosModePage page, RelativePoint point, string message, ClickTiming? timing = null)
        {
            var collectStarted = Stopwatch.GetTimestamp();
            try
            {
                lock (_gate)
                {
                    _pendingClickSequence = page.FrameSequence;
                    _pendingClickMessage = message;
                }

                Emit(page, message, point.X, point.Y, page.ExpectsCenterConfirmation, timing?.Input, timing, collectStarted);
            }
            catch (Exception exception)
            {
                ReportFailure(page.Context, exception);
            }
        }

        /// <summary>ChaosModePage.MarkInputDispatched 调用：拖动、滚动、按键等非点击输入在这里记录。</summary>
        public void OnInputMarked(ChaosModePage page, string description)
        {
            var collectStarted = Stopwatch.GetTimestamp();
            try
            {
                bool alreadyRecorded;
                lock (_gate)
                {
                    alreadyRecorded = _pendingClickSequence == page.FrameSequence
                                      && string.Equals(_pendingClickMessage, description, StringComparison.Ordinal);
                    _pendingClickSequence = -1;
                    _pendingClickMessage = null;
                }

                if (!alreadyRecorded)
                {
                    Emit(
                        page,
                        description,
                        null,
                        null,
                        page.LastDispatchedActionExpectsCenterConfirmation,
                        page.Context.LastInput,
                        null,
                        collectStarted);
                }
            }
            catch (Exception exception)
            {
                ReportFailure(page.Context, exception);
            }
        }

        public void ReportFailure(TaskContext context, Exception exception)
        {
            try
            {
                var failures = Interlocked.Increment(ref _failures);
                var now = Stopwatch.GetTimestamp();
                var last = Volatile.Read(ref _lastFailureWarningTimestamp);
                if (last != 0 && Stopwatch.GetElapsedTime(last, now) < FailureWarningInterval)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _lastFailureWarningTimestamp, now, last) != last)
                {
                    return;
                }

                context.LogInfo(
                    $"分支预测数据采集出错，已忽略，不影响运行（累计 {failures} 次，5 分钟内不再提示）："
                    + $"{exception.GetType().Name}: {exception.Message}",
                    "warning");
            }
            catch
            {
                // 采集的失败提示本身也不能影响帧循环。
            }
        }

        /// <param name="input">TaskContext 记下的这次输入（批次 W7，写成 <c>in</c>）；同一次输入只用一次，用过的不再写。</param>
        /// <param name="click">点击在 ClickPointAsync 里的分段计时；非点击为 null。</param>
        /// <param name="collectStarted">开始采集（OnClick / OnInputMarked）的时间戳，<c>in.col</c> 从这里算。</param>
        private void Emit(
            ChaosModePage page,
            string description,
            double? x,
            double? y,
            bool expectCenter,
            InputTiming? input,
            ClickTiming? click,
            long collectStarted)
        {
            var context = page.Context;
            if (context.LogSink is null)
            {
                return;
            }

            string? route;
            string? key;
            lock (_gate)
            {
                var inConsumer = _consumerSequence == page.FrameSequence;
                route = inConsumer ? _consumerRoute : page.State.CurrentRouteId;
                key = inConsumer ? _consumerKey : null;
                if (input is not null)
                {
                    // 序号是每个 TaskContext 自己数的；换了上下文（新的一次运行）从头算。
                    if (ReferenceEquals(_lastTimedInputContext, context) && input.Sequence <= _lastTimedInputSequence)
                    {
                        input = null;
                    }
                    else
                    {
                        _lastTimedInputContext = context;
                        _lastTimedInputSequence = input.Sequence;
                    }
                }
            }

            var completedAt = context.LastInputCompletedAt;
            var line = Recorder.BuildAction(new BranchCollectActionInfo(
                completedAt == DateTimeOffset.MinValue ? DateTimeOffset.Now : completedAt,
                context.SessionId,
                context.RunId,
                page.FrameSequence,
                route,
                key,
                description ?? string.Empty,
                x,
                y,
                expectCenter,
                BuildCollectInputTiming(input, click, collectStarted)));
            context.LogSink.Log(context.SessionId, line, CollectLogTag);
        }

        private static T? TryRead<T>(Func<T> read)
            where T : struct
        {
            try
            {
                return read();
            }
            catch
            {
                return null;
            }
        }

        private static string? TryReadText(Func<string?> read)
        {
            try
            {
                return read();
            }
            catch
            {
                return null;
            }
        }

        private static string? ResolveAppVersion()
        {
            try
            {
                var assembly = Assembly.GetEntryAssembly() ?? typeof(ChaosModeTask).Assembly;
                var version = assembly
                                  .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                                  ?.InformationalVersion
                              ?? assembly.GetName().Version?.ToString();
                return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
            }
            catch
            {
                return null;
            }
        }
    }
}
