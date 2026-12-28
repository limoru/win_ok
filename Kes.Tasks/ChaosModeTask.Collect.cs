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
    /// 采集状态：记录构建器、当前消费者（action 记录的 route/key）、点击去重和失败限流。
    /// 消费者在 _frameActionGate 里串行执行，输入相关的字段只在消费者里读写；仍加锁以防万一。
    /// </summary>
    private sealed class BranchCollectSession
    {
        private static readonly TimeSpan FailureWarningInterval = TimeSpan.FromMinutes(5);
        private static readonly Lazy<string?> AppVersion = new(ResolveAppVersion);

        private readonly object _gate = new();
        private string? _runSessionId;
        private string? _runId;
        private long _consumerSequence = -1;
        private string? _consumerRoute;
        private string? _consumerKey;
        private long _pendingClickSequence = -1;
        private string? _pendingClickMessage;
        private long _lastFailureWarningTimestamp;
        private int _failures;

        public BranchCollectRecorder Recorder { get; } = new();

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
        public void OnClick(ChaosModePage page, RelativePoint point, string message)
        {
            try
            {
                lock (_gate)
                {
                    _pendingClickSequence = page.FrameSequence;
                    _pendingClickMessage = message;
                }

                Emit(page, message, point.X, point.Y, page.ExpectsCenterConfirmation);
            }
            catch (Exception exception)
            {
                ReportFailure(page.Context, exception);
            }
        }

        /// <summary>ChaosModePage.MarkInputDispatched 调用：拖动、滚动、按键等非点击输入在这里记录。</summary>
        public void OnInputMarked(ChaosModePage page, string description)
        {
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
                    Emit(page, description, null, null, page.LastDispatchedActionExpectsCenterConfirmation);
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

        private void Emit(ChaosModePage page, string description, double? x, double? y, bool expectCenter)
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
                expectCenter));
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
