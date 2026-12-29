using System.Diagnostics;
using System.Text.Json;
using Automation.Core.Arbitration;
using Automation.Core.DeveloperTools;
using Automation.Core.Diagnostics;
using Automation.Core.Dispatching;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    private const string TargetMemberArchiveConsumerId = "target-member-archive";
    private const string NoConsumerSampleId = "no-consumer";
    private const string ClosePageConsumerId = "close-page";
    private const string ConfirmConsumerId = "confirm";
    private const string SharedConfirmationConsumerId = "shared-confirmation";
    private const string ResumeTargetMemberArchiveConsumerId = "resume-target-member-archive";
    private const string SaveTargetMemberConsumerId = "save-target-member";

    private static readonly TimeSpan FrameBusWaitTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Upper bound for a consumer-driven capture. The capture loop is woken immediately and a
    /// normal capture costs 50–150 ms; the bound only covers a WGC session rebuild after a
    /// resize. When it expires the loop falls back to the queued wait path.
    /// </summary>
    private static readonly TimeSpan FrameNowTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Start of the current run, used for the <c>run=</c> field in every frame line.</summary>
    private long _runStartedTimestamp;

    private TimeSpan RunElapsed
    {
        get
        {
            var started = Volatile.Read(ref _runStartedTimestamp);
            return started == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(started);
        }
    }
    private static readonly JsonSerializerOptions BranchLogJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly FrameDispatchErrorLogGate _frameDispatchErrorLogGate = new();
    private readonly FrameBranchTransitionTracker _branchTransitionTracker = new();
    private int _suppressedRunFrames;
    private long _lastSuppressedFrameSequence;
    private bool _ocrConfigLogged;
    private int _noConsumerStreak;
    private OcrFrameResult? _reusableRecognition;

    /// <summary>
    /// Consecutive frames that reused the previous recognition. Capped at
    /// <see cref="RecognitionReuseFrameLimit"/> so a stale miss can never persist.
    /// </summary>
    private int _consecutiveReuses;

    /// <summary>Last recognised text and how many consecutive frames produced it verbatim.</summary>
    private string _lastRecognizedText = string.Empty;

    private int _repeatedTextFrames;

    /// <summary>Maximum consecutive frames that may reuse one recognition.</summary>
    private const int RecognitionReuseFrameLimit = 40;

    /// <summary>
    /// Screen change (mean absolute luminance difference on a 64x36 signature) below which the
    /// previous full-frame recognition is reused instead of running OCR again.
    ///
    /// Calibrated on a live run: same-page frame pairs sit at p50 5.2 while page changes sit at
    /// p50 42.3. A threshold of 5.0 skipped 38.1% of OCR calls with **zero** missed page
    /// changes; 8.0 already missed 12.5% of page changes, so 5.0 is the safe ceiling.
    /// </summary>
    private const double FrameReuseMaeThreshold = 5.0;

    internal static bool ShouldReuseFrameRecognition(double screenChange)
        => ShouldReuseFrameRecognition(screenChange, 0);

    /// <summary>
    /// Reuse is also bounded by how long the cached recognition has already been served:
    /// after <see cref="RecognitionReuseFrameLimit"/> consecutive reuses the next frame is
    /// recognised again.
    /// </summary>
    /// <summary>
    /// 文字区域（标题/中部/右下按钮）的变化阈值。结算、闪光这类页面背景有持续动画，
    /// 整屏 mae 常在 8~50，永远达不到 5.0，导致每帧都重跑全图 OCR；只看会变出文字的
    /// 区域就能稳定复用。
    /// </summary>
    private const double TextRegionReuseMaeThreshold = 4.0;

    /// <summary>
    /// Reuse when the regions that carry text (center / bottom-right / top) are unchanged,
    /// even if the animated background moved.
    /// </summary>
    internal static bool ShouldReuseFrameRecognition(FrameChange change, int consecutiveReuses)
        => !double.IsNaN(change.Center)
           && Math.Max(change.Center, Math.Max(change.BottomRight, change.Top))
              < TextRegionReuseMaeThreshold
           && consecutiveReuses < RecognitionReuseFrameLimit;

    internal static bool ShouldReuseFrameRecognition(double screenChange, int consecutiveReuses)
        => !double.IsNaN(screenChange)
           && screenChange < FrameReuseMaeThreshold
           && consecutiveReuses < RecognitionReuseFrameLimit;

    /// <summary>稳定模式下，点击后主动抓帧拿不到合格新帧时最多重拍几次。</summary>
    private const int StableCaptureAttempts = 3;

    private bool _stableModeLogged;

    /// <summary>
    /// 稳定模式：每帧整屏识别，并且输入之后先等待、再用之后才开始拍的新帧。
    /// 生产环境的上下文带 schema，配置里没有这一项时取 schema 默认值（开启）。
    /// 测试替身不带 schema，兜底值 false 让针对提速路径的已有测试保持原样；
    /// 测试稳定模式时显式传入配置。
    /// </summary>
    internal static bool IsStableMode(TaskContext context)
        => context.GetTaskConfig(ChaosModeConfigSchema.StableModeKey, false);

    internal static TimeSpan GetStableSettleDelay(TaskContext context)
    {
        var milliseconds = context.GetTaskConfig(
            ChaosModeConfigSchema.StableSettleDelayKey,
            ChaosModeConfigSchema.StableSettleDelayDefaultMs);
        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 200, 3000));
    }

    /// <summary>
    /// 稳定模式下可以用来做决策的帧：比上一张决策帧新，并且是在"最后一次输入 + 等待时间"
    /// 之后才开始拍的。抓帧时间戳打在开始抓帧时，所以输入之前就开始、输入之后才完成的那次
    /// 抓帧会被这里拒绝。
    /// </summary>
    internal static bool IsStableFrame(FrameLease lease, long afterSequence, DateTimeOffset notBefore)
        => lease.Sequence > afterSequence && lease.CapturedAt >= notBefore;

    /// <summary>
    /// 「点击后自适应等待」的最短等待：设定值 × 0.35，但不少于 200 ms、不超过设定值。
    /// 默认 800 ms 时为 280 ms。
    /// </summary>
    private const double AdaptiveSettleMinimumFraction = 0.35;

    private static readonly TimeSpan AdaptiveSettleMinimumFloor = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// 最短等待之后主动拍帧的间隔（上一次开始拍到下一次开始拍）。一次抓帧通常 50–150 ms，
    /// 抓帧比这更慢时就是一张接一张地拍。
    /// </summary>
    private static readonly TimeSpan AdaptiveSettlePollInterval = TimeSpan.FromMilliseconds(90);

    /// <summary>
    /// 「页面已经变了」：轮询帧与上一张决策帧的整屏差异（64x36 灰度签名的平均绝对亮度差，
    /// 与 <see cref="FrameReuseMaeThreshold"/> 同一量纲）必须大于这个值。那次标定里同页相邻帧
    /// p50 为 5.2、切页 p50 为 42.3；差异达不到 8 的切页只是等满设定值，不会提前。
    /// 点击没反应、游戏还没响应时画面和决策帧几乎一样，达不到这个值。
    /// </summary>
    private const double AdaptiveSettlePageChangedMae = 8.0;

    /// <summary>
    /// 「画面停下来了」：轮询帧与前一张轮询帧（相隔约 90 ms）的整屏差异必须小于这个值。
    /// 远低于同页相邻帧的 p50 5.2：切页动画还在播、或页面自带动画时达不到，等满设定值。
    /// </summary>
    private const double AdaptiveSettleStillMae = 2.5;

    /// <summary>
    /// 上一张用来做决策的帧的签名。稳定模式的自适应等待用它判断点击之后页面是否已经变了。
    /// </summary>
    private FrameSignature? _lastDecisionSignature;

    /// <summary>上一次 <see cref="AcquireStableFrameAsync"/> 是否在设定值之前就用自适应等待拿到了帧。</summary>
    private bool _lastStableFrameWasEarly;

    /// <summary>
    /// 「点击后自适应等待」开关。生产上下文带 schema，取 schema 默认值（开启）；测试替身不带
    /// schema，兜底值 false 让已有的稳定模式测试保持固定等待。
    /// </summary>
    internal static bool IsAdaptiveSettleEnabled(TaskContext context)
        => context.GetTaskConfig(ChaosModeConfigSchema.StableAdaptiveSettleKey, false);

    internal static TimeSpan GetAdaptiveSettleMinimum(TimeSpan settle)
        => TimeSpan.FromMilliseconds(Math.Clamp(
            settle.TotalMilliseconds * AdaptiveSettleMinimumFraction,
            Math.Min(AdaptiveSettleMinimumFloor.TotalMilliseconds, settle.TotalMilliseconds),
            settle.TotalMilliseconds));

    /// <summary>
    /// 自适应等待提前做决策的条件：与上一张决策帧明显不同（页面已经变了），并且与前一张轮询帧
    /// 几乎相同（画面停下来了）。任一差异算不出来（NaN）都不提前。
    /// </summary>
    internal static bool IsSettledPageChange(double changeFromDecision, double changeFromPreviousPoll)
        => changeFromDecision > AdaptiveSettlePageChangedMae
           && changeFromPreviousPoll < AdaptiveSettleStillMae;

    /// <summary>
    /// 稳定模式取帧：先等到"最后一次输入 + 等待时间"，再主动抓帧；抓到的帧不合格就丢掉重拍。
    /// 开启「点击后自适应等待」时，等满最短等待后先轮询拍帧，页面已切换并停稳就提前用那一帧
    /// （见 <see cref="TryAcquireSettledFrameEarlyAsync"/>），否则仍等满设定值。
    /// 帧源不支持主动抓帧时，改为等待后台抓帧循环产出合格的新帧，超时抛
    /// <see cref="TimeoutException"/>，由调用方跳过这一轮（不会退回去用旧帧）。
    /// </summary>
    private async ValueTask<FrameLease> AcquireStableFrameAsync(
        TaskContext context,
        CancellationToken cancellationToken)
    {
        // 分支预测数据采集（W6）：一次输入之后的等待记一条 settle 记录（轮询时间线、结果），
        // 按名额留下轮询帧给后台存图。只记录，不改变等待；trace 为 null 时和原来完全一样。
        var lastInput = context.LastInputCompletedAt;
        var settle = GetStableSettleDelay(context);
        var trace = _collect.BeginSettle(
            context,
            lastInput,
            settle,
            IsAdaptiveSettleEnabled(context),
            lastInput == DateTimeOffset.MinValue ? DateTimeOffset.MinValue : lastInput + settle,
            _lastDecisionSignature);
        if (trace is null)
        {
            return await AcquireStableFrameCoreAsync(context, null, cancellationToken).ConfigureAwait(false);
        }

        FrameLease frame;
        try
        {
            frame = await AcquireStableFrameCoreAsync(context, trace, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _collect.FinishSettle(context, trace, null);
            throw;
        }

        _collect.FinishSettle(context, trace, frame);
        return frame;
    }

    private async ValueTask<FrameLease> AcquireStableFrameCoreAsync(
        TaskContext context,
        SettleTrace? trace,
        CancellationToken cancellationToken)
    {
        _lastStableFrameWasEarly = false;
        var lastInput = context.LastInputCompletedAt;
        var settle = GetStableSettleDelay(context);
        var notBefore = lastInput == DateTimeOffset.MinValue
            ? DateTimeOffset.MinValue
            : lastInput + settle;
        if (lastInput != DateTimeOffset.MinValue && IsAdaptiveSettleEnabled(context))
        {
            var early = await TryAcquireSettledFrameEarlyAsync(
                    context,
                    lastInput,
                    settle,
                    notBefore,
                    trace,
                    cancellationToken)
                .ConfigureAwait(false);
            if (early is not null)
            {
                _lastStableFrameWasEarly = true;
                if (trace is not null)
                {
                    trace.Early = true;
                }

                return early;
            }
        }

        await SleepUntilAsync(context, notBefore, cancellationToken).ConfigureAwait(false);

        var afterSequence = Volatile.Read(ref _lastSequence);
        for (var attempt = 0; attempt < StableCaptureAttempts; attempt++)
        {
            var captureStarted = DateTimeOffset.Now;
            var captured = await context
                .CaptureFrameNowAsync(FrameNowTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (captured is null)
            {
                break;
            }

            if (IsStableFrame(captured, afterSequence, notBefore))
            {
                if (trace is not null)
                {
                    trace.FinalCaptureMsHint = (DateTimeOffset.Now - captureStarted).TotalMilliseconds;
                }

                return captured;
            }

            if (trace is not null)
            {
                trace.Rejected++;
            }

            context.LogDebug(
                $"[stable] 帧 #{captured.Sequence} 开始拍摄于 {captured.CapturedAt:HH:mm:ss.fff}，"
                + $"早于点击后等待结束 {notBefore:HH:mm:ss.fff} 或不比上一帧新，丢弃重拍。");
            captured.Dispose();
        }

        var deadline = DateTimeOffset.UtcNow + FrameBusWaitTimeout;
        var cursor = afterSequence;
        while (true)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("稳定模式：等待点击后的新画面超时。");
            }

            var queued = await context
                .GetNextFrameAsync(cursor, remaining, cancellationToken)
                .ConfigureAwait(false);
            if (IsStableFrame(queued, afterSequence, notBefore))
            {
                return queued;
            }

            cursor = Math.Max(cursor, queued.Sequence);
            queued.Dispose();
        }
    }

    /// <summary>
    /// 等到 <paramref name="deadline"/>。Task.Delay 按系统计时器精度唤醒，可能比
    /// DateTimeOffset.Now 早几毫秒；循环到确实过了结束时间再返回，否则之后的抓帧会因为
    /// "开始得太早"被拒绝，白白多抓一帧。
    /// </summary>
    private static async ValueTask SleepUntilAsync(
        TaskContext context,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var wait = deadline - DateTimeOffset.Now;
            if (wait <= TimeSpan.Zero)
            {
                return;
            }

            await context
                .SleepAsync(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 点击后自适应等待：等满最短等待（<see cref="GetAdaptiveSettleMinimum"/>）后，每隔约
    /// <see cref="AdaptiveSettlePollInterval"/> 主动拍一帧，只有这一帧与上一张决策帧明显不同、
    /// 并且与前一张轮询帧几乎相同（<see cref="IsSettledPageChange"/>）时才返回它，提前做决策。
    /// 返回 null 表示没有提前：画面没变（点击没反应、游戏还没响应）、画面一直在动、离设定值
    /// 已经不到一个轮询间隔、没有决策帧可比，或帧源不支持主动拍帧；调用方照原逻辑等满设定值。
    /// 轮询帧都在最短等待之后才开始拍，并且一帧比一帧新。
    /// </summary>
    private async ValueTask<FrameLease?> TryAcquireSettledFrameEarlyAsync(
        TaskContext context,
        DateTimeOffset lastInput,
        TimeSpan settle,
        DateTimeOffset notBefore,
        SettleTrace? trace,
        CancellationToken cancellationToken)
    {
        var decision = _lastDecisionSignature;
        if (decision is null || context.Frames is not IFrameSourceCaptureNow)
        {
            if (trace is not null)
            {
                trace.Stop = decision is null ? BranchCollectSettleStop.NoDecision : BranchCollectSettleStop.NoCapture;
            }

            return null;
        }

        var earliest = lastInput + GetAdaptiveSettleMinimum(settle);
        if (earliest + AdaptiveSettlePollInterval > notBefore)
        {
            if (trace is not null)
            {
                trace.Stop = BranchCollectSettleStop.Short;
            }

            return null;
        }

        await SleepUntilAsync(context, earliest, cancellationToken).ConfigureAwait(false);
        var afterSequence = Volatile.Read(ref _lastSequence);
        FrameSignature? previousPoll = null;
        var polls = 0;
        while (true)
        {
            var pollStarted = DateTimeOffset.Now;
            // 剩下的时间不够再拍一帧并比较时，交给原逻辑等满设定值。
            if (pollStarted + AdaptiveSettlePollInterval > notBefore)
            {
                if (trace is not null)
                {
                    trace.Stop = BranchCollectSettleStop.Deadline;
                }

                LogAdaptiveSettleFallback(context, polls, previousPoll, decision);
                return null;
            }

            var captured = await context
                .CaptureFrameNowAsync(FrameNowTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (captured is null)
            {
                if (trace is not null)
                {
                    trace.Stop = BranchCollectSettleStop.NoCapture;
                }

                // 帧源不能主动拍帧（或这次没拍到）：保持原行为。
                return null;
            }

            var captureMs = (DateTimeOffset.Now - pollStarted).TotalMilliseconds;
            polls++;
            if (captured is IBgraFrameLease bgra && IsStableFrame(captured, afterSequence, earliest))
            {
                var signature = FrameSignature.Compute(bgra.Frame);
                var changeFromDecision = signature.MeanAbsoluteDifference(decision);
                var changeFromPrevious = signature.MeanAbsoluteDifference(previousPoll);
                trace?.Poll(
                    captured,
                    trace.Sampling ? bgra.Frame : null,
                    signature,
                    changeFromDecision,
                    changeFromPrevious,
                    captureMs);
                if (IsSettledPageChange(changeFromDecision, changeFromPrevious))
                {
                    if (trace is not null)
                    {
                        trace.Stop = BranchCollectSettleStop.Settled;
                    }

                    context.LogDebug(
                        $"[stable] 点击后 {(captured.CapturedAt - lastInput).TotalMilliseconds:0} ms 画面已切换并停稳"
                        + $"（与决策帧差异 {changeFromDecision:0.0} > {AdaptiveSettlePageChangedMae:0.0}，"
                        + $"与前一张轮询帧差异 {changeFromPrevious:0.0} < {AdaptiveSettleStillMae:0.0}），"
                        + $"不等满 {settle.TotalMilliseconds:0} ms，用帧 #{captured.Sequence} 判断。");
                    return captured;
                }

                previousPoll = signature;
                afterSequence = captured.Sequence;
            }
            else
            {
                // 不是 BGRA 帧，或比最短等待早 / 不比上一帧新：只记时间，不算差异。
                trace?.Poll(
                    captured,
                    null,
                    null,
                    double.NaN,
                    double.NaN,
                    captureMs);
            }

            captured.Dispose();
            await SleepUntilAsync(context, pollStarted + AdaptiveSettlePollInterval, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void LogAdaptiveSettleFallback(
        TaskContext context,
        int polls,
        FrameSignature? lastPoll,
        FrameSignature decision)
    {
        if (polls == 0)
        {
            return;
        }

        var change = lastPoll?.MeanAbsoluteDifference(decision) ?? double.NaN;
        context.LogDebug(
            $"[stable] 自适应等待轮询 {polls} 帧没有等到切换并停稳的画面（最后一帧与决策帧差异 {change:0.0}），等满设定值。");
    }

    /// <summary>
    /// Highest frame sequence that reached a consumer but was withheld by the action
    /// boundary. Tests and diagnostics use this instead of parsing log text.
    /// </summary>
    internal long LastSuppressedFrameSequence => Interlocked.Read(ref _lastSuppressedFrameSequence);

    private async ValueTask<bool> RunFrameBusOnceAsync(
        TaskContext context,
        IOcrProvider ocr,
        CancellationToken cancellationToken)
    {
        Interlocked.CompareExchange(ref _runStartedTimestamp, Stopwatch.GetTimestamp(), 0);
        _collect.EnsureRun(context, ocr);
        var runStarted = Stopwatch.GetTimestamp();
        FrameLease? frameLease = null;
        var ownershipTransferred = false;
        var frameSource = "wait";
        var stableMode = IsStableMode(context);
        if (stableMode && !_stableModeLogged)
        {
            _stableModeLogged = true;
            var settle = GetStableSettleDelay(context);
            var adaptive = IsAdaptiveSettleEnabled(context)
                ? $"（自适应等待：画面切换并停稳后最早 {GetAdaptiveSettleMinimum(settle).TotalMilliseconds:0} ms 起提前判断）"
                : string.Empty;
            context.LogInfo(
                $"[stable] 稳定模式已开启：每帧整屏识别，不复用识别结果、不做局部探测；"
                + $"每次输入后等待 {settle.TotalMilliseconds:0} ms{adaptive}，再用之后才开始拍的新画面判断。",
                "analysis");
        }

        try
        {
            try
            {
                if (Volatile.Read(ref _lastSequence) == 0)
                {
                    // First frame: ask for a capture instead of accepting whatever the idle
                    // capture loop last produced, which can be minutes old on a paused or
                    // freshly attached target.
                    frameLease = await context
                        .CaptureFrameNowAsync(FrameNowTimeout, cancellationToken)
                        .ConfigureAwait(false);
                    if (frameLease is not null)
                    {
                        frameSource = "now";
                    }
                    else
                    {
                        frameSource = "latest";
                        frameLease = await context.GetLatestFrameAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (stableMode)
                {
                    frameLease = await AcquireStableFrameAsync(context, cancellationToken)
                        .ConfigureAwait(false);
                    frameSource = _lastStableFrameWasEarly ? "stable-early" : "stable";
                }
                else
                {
                    // Prefer a frame the capture loop produced while OCR/routing was running:
                    // it is newer than the last decision and was captured after the last
                    // input, so it is exactly as fresh as a new capture but costs nothing.
                    frameLease = context.TryTakeFreshFrame(Volatile.Read(ref _lastSequence));
                    if (frameLease is not null)
                    {
                        frameSource = "queued";
                    }
                    else
                    {
                        // Consumer-driven capture (exclusive model): the run loop asks for a
                        // picture taken after the previous action instead of waiting for the
                        // idle capture loop to happen to produce one.
                        frameLease = await context
                            .CaptureFrameNowAsync(FrameNowTimeout, cancellationToken)
                            .ConfigureAwait(false);
                        if (frameLease is not null)
                        {
                            frameSource = "now";
                        }
                        else
                        {
                            frameSource = "wait";
                            frameLease = await context
                                .GetNextFrameAsync(
                                    Volatile.Read(ref _lastSequence),
                                    FrameBusWaitTimeout,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (TimeoutException)
            {
                // A static screen legitimately produces no new frame. The gate must be time
                // based only: every processed frame clears _waitingReported, so keying the log
                // on that flag re-enabled it on the very next timeout (one pair every ~0.8 s).
                var now = DateTimeOffset.Now;
                if (now - _waitingReportedAt >= WaitingLogInterval)
                {
                    _waitingReported = true;
                    _waitingReportedAt = now;
                    context.Activity?.Report(new SessionActivity(
                        SessionActivityKind.Waiting,
                        ModuleId,
                        DisplayName,
                        "waiting-frame",
                        "等待游戏画面",
                        "抓帧暂时没有新画面，帧总线继续轮询。",
                        null,
                        null,
                        DateTimeOffset.Now));
                    context.LogInfo("等待新画面超时，帧总线将继续轮询。", "warning");
                }

                // 稳定模式下不拿"最新帧"兜底：它不检查是否在输入之后拍摄，可能是点击前的画面。
                // 跳过这一轮，下一轮重新等待合格的新帧。
                if (stableMode)
                {
                    return true;
                }

                // Keep the state machine ticking instead of idling: the peek forces a fresh
                // capture, so the frame sequence advances (retry gates count frames) and the
                // OCR result is reused when nothing changed, leaving only the route cost.
                frameLease = context.TryPeekLatestFrame();
                if (frameLease is null)
                {
                    return true;
                }
            }

            _waitingReported = false;
            var frameWaitMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
            if (frameLease is not IBgraFrameLease bgraFrameLease)
            {
                throw new InvalidOperationException(
                    $"自动卡厄思模式仅支持 BGRA 帧，当前帧类型为 {frameLease.GetType().Name}。 ");
            }

            // Copy-card fast path: the picker is recognised by its banner template and the
            // configured card slot is clicked immediately, without OCR. Its bottom-right 跳过
            // sits exactly where the previous page's 确认 was, and the page is short-lived, so
            // any delay here loses the copy reward.

            // Measure the screen change before OCR: an unchanged screen can reuse the previous
            // recognition instead of paying for another full-frame OCR (~0.5-1.4 s each).
            var frameSignature = FrameSignature.Compute(bgraFrameLease.Frame);
            // 稳定模式的自适应等待拿下一张帧和这张决策帧比较，判断点击之后页面是否已经变了。
            _lastDecisionSignature = frameSignature;
            // 分支预测数据采集：settle 记录的决策帧序号 / 拍摄时间，等待过程截图的第 0 张。
            _collect.RememberDecisionFrame(context, frameLease, bgraFrameLease.Frame);
            var frameChange = FrameTraceWriter.Measure(context.SessionId, frameSignature);
            var reusedRecognition = _reusableRecognition;
            // A handler that missed something asked for a fresh look: drop the cached result
            // instead of serving it again on the next (unchanged) frame.
            if (RunState.ForceRecognitionRefresh)
            {
                RunState.ForceRecognitionRefresh = false;
                reusedRecognition = null;
                _reusableRecognition = null;
            }

            // 稳定模式：不复用识别结果、不做底部/中心局部探测，每帧都整屏识别。
            var reuseOcr = !stableMode
                           && reusedRecognition is not null
                           && ShouldReuseFrameRecognition(frameChange, _consecutiveReuses)
                           && _consecutiveReuses < RecognitionReuseFrameLimit
                           // Only the real engine: scripted test providers expect one call per
                           // frame and would break their sequences.
                           && ocr is IOcrDiagnosticsProvider
                           && !_targetMemberArchiveFlow.IsActive;

            if (reuseOcr)
            {
                _consecutiveReuses++;
            }
            else
            {
                _consecutiveReuses = 0;
            }

            var ocrStarted = Stopwatch.GetTimestamp();
            var usedRegionProbe = false;
            var probeMissRounds = GetConfirmationProbeMissRounds(context);
            // 分支预测数据采集：本帧识别结果的来源（frame 记录的 src），只记录不参与判断。
            var collectSource = BranchCollectSource.Full;
            OcrFrameResult recognized;
            if (reuseOcr)
            {
                recognized = reusedRecognition!;
                collectSource = BranchCollectSource.Reuse;
                context.LogInfo(
                    $"[reuse] 帧 #{frameLease.Sequence} 画面差异={frameChange.Full:0.0} < {FrameReuseMaeThreshold:0.0}，复用上一帧识别结果，跳过全图 OCR。",
                    "analysis");
            }
            // 只有画面基本没变（还是同一页）才做底部区域探测；一旦切页（mae 大）必须全图 OCR，
            // 否则新页面的标题/正文都读不到，装备页就会被误判成"确认页"而卡在灰色确认上。
            else if (!stableMode
                     && IsFooterButtonOnlyRoute(_lastRouteId)
                     && frameChange.Full < FooterProbeMaxScreenChange
                     && TryFooterButtonProbe(
                         context,
                         frameLease,
                         bgraFrameLease,
                         ocr,
                         out var footerRecognition))
            {
                recognized = footerRecognition!;
                usedRegionProbe = true;
                collectSource = BranchCollectSource.ProbeFooter;
            }
            else if (!stableMode
                     && Volatile.Read(ref _confirmationProbeArmed) != 0
                     && !_targetMemberArchiveFlow.IsActive)
            {
                var scope = OcrScanScope.FromRelative(
                    CenterConfirmationProbeId,
                    bgraFrameLease.Frame.Width,
                    bgraFrameLease.Frame.Height,
                    CenterConfirmationProbeRegion.Left,
                    CenterConfirmationProbeRegion.Top,
                    CenterConfirmationProbeRegion.Right,
                    CenterConfirmationProbeRegion.Bottom);
                var probeStarted = Stopwatch.GetTimestamp();
                var probe = _regionOcrAnalyzer.Analyze(bgraFrameLease.Frame, scope, ocr);
                var probeMs = Stopwatch.GetElapsedTime(probeStarted).TotalMilliseconds;
                var probePage = CreatePage(context, frameLease, bgraFrameLease, probe.Recognition);
                var probeConfirmation = FindCenterConfirmation(probePage);
                if (probeConfirmation is not null)
                {
                    usedRegionProbe = true;
                    collectSource = BranchCollectSource.ProbeCenter;
                    recognized = probe.Recognition;
                    Interlocked.Exchange(ref _confirmationProbeMisses, 0);
                    _lastProbeHitCenterConfirmation = true;
                    context.LogDebug(
                        $"[roi-probe] 帧 #{frameLease.Sequence} scope={scope.Id} box={scope.X},{scope.Y},{scope.Width},{scope.Height} hit=true ocr={probeMs:0}ms");
                }
                else
                {
                    Interlocked.Increment(ref _confirmationProbeMisses);
                    context.LogDebug(
                        $"[roi-probe] 帧 #{frameLease.Sequence} scope={scope.Id} box={scope.X},{scope.Y},{scope.Width},{scope.Height} hit=false miss={_confirmationProbeMisses}/{probeMissRounds} ocr={probeMs:0}ms");
                    if (!_lastProbeHitCenterConfirmation
                        && _confirmationProbeMisses < probeMissRounds)
                    {
                        AdvanceLastSequence(frameLease.Sequence);
                        var probeTotalMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
                        ReportSlowFrame(
                            context,
                            frameWaitMs,
                            probeMs,
                            0,
                            0,
                            0,
                            0,
                            0,
                            probeTotalMs);
                        return true;
                    }

                    var fallbackReason = _lastProbeHitCenterConfirmation
                        ? "确认页面已变化"
                        : "连续未命中达到阈值";
                    context.LogDebug(
                        $"[roi-probe] 帧 #{frameLease.Sequence} 回退全图 OCR，原因：{fallbackReason}。");
                    _lastProbeHitCenterConfirmation = false;
                    Interlocked.Exchange(ref _confirmationProbeMisses, 0);
                    Volatile.Write(ref _confirmationProbeArmed, 0);
                    var analysis = _frameOcrAnalyzer.Analyze(
                        context.SessionId,
                        frameLease,
                        ocr,
                        _eventBus);
                    recognized = analysis.Recognition;
                }
            }
            else
            {
                _lastProbeHitCenterConfirmation = false;
                Interlocked.Exchange(ref _confirmationProbeMisses, 0);
                var analysis = _frameOcrAnalyzer.Analyze(
                    context.SessionId,
                    frameLease,
                    ocr,
                    _eventBus);
                recognized = analysis.Recognition;
            }

            var ocrMs = Stopwatch.GetElapsedTime(ocrStarted).TotalMilliseconds;
            MaybeLogMemory(context);
            AdvanceLastSequence(frameLease.Sequence);

            var page = CreatePage(context, frameLease, bgraFrameLease, recognized);
            var centerConfirmation = FindCenterConfirmation(page);
            page.Observation = PageObservation.FromOcr(
                context.SessionId,
                page.FrameSequence,
                page.Frame.Width,
                page.Frame.Height,
                page.Recognized,
                centerConfirmation?.Point,
                frameLease.CapturedAt);
            ObserveEquipmentInstallLifecycle(page);
            // Python #1/#2/#5/#6/#7 对每一帧都执行、与页面无关，所以放在路由之前
            // （见 ChaosModeTask.Progress.cs）。返回 true 表示本帧已被关键词暂停/自动停止消费。
            if (RunFramePrelude(page))
            {
                return true;
            }

            var routeStarted = Stopwatch.GetTimestamp();
            // Predicted-first routing: on an unchanged screen the route set is identical to
            // the previous frame, so reuse it instead of re-evaluating all 65 predicates
            // (measured 1.05 s per frame on the safe-zone page, 70% of the whole frame). The
            // cache is keyed by the OCR fingerprint and refreshed at least every few frames,
            // so a change in the screen still goes through full routing.
            var pageFingerprint = page.Observation.Fingerprint.Value;
            IReadOnlyList<FrameRoute<ChaosModePage>> routedRoutes;
            // 稳定模式不复用路由结果：每帧都重新判断全部页面条件。
            if (!stableMode
                && _routedRoutes.Count > 0
                && string.Equals(_routedFingerprint, pageFingerprint, StringComparison.Ordinal)
                && _routedReuseCount < RoutedReuseLimit)
            {
                routedRoutes = _routedRoutes;
                _routedReuseCount++;
                _routedReuse++;
            }
            else
            {
                // 与 _frameRouter.ResolveCandidates(page) 结果相同；真实匹配器下先并行预取上几轮的模板查询。
                routedRoutes = ResolveFrameRoutes(page);
                _routedFingerprint = pageFingerprint;
                _routedRoutes = routedRoutes;
                _routedReuseCount = 0;
            }

            // Split predicate cost from the rest of routing: on shop/rest pages the
            // route stage costs ~1.2 s and we need to know whether it is all predicates.
            var predicatesMs = Stopwatch.GetElapsedTime(routeStarted).TotalMilliseconds;
            ObserveSnowWhiteMemoryLifecycle(page, routedRoutes.Count > 0);
            page.Observation = page.Observation with
            {
                RouteIds = routedRoutes.Select(route => route.Id).ToArray()
            };
            ObserveEventOptionPageLifecycle(page);
            var routedRoute = routedRoutes.FirstOrDefault();
            var routedConsumerId = routedRoute?.Id;
            var consumerId = ResolveFrameConsumerId(page, routedRoutes);
            RouteObserver?.Invoke(new ChaosRouteTrace(
                page.FrameSequence,
                page.Observation.RouteIds,
                consumerId,
                LastFeaturePrefetch?.FrameSequence == page.FrameSequence ? LastFeaturePrefetch : null));
            _lastRouteId = consumerId;
            RecordBranchTransition(context, page, consumerId);
            UpdateConfirmationProbeState(
                page,
                usedRegionProbe,
                centerConfirmation is not null,
                routedConsumerId,
                routedRoute?.ExpectsCenterConfirmation == true);
            var routeMs = Stopwatch.GetElapsedTime(routeStarted).TotalMilliseconds;

            var ocrStats = (ocr as IOcrDiagnosticsProvider)?.LastCall ?? OcrCallStats.Empty;
            if (!_ocrConfigLogged && ocr is IOcrDiagnosticsProvider ocrDiagnostics)
            {
                _ocrConfigLogged = true;
                context.LogInfo($"[ocr] {ocrDiagnostics.RuntimeConfiguration}", "analysis");
            }

            var bus = GetOrCreateFrameDispatchBus(context, cancellationToken);
            var publishStarted = Stopwatch.GetTimestamp();
            var publishResult = _synchronousFrameBus
                ? await bus.TryPublishAsync(
                        new FrameDelivery<ChaosModePage>(
                            context.SessionId,
                            page.FrameSequence,
                            consumerId ?? string.Empty,
                            page.Observation.Fingerprint.Value,
                            page,
                            frameLease.CapturedAt),
                        cancellationToken)
                    .ConfigureAwait(false)
                : bus.TryPublish(new FrameDelivery<ChaosModePage>(
                    context.SessionId,
                    page.FrameSequence,
                    consumerId ?? string.Empty,
                    page.Observation.Fingerprint.Value,
                    page,
                    frameLease.CapturedAt));
            var publishMs = Stopwatch.GetElapsedTime(publishStarted).TotalMilliseconds;
            ownershipTransferred = publishResult.Published;

            if (publishResult.Kind == FramePublishKind.NoConsumer)
            {
                _noConsumerStreak++;
                if (_noConsumerStreak == 5)
                {
                    LogUnknownPageOcr(context, page);
                }
            }
            else
            {
                _noConsumerStreak = 0;
            }

            // Only cache a recognition that actually resolved a consumer. Reusing an
            // unrecognised screen would replay the same failure on every later frame of a
            // static page (seen on the "点击屏幕可关闭" screen: the tap-to-close line was
            // missed once and reuse kept serving that miss, so the page never advanced).
            // A centre-confirmation probe covers a slice of the screen, so it is never cached.
            if (!reuseOcr)
            {
                _reusableRecognition = usedRegionProbe || !publishResult.Published
                    ? null
                    : recognized;
            }

            FrameTraceWriter.Record(
                new FrameTraceSample
                {
                    SessionId = context.SessionId,
                    FrameSequence = frameLease.Sequence,
                    CapturedAt = frameLease.CapturedAt,
                    IntervalMs = frameChange.IntervalMs,
                    FrameAgeMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds,
                    FrameWaitMs = frameWaitMs,
                    OcrMs = ocrMs,
                    DetectMs = ocrStats.DetectMs,
                    RecognizeMs = ocrStats.RecognizeMs,
                    BoxCount = ocrStats.BoxCount,
                    LineCount = ocrStats.LineCount,
                    OcrBatched = ocrStats.Batched,
                    RouteMs = routeMs,
                    Route = routedConsumerId ?? "none",
                    Consumer = consumerId ?? "none",
                    Publish = publishResult.Kind.ToString(),
                    TextLength = page.Recognized.Text.Length,
                    TextScore = page.Recognized.Score
                },
                frameChange);

            var sameTextAsPrevious = _lastRecognizedText.Length > 0
                                    && string.Equals(
                                        _lastRecognizedText,
                                        page.Recognized.Text,
                                        StringComparison.Ordinal);
            _repeatedTextFrames = sameTextAsPrevious ? _repeatedTextFrames + 1 : 0;
            _lastRecognizedText = page.Recognized.Text;
            LogFrameDiagnostics(
                context,
                frameLease,
                page,
                consumerId,
                frameChange,
                ocrStats,
                ocrMs,
                routeMs,
                predicatesMs,
                frameWaitMs,
                publishResult,
                frameSource,
                publishMs,
                RunElapsed,
                reuseOcr,
                sameTextAsPrevious,
                _repeatedTextFrames);
            CollectFrame(
                context,
                ocr,
                frameLease,
                page,
                consumerId,
                collectSource,
                stableMode,
                publishResult,
                frameChange,
                frameWaitMs,
                ocrMs,
                ocrStats,
                routeMs,
                predicatesMs);

            var sampleCreateMs = 0d;
            var archiveMs = 0d;
            if ((publishResult.Kind is FramePublishKind.Published
                 or FramePublishKind.NoConsumer)
                && frameLease.Sequence > Interlocked.Read(ref _lastSampleFrameSequence))
            {
                var sampleCreateStarted = Stopwatch.GetTimestamp();
                var sampleRequest = CreateFrameSampleRequest(
                    context,
                    page,
                    consumerId ?? NoConsumerSampleId,
                    frameLease.CapturedAt);
                sampleCreateMs = Stopwatch.GetElapsedTime(sampleCreateStarted).TotalMilliseconds;
                if (sampleRequest is not null)
                {
                    var archiveStarted = Stopwatch.GetTimestamp();
                    var sampleAccepted = await ArchiveFrameSampleAsync(
                            context,
                            sampleRequest,
                            cancellationToken)
                        .ConfigureAwait(false);
                    archiveMs = Stopwatch.GetElapsedTime(archiveStarted).TotalMilliseconds;
                    if (sampleAccepted)
                    {
                        Interlocked.Exchange(ref _lastSampleFrameSequence, frameLease.Sequence);
                    }
                }
            }
            var totalMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
            ReportSlowFrame(
                context,
                frameWaitMs,
                ocrMs,
                0,
                routeMs,
                sampleCreateMs,
                archiveMs,
                publishMs,
                totalMs);
            return publishResult.Kind is FramePublishKind.Published
                or FramePublishKind.NoConsumer
                or FramePublishKind.QueueOverflow;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                frameLease?.Dispose();
            }
        }
    }

    private ChaosModePage CreatePage(
        TaskContext context,
        FrameLease lease,
        IBgraFrameLease frame,
        OcrFrameResult recognized)
        => new(
            context,
            frame.Frame,
            lease.Sequence,
            recognized,
            _state,
            _actionArbiter,
            _commandBus,
            lease,
            ArmCenterConfirmationProbe)
        {
            Collector = _collect
        };

    private static int GetConfirmationProbeMissRounds(TaskContext context)
    {
        var configured = context.GetTaskConfig(
            ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
            2);
        return Math.Clamp(configured, 1, 10);
    }

    private void UpdateConfirmationProbeState(
        ChaosModePage page,
        bool usedRegionProbe,
        bool hasCenterConfirmation,
        string? routedConsumerId,
        bool expectsCenterConfirmation)
    {
        if (usedRegionProbe && hasCenterConfirmation)
        {
            Volatile.Write(ref _confirmationProbeArmed, 1);
            _lastProbeHitCenterConfirmation = true;
            Interlocked.Exchange(ref _confirmationProbeMisses, 0);
            return;
        }

        Volatile.Write(ref _confirmationProbeArmed, expectsCenterConfirmation ? 1 : 0);
        _lastProbeHitCenterConfirmation = false;
        Interlocked.Exchange(ref _confirmationProbeMisses, 0);
    }
    /// <summary>
    /// One compact line per processed frame. Replaces the previous three-line
    /// roi-probe/suppression/performance chatter with a single record that carries
    /// the timings and the screen-change measurement used to calibrate settle logic.
    /// </summary>
    /// <summary>Route of the previous frame; lets the next frame try the cheap footer probe.</summary>
    private string? _lastRouteId;

    private static readonly string[] FooterButtonRoutes =
    [
        "obtain-reward",
        "skip",
        "confirm",
        "shared-confirmation",
        "continue",
        "close-button",
        "close-page",
        "treat-approve"
    ];

    private static readonly string[] FooterButtonLabels =
    [
        "确认", "確定", "跳过", "跳過", "获得", "獲得", "继续", "繼續",
        "关闭", "關閉", "领取", "領取", "批准", "购买", "購買"
    ];

    private static bool IsFooterButtonOnlyRoute(string? routeId)
        => routeId is not null && Array.IndexOf(FooterButtonRoutes, routeId) >= 0;

    /// <summary>
    /// Cheap OCR of the footer band when the previous frame was a button-only page. A hit lets
    /// the frame skip the full-frame OCR; a miss falls back to it. Scripted OCR providers (the
    /// tests) are excluded so their expected call counts stay deterministic.
    /// </summary>
    private bool TryFooterButtonProbe(
        TaskContext context,
        FrameLease lease,
        IBgraFrameLease bgraFrameLease,
        IOcrProvider ocr,
        out OcrFrameResult? recognition)
    {
        recognition = null;
        if (ocr is not IOcrDiagnosticsProvider
            || !context.GetTaskConfig("按钮页快速识别", true))
        {
            return false;
        }

        var frame = bgraFrameLease.Frame;
        var scope = OcrScanScope.FromRelative(
            "footer-buttons",
            frame.Width,
            frame.Height,
            0.20,
            0.84,
            1.0,
            1.0);
        var started = Stopwatch.GetTimestamp();
        var probe = _regionOcrAnalyzer.Analyze(frame, scope, ocr);
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var hit = probe.Recognition.Lines.Any(line =>
            FooterButtonLabels.Any(label => line.Text.Contains(label, StringComparison.Ordinal)));
        context.LogDebug(
            $"[roi-probe] 帧 #{lease.Sequence} scope=footer-buttons hit={(hit ? "true" : "false")} ocr={elapsedMs:0}ms");
        if (!hit)
        {
            return false;
        }

        recognition = probe.Recognition;
        return true;
    }

    /// <summary>决策提交后等待页面变化的帧数上限；超过就判定动作失败并重新决策。</summary>
    private const int RepairAfterSuppressedFrames = 4;

    /// <summary>
    /// 批次 W2（实机 2026-12-28 23:54）：「获得奖励」页点「领取」后画面慢慢渐变、文字不变，第一次点击
    /// 常常没生效，要等满 4 帧 repair 再点一次才切页（a 机日志 [repair] route=obtain-reward 13 次，每次都是
    /// repair 后重点才离开，每次白等约 5 秒）。只对 obtain-reward 缩短到 2 帧，其它路由不变。
    /// </summary>
    internal const int ObtainRewardRepairAfterSuppressedFrames = 2;

    /// <summary>本路由动作提交后，最多只验证不重复决策的帧数（超过就 repair 重新决策）。</summary>
    internal static int GetRepairAfterSuppressedFrames(string? routeId)
        => string.Equals(routeId, "obtain-reward", StringComparison.Ordinal)
            ? ObtainRewardRepairAfterSuppressedFrames
            : RepairAfterSuppressedFrames;

    private string _suppressFingerprint = string.Empty;

    private string _suppressRouteId = string.Empty;

    private int _suppressFrames;

    /// <summary>底部区域探测只在"同一页"的帧上使用；超过这个变化量说明已切页。</summary>
    private const double FooterProbeMaxScreenChange = 15.0;

    /// <summary>这些路由的动作是"选中"，不会切页，不需要等页面变化。</summary>
    private static bool IsSelectionLikeRoute(string? routeId)
        => routeId is "select-card"
            or "reflash"
            or "card-reward"
            or "destiny-choice"
            or "card-assign"
            or "equipment"
            or "copy-member"
            or "copy-card-choice"
            or "copy"
            or "remove"
            or "three-choice-remove"
            or "grant-flash"
            or "convert-card"
            or "discovery-select"
            or "negotiation";

    private static void LogFrameDiagnostics(
        TaskContext context,
        FrameLease lease,
        ChaosModePage page,
        string? consumerId,
        FrameChange change,
        OcrCallStats ocrStats,
        double ocrMs,
        double routeMs,
        double predicatesMs,
        double waitMs,
        FramePublishResult publishResult,
        string frameSource,
        double handleMs,
        TimeSpan runElapsed,
        bool ocrReused,
        bool sameTextAsPrevious,
        int repeatedTextFrames)
    {
        static string F(double value) => double.IsNaN(value) ? "-" : value.ToString("0.0");

        context.LogInfo(
            $"[frame] #{lease.Sequence} src={frameSource} route={consumerId ?? "none"} " +
            $"wait={waitMs:0} ocr={ocrMs:0} det={ocrStats.DetectMs:0} rec={ocrStats.RecognizeMs:0} " +
            $"boxes={ocrStats.BoxCount} lines={ocrStats.LineCount} batch={(ocrStats.Batched ? 1 : 0)} " +
            $"routeMs={routeMs:0} pred={predicatesMs:0} handle={handleMs:0} " +
            $"run={(int)runElapsed.TotalHours}:{runElapsed.Minutes:00}:{runElapsed.Seconds:00} " +
            $"dt={change.IntervalMs:0} " +
            $"mae={F(change.Full)}/{F(change.Center)}/{F(change.BottomRight)}/{F(change.Top)} " +
            $"pub={publishResult.Kind} text={page.Recognized.Text.Length}",
            "analysis");

        // 统计用：哪些帧的 OCR 其实是浪费的（文字和上一帧完全一样 / 只差动画背景），
        // 以及这些帧各自的等待与处理耗时。单独写 frame-waste.jsonl，方便离线分析。
        var wastedOcrMs = !ocrReused && sameTextAsPrevious ? ocrMs : 0;
        context.LogInfo(
            "{"
            + $"\"seq\":{lease.Sequence},"
            + $"\"route\":\"{consumerId ?? "none"}\","
            + $"\"dt\":{change.IntervalMs:0},"
            + $"\"wait\":{waitMs:0},"
            + $"\"ocr\":{ocrMs:0},"
            + $"\"det\":{ocrStats.DetectMs:0},"
            + $"\"rec\":{ocrStats.RecognizeMs:0},"
            + $"\"routeMs\":{routeMs:0},"
            + $"\"handle\":{handleMs:0},"
            + $"\"reused\":{(ocrReused ? "true" : "false")},"
            + $"\"sameText\":{(sameTextAsPrevious ? "true" : "false")},"
            + $"\"repeatTextFrames\":{repeatedTextFrames},"
            + $"\"wastedOcr\":{wastedOcrMs:0},"
            + $"\"lines\":{ocrStats.LineCount},"
            + $"\"boxes\":{ocrStats.BoxCount}"
            + "}",
            "waste");
    }

    /// <summary>
    /// Dump the recognised text of a page that no route matches. Without this the log
    /// only shows "route=none" and diagnosing the stall requires a screenshot plus an
    /// offline OCR run.
    /// </summary>
    /// <summary>
    /// Periodic memory snapshot (every 30 s) written to analysis.log. A frame is 5.76 MB, so a
    /// steady climb means frames are being retained, while a high fragmented value with a flat
    /// heap means large-object-heap fragmentation — the two failure modes behind "Failed to
    /// allocate N bytes" on a machine with plenty of free RAM.
    /// </summary>
    private static void MaybeLogMemory(TaskContext context)    {
        var now = Stopwatch.GetTimestamp();
        var previous = Volatile.Read(ref _lastMemoryLogTimestamp);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(30))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastMemoryLogTimestamp, now, previous) != previous)
        {
            return;
        }

        const long Megabyte = 1024L * 1024L;
        var info = GC.GetGCMemoryInfo();
        context.LogInfo(
            $"[memory] ws={Environment.WorkingSet / Megabyte}MB managed={GC.GetTotalMemory(false) / Megabyte}MB "
            + $"heap={info.HeapSizeBytes / Megabyte}MB fragmented={info.FragmentedBytes / Megabyte}MB "
            + $"committed={info.TotalCommittedBytes / Megabyte}MB "
            + $"gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)}",
            "analysis");
    }

    private static long _lastMemoryLogTimestamp;

    private void LogUnknownPageOcr(TaskContext context, ChaosModePage page)
    {
        var lines = page.Recognized.Lines;
        var rendered = string.Join(
            " | ",
            lines.Take(25).Select(line =>
            {
                var relX = (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width;
                var relY = (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
                return $"({relX:0.000},{relY:0.000}) {line.Text} [{line.Score:0.00}]";
            }));

        context.LogInfo(
            $"[unknown-page] 连续 {_noConsumerStreak} 帧无消费者，帧 #{page.FrameSequence}，" +
            $"共 {lines.Count} 行：{rendered}",
            "analysis");
    }

    private FrameDispatchBus<ChaosModePage> GetOrCreateFrameDispatchBus(
        TaskContext context,
        CancellationToken cancellationToken)
    {
        lock (_frameDispatchBusGate)
        {
            if (_frameDispatchBus is null
                || (_frameDispatchBus.IsCompleted && !_frameDispatchBus.IsFaulted))
            {
                var consumers = new List<FrameConsumer<ChaosModePage>>
                {
                    new(TargetMemberArchiveConsumerId, ProcessFrameBusDeliveryAsync),
                    new(ResumeTargetMemberArchiveConsumerId, ProcessFrameBusDeliveryAsync),
                    new(SaveTargetMemberConsumerId, ProcessFrameBusDeliveryAsync)
                };
                consumers.AddRange(_frameRouter.Routes.Select(route =>
                    new FrameConsumer<ChaosModePage>(route.Id, ProcessFrameBusDeliveryAsync)));

                _frameDispatchBus = new FrameDispatchBus<ChaosModePage>(
                    consumers,
                    capacity: 8,
                    consumerTimeout: _synchronousFrameBus
                        ? SynchronousConsumerTimeout
                        : TimeSpan.FromSeconds(30),
                    errorSink: error => LogFrameDispatchError(context, error),
                    cancellationToken: cancellationToken,
                    synchronous: _synchronousFrameBus);
                if (_synchronousFrameBus)
                {
                    context.LogInfo(
                        $"[frame] 帧总线运行在同步派发模式：消费者独占执行，处理完成后才取下一帧；" +
                        $"单次消费者超时 {SynchronousConsumerTimeout.TotalSeconds:0}s。",
                        "analysis");
                }
            }

            return _frameDispatchBus;
        }
    }

    private string? ResolveFrameConsumerId(
        ChaosModePage page,
        IReadOnlyList<FrameRoute<ChaosModePage>> routedRoutes)
    {
        // 复用本帧已算好的路由结果：之前这里又调了一次 ResolvePriorityOverlay + Resolve，
        // 等于把 65 条谓词重跑一遍（实测每帧 200~360ms）。
        var priorityOverlay = routedRoutes.FirstOrDefault(route => route.IsPriorityOverlay);
        if (priorityOverlay is not null)
        {
            return priorityOverlay.Id;
        }

        if (_targetMemberArchiveFlow.IsActive)
        {
            return TargetMemberArchiveConsumerId;
        }

        var routed = routedRoutes.FirstOrDefault();

        var targetName = page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
        if (targetName.Length > 0 && !page.State.SaveTargetMember)
        {
            if (LooksLikeTargetMemberListPage(page))
            {
                return ResumeTargetMemberArchiveConsumerId;
            }

            // Python handle_save_target_member (utils_chaos.py:708)：生命值为 0% 也不算主界面。
            if (GetCurrentHpPercent(page) is > 0)
            {
                return SaveTargetMemberConsumerId;
            }
        }

        // Python #17 handle_archive_target_member：没经过 #3 也认信息统计页面（memberinfo）。
        if (ShouldEnterTargetMemberArchive(page))
        {
            return TargetMemberArchiveConsumerId;
        }

        return routed?.Id;
    }

    private static FrameSampleRequest? CreateFrameSampleRequest(
        TaskContext context,
        ChaosModePage page,
        string consumerId,
        DateTimeOffset capturedAt)
    {
        var sink = context.FrameSamples;
        if (sink is null || !sink.IsEnabled)
        {
            return null;
        }

        var lines = page.Recognized.Lines
            .Select(line => new OcrTextLine(
                line.Text,
                line.Score,
                new OcrTextRegion(
                    line.Region.X,
                    line.Region.Y,
                    line.Region.Width,
                    line.Region.Height)))
            .ToArray();
        return new FrameSampleRequest(
            context.SessionId,
            context.RunId,
            consumerId,
            page.FrameSequence,
            capturedAt,
            new BgraFrame(page.Frame.Width, page.Frame.Height, page.Frame.Pixels),
            new OcrFrameResult(page.Recognized.Text, page.Recognized.Score, lines),
            page.Observation.Fingerprint.Value);
    }

    private static async ValueTask<bool> ArchiveFrameSampleAsync(
        TaskContext context,
        FrameSampleRequest request,
        CancellationToken cancellationToken)
    {
        var sink = context.FrameSamples;
        if (sink is null)
        {
            return false;
        }

        try
        {
            if (sink is IBackgroundFrameSampleArchiveSink backgroundSink)
            {
                var accepted = backgroundSink.TryEnqueue(request);
                if (!accepted)
                {
                    context.LogInfo(
                        $"派发样本未入队：{request.ConsumerId} · 帧 #{request.FrameSequence}，将在下一帧继续尝试。",
                        "warning");
                }

                return accepted;
            }

            var result = await sink.CaptureAsync(request, cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                return true;
            }

            switch (result.Outcome)
            {
                case FrameSampleArchiveOutcome.Saved:
                    context.LogDebug($"派发样本归档：{request.ConsumerId} · {result.SavedCount}/{result.Limit} · {Path.GetFileName(result.ImagePath!)}");
                    break;
                case FrameSampleArchiveOutcome.Duplicate:
                    context.LogDebug($"派发样本归档跳过：{request.ConsumerId} · {result.SavedCount}/{result.Limit} · 重复帧");
                    break;
                case FrameSampleArchiveOutcome.LimitReached:
                    context.LogDebug($"派发样本归档跳过：{request.ConsumerId} · {result.SavedCount}/{result.Limit} · 已达上限");
                    break;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            context.LogInfo(
                $"开发派发样本保存失败：{request.ConsumerId} · {exception.Message}",
                "warning");
            return false;
        }
    }
    private async ValueTask ProcessFrameBusDeliveryAsync(
        FrameDelivery<ChaosModePage> delivery,
        CancellationToken cancellationToken)
    {
        var page = delivery.Payload;
        try
        {
            await _frameActionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (page.FrameSequence <= Volatile.Read(ref _lastSerializedFrameSequence))
                {
                    page.Context.LogDebug(
                        $"忽略过期帧 #{page.FrameSequence}，当前已处理到帧 #{Volatile.Read(ref _lastSerializedFrameSequence)}。");
                    return;
                }

                try
                {
                    var actualConsumerId = ResolveFrameConsumerId(
                        page,
                        _frameRouter.ResolveCandidates(page));
                    if (!string.Equals(actualConsumerId, delivery.ConsumerId, StringComparison.Ordinal))
                    {
                        var reason = actualConsumerId is null
                            ? $"消费者 {delivery.ConsumerId} 收到本帧，但当前帧没有匹配消费者。"
                            : $"消费者 {delivery.ConsumerId} 收到本帧，但当前路由消费者是 {actualConsumerId}。";
                        ReportConsumerRejected(delivery, reason);
                        return;
                    }
                    if (!string.Equals(actualConsumerId, "select-card", StringComparison.Ordinal))
                    {
                        page.State.ResetCardSelectionSearch();
                    }


                    var routedDefinition = _frameRouter.FindById(actualConsumerId!);
                    var actionKey = routedDefinition?.UseActionBoundary == false ? null : ResolveActionBoundaryKey(actualConsumerId!, page);
                    var observationDecision = _actionArbiter.ObservePage(
                        page.Observation,
                        actionKey,
                        GetActionRecoveryWaitFrames(page));
                    // 选牌/选人这类动作本来就不改页面：抑制等待没有意义，交给处理器自己
                    // 的"选中锁 + 确认"逻辑处理；只有会切页的动作才需要等页面变化。
                    var waitsForPageChange = !IsSelectionLikeRoute(delivery.ConsumerId);
                    if (waitsForPageChange
                        && observationDecision.Kind == ActionDecisionKind.SuppressDuplicate)
                    {
                        Interlocked.Exchange(ref _lastSuppressedFrameSequence, page.FrameSequence);
                        var runFrames = Interlocked.Increment(ref _suppressedRunFrames);
                        if (runFrames % 20 == 0)
                        {
                            page.Context.LogDebug(
                                $"[suppress] route={delivery.ConsumerId} frames={runFrames} running=1");
                        }

                        // 决策已提交：同一页面状态下不再重新决策，只等页面变化。
                        // 之前这里只记日志、仍然把处理器跑一遍，于是"最后那次决策"覆盖了正确的选择。
                        // 但等待必须有上限：预期变化一直没出现，说明这次动作失败，要重试（修复）。
                        // 注意：不能用画面指纹来判断"页面是否变了"——事件页/结算页背景有动画，
                        // 指纹每帧都不同，那样计数会被不断清零，抑制永远不释放（页面就卡死了）。
                        if (!string.Equals(_suppressRouteId, delivery.ConsumerId, StringComparison.Ordinal))
                        {
                            _suppressRouteId = delivery.ConsumerId;
                            _suppressFrames = 0;
                        }

                        _suppressFrames++;
                        var repairAfterFrames = GetRepairAfterSuppressedFrames(delivery.ConsumerId);
                        if (_suppressFrames <= repairAfterFrames)
                        {
                            page.Context.LogDebug(
                                $"[decision] route={delivery.ConsumerId} 本页已决策，"
                                + $"本帧只验证不重复决策（{_suppressFrames}/{repairAfterFrames}）。");
                            return;
                        }

                        page.Context.LogInfo(
                            $"[repair] route={delivery.ConsumerId} 预期变化 {repairAfterFrames} 帧未出现，"
                            + "判定本次动作失败，重新决策。",
                            "activity");
                        _suppressFrames = 0;
                        _suppressFingerprint = string.Empty;
                    }

                    _collect.BeginConsumer(page, delivery.ConsumerId, actionKey);
                    var inputCountBefore = page.DispatchedInputCount;
                    var handled = delivery.ConsumerId switch
                    {
                        TargetMemberArchiveConsumerId => await HandleTargetMemberArchiveAsync(
                            page,
                            cancellationToken).ConfigureAwait(false),

                        ResumeTargetMemberArchiveConsumerId => await HandleResumeTargetMemberArchiveAsync(
                            page,
                            cancellationToken).ConfigureAwait(false),
                        SaveTargetMemberConsumerId => await HandleSaveTargetMemberAsync(
                            page,
                            cancellationToken).ConfigureAwait(false),
                        _ => await HandlePageAsync(
                            page,
                            cancellationToken,
                            delivery.ConsumerId).ConfigureAwait(false)
                    };

                    if (page.DispatchedInputCount > inputCountBefore)
                    {
                        RecordBranchAction(page, delivery.ConsumerId, actionKey);
                    }

                    if (handled)
                    {
                        FlushSuppressedRun(page.Context, delivery.ConsumerId);
                        _frameDispatchErrorLogGate.Reset();
                        AdvanceLastSequence(page.FrameSequence);
                        _lastUnhandledPageSignature = string.Empty;
                        _lastUnhandledPageLogAt = DateTimeOffset.MinValue;
                        return;
                    }

                    ReportConsumerRejected(
                        delivery,
                        $"消费者 {delivery.ConsumerId} 已接收帧 #{page.FrameSequence}，但未处理当前页面。");
                }
                finally
                {
                    AdvanceSequence(ref _lastSerializedFrameSequence, page.FrameSequence);
                }
            }
            finally
            {
                _frameActionGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _frameDispatchBus?.ReportConsumerFailed(delivery, exception);
        }
        finally
        {
            page.DisposeFrame();
        }
    }

    /// <summary>
    /// Emit one summary line per suppressed run instead of one line per frame.
    /// The line always carries the exact frame count so totals stay recoverable.
    /// </summary>
    private void FlushSuppressedRun(TaskContext context, string consumerId)
    {
        var frames = Interlocked.Exchange(ref _suppressedRunFrames, 0);
        if (frames > 0)
        {
            context.LogInfo($"[suppress] route={consumerId} frames={frames} running=0", "analysis");
        }
    }

    private void RecordBranchAction(
        ChaosModePage page,
        string consumerId,
        string? actionKey)
    {
        var description = page.LastDispatchedActionDescription;
        if (string.IsNullOrWhiteSpace(description))
        {
            description = actionKey ?? "input";
        }

        var sample = _branchTransitionTracker.RecordActionAndResolve(new FrameBranchAction(
            page.Context.SessionId,
            page.Context.RunId,
            page.FrameSequence,
            DateTimeOffset.Now,
            consumerId,
            page.Observation.PrimaryRouteId ?? consumerId,
            page.Observation.Fingerprint.Value,
            actionKey ?? string.Empty,
            description,
            page.LastDispatchedActionExpectsCenterConfirmation));
        if (sample is not null)
        {
            LogBranchSample(page.Context, sample);
        }
    }

    private void RecordBranchTransition(
        TaskContext context,
        ChaosModePage page,
        string? consumerId)
    {
        var sample = _branchTransitionTracker.ObserveFrame(new FrameBranchFrame(
            context.SessionId,
            context.RunId,
            page.FrameSequence,
            page.Observation.CapturedAt,
            consumerId ?? string.Empty,
            page.Observation.PrimaryRouteId ?? string.Empty,
            page.Observation.Fingerprint.Value,
            page.Observation.HasCenterConfirmation));
        if (sample is not null)
        {
            LogBranchSample(context, sample);
        }
    }

    private static void LogBranchSample(TaskContext context, FrameBranchTransitionSample sample)
    {
        var tag = sample.FirstQualified ? "branch-summary" : "branch";
        context.LogInfo(
            JsonSerializer.Serialize(sample, BranchLogJsonOptions),
            tag);
    }

    private void ReportConsumerRejected(
        FrameDelivery<ChaosModePage> delivery,
        string reason)
    {
        _frameDispatchBus?.ReportConsumerRejected(delivery, reason);
    }

    internal static string GetFrameDispatchLogTag(FrameDispatchErrorKind kind)
        => kind switch
        {
            FrameDispatchErrorKind.NoConsumer => "error",
            FrameDispatchErrorKind.QueueOverflow => "warning",
            // A timeout is recoverable: the consumer is cancelled and the next frame
            // continues. It is surfaced as a warning so it reaches runtime.log at once.
            FrameDispatchErrorKind.ConsumerTimeout => "warning",
            _ => "error"
        };

    private void LogFrameDispatchError(
        TaskContext context,
        FrameDispatchError error)
    {
        // A consumer timeout is a one-off stall, not a streak: it must reach the operator
        // immediately (runtime.log), not sit behind the "3 consecutive errors" gate. The
        // message already carries how long the consumer had been running.
        if (error.Kind == FrameDispatchErrorKind.ConsumerTimeout)
        {
            context.LogInfo(
                $"帧总线警告 [ConsumerTimeout] 帧 #{error.FrameSequence} 消费者={error.ConsumerId}：{error.Message}",
                GetFrameDispatchLogTag(error.Kind));
            return;
        }

        var threshold = Math.Clamp(
            context.GetTaskConfig(
                ChaosModeConfigSchema.FrameDispatchErrorAlertThresholdKey,
                3),
            3,
            5);
        var decision = _frameDispatchErrorLogGate.Record(error, threshold);
        if (decision.Kind == FrameDispatchErrorLogDecisionKind.Suppress)
        {
            return;
        }

        if (decision.Kind == FrameDispatchErrorLogDecisionKind.Observe)
        {
            context.LogDebug(
                $"Frame dispatch error streak {decision.ConsecutiveCount}/{threshold}: [{error.Kind}] frame #{error.FrameSequence} consumer={error.ConsumerId}.");
            return;
        }

        var tag = GetFrameDispatchLogTag(error.Kind);
        var prefix = string.Equals(tag, "error", StringComparison.Ordinal)
            ? "帧总线下发错误"
            : "帧总线诊断";
        context.LogInfo(
            $"{prefix} [{error.Kind}] 帧 #{error.FrameSequence} 消费者={error.ConsumerId}：{error.Message}",
            tag);
    }
}
