using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Automation.Core.Arbitration;
using Automation.Core.DeveloperTools;
using Automation.Core.Dispatching;
using Automation.Core.Events;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask : ITaskModule
{
    private const string GameLanguageKey = "游戏语言";
    private const string TraditionalChinese = "繁体中文";
    private const string CardRewardSkipActionKey = "card-reward-skip";
    private const string CardAssignmentSkipActionKey = "card-assignment-skip";

    /// <summary>Fixed 跳过 position on the assignment page (the button is always present).</summary>
    private static readonly RelativePoint CardAssignmentSkipPoint = new(0.737, 0.928);
    private const string ConvertInactiveActionKey = "convert-inactive";
    private const string FlashEffectCardsActionKey = "flash-effect-cards";
    private const string EquipmentInstallTransitionActionKey = "equipment-install-transition";
    private const string EquipmentInstallConfirmWaitActionKey = "equipment-install-confirm-wait";

    /// <summary>Consecutive misses while reading the equipment on the install page.</summary>
    private const string EquipmentInstallCandidateMissKey = "equipment-install-candidate-miss";

    /// <summary>After this many unreadable frames the install is abandoned for 提炼.</summary>
    private const int EquipmentInstallCandidateMissLimit = 5;
    private const int PageActionMaxAttempts = 5;

    /// <summary>
    /// How many 确认 clicks the equipment install may send before the attempt is rolled back and
    /// the member has to be selected again. A confirmation click that never leaves the page
    /// usually means the member was never selected, so re-selecting is the only real recovery.
    /// </summary>
    private const int MaxEquipmentConfirmAttempts = 3;

    private static readonly TimeSpan FrameWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ExpeditionResultRecountWindow = TimeSpan.FromSeconds(60);
    private static readonly RelativeRegion CenterConfirmationProbeRegion =
        new(0.009, 0.168, 0.977, 0.875);
    private static readonly RelativePoint FooterConfirmButtonHotspot =
        new(0.921, 0.931);
    private const string CenterConfirmationProbeId = "center-confirmation";

    /// <summary>
    /// 选中类页面的收尾：确认按钮已变橙说明选择完成，直接点确认。这些页面不再依赖 confirm
    /// 兜底（它已排到最后），必须自己闭环"选中 → 确认"。
    /// </summary>
    private static async ValueTask<bool> TryConfirmSelectionAsync(
        ChaosModePage page,
        string message,
        CancellationToken cancellationToken)
    {
        var state = FindFooterConfirmButtonState(page);
        if (state.State != ConfirmButtonState.Enabled || state.Point is null)
        {
            return false;
        }

        if (!TryBeginOneShotClick(page, $"confirm-selection:{message}"))
        {
            return true;
        }

        page.Context.LogInfo($"{message}（确认按钮已可用）。", "activity");
        await ClickPointAsync(page, state.Point.Value, message, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Minimum frames before a sent 安装装备确认 may be clicked again.</summary>
    private const int EquipmentConfirmRetryFrames = 8;

    /// <summary>Frames a closed hint page may persist before it is clicked again.</summary>
    private const int ClosePageRetryFrames = 6;

    /// <summary>
    /// One click per page for "the hint is on screen, so tap it" handlers. A frame captured
    /// before the tap landed (or a reused OCR result) shows the same hint again and used to
    /// produce a second tap on whatever the game had already switched to.
    /// </summary>
    private static bool TryBeginOneShotClick(
        ChaosModePage page,
        string actionKey,
        int retryFrames = ClosePageRetryFrames)
    {
        var fingerprint = page.Observation.Fingerprint.Value;
        if (page.State.OneShotClickKeys.TryGetValue(actionKey, out var previous)
            && string.Equals(previous, fingerprint, StringComparison.Ordinal)
            && page.State.OneShotClickFrames.TryGetValue(actionKey, out var frame)
            && page.FrameSequence - frame < retryFrames)
        {
            page.Context.LogDebug($"[one-shot] {actionKey} 本页已点过，等待页面变化，不重复点击。");
            return false;
        }

        page.State.OneShotClickKeys[actionKey] = fingerprint;
        page.State.OneShotClickFrames[actionKey] = page.FrameSequence;
        return true;
    }

    private static async ValueTask HandleRecognitionFailureAsync(
        ChaosModePage page,
        string actionKey,
        string condition,
        RelativePoint intendedFixedPoint,
        CancellationToken cancellationToken)
    {
        var configuredRounds = page.Context.GetTaskConfig(
            ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
            2);
        var fallbackRounds = Math.Clamp(configuredRounds, 1, 10);
        var missCount = page.State.IncrementRecognitionMiss(actionKey);
        if (missCount < fallbackRounds)
        {
            page.Context.LogInfo(
                $"{condition}（{missCount}/{fallbackRounds}轮），等待下一轮重新识别。",
                "warning");
            return;
        }

        if (missCount > fallbackRounds)
        {
            return;
        }

        page.Context.LogInfo(
            $"连续{fallbackRounds}轮{condition}；固定位置点击已禁止，保存诊断现场。",
            "warning");
        var contextLogs = BuildRecognitionFailureContext(
            page,
            actionKey,
            condition,
            intendedFixedPoint,
            fallbackRounds);
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.FixedClickBlockedReasonId,
                candidateActionLabel: $"已阻止固定点击：{condition}",
                candidateX: intendedFixedPoint.X,
                candidateY: intendedFixedPoint.Y,
                contextLogs: contextLogs,
                candidateActionSource: "固定位置兜底已禁止",
                force: true,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static string BuildRecognitionFailureContext(
        ChaosModePage page,
        string actionKey,
        string condition,
        RelativePoint? intendedFixedPoint,
        int? fallbackRounds)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"会话: {page.Context.SessionId}");
        builder.AppendLine($"帧序号: {page.FrameSequence}");
        builder.AppendLine($"动作: {actionKey}");
        builder.AppendLine($"条件: {condition}");
        if (fallbackRounds is not null)
        {
            builder.AppendLine($"连续未识别轮数: {fallbackRounds.Value}");
        }

        if (intendedFixedPoint is not null)
        {
            builder.AppendLine(
                $"原固定坐标: ({intendedFixedPoint.Value.X:0.0000}, {intendedFixedPoint.Value.Y:0.0000})");
        }
        builder.AppendLine("OCR:");
        foreach (var line in page.Recognized.Lines)
        {
            builder.AppendLine(
                $"- {line.Text} | score={line.Score:0.0000} | x={line.Region.X}, y={line.Region.Y}, w={line.Region.Width}, h={line.Region.Height}");
        }

        builder.AppendLine("最近日志:");
        foreach (var log in page.Context.GetRecentLogs())
        {
            builder.AppendLine(log);
        }

        return builder.ToString();
    }

    // 处理顺序整体对齐 Python 版 utils_chaos.PAGE_HANDLERS，括号里的编号是
    // Python PAGE_HANDLERS 中的下标。事件页必须先于通用文字按钮处理，避免
    // OCR 把事件描述里的“确认”拆成独立文本框后误点中央区域。
    private readonly ChaosRunState _state = new();
    private readonly FullFrameOcrAnalyzer _frameOcrAnalyzer = new();
    private readonly RegionOcrAnalyzer _regionOcrAnalyzer = new();
    private readonly SessionEventBus _eventBus = new();
    private readonly ActionArbiter _actionArbiter = new();
    private readonly ChaosCommandBus _commandBus = new();
    private readonly FrameRouter<ChaosModePage> _frameRouter = new(CreateFrameRoutes());
    private readonly TargetMemberArchiveFlow _targetMemberArchiveFlow;
    private readonly bool _useFrameDispatchBus;
    private readonly bool _synchronousFrameBus;
    private readonly object _frameDispatchBusGate = new();
    private readonly SemaphoreSlim _frameActionGate = new(1, 1);
    private FrameDispatchBus<ChaosModePage>? _frameDispatchBus;
    private long _lastSequence;
    private long _lastSerializedFrameSequence = -1;
    private long _lastSampleFrameSequence;
    private int _disposed;
    private int _confirmationProbeArmed;
    private bool _lastProbeHitCenterConfirmation;
    private int _confirmationProbeMisses;

    private void AdvanceLastSequence(long sequence)
        => AdvanceSequence(ref _lastSequence, sequence);

    private void ArmCenterConfirmationProbe()
    {
        if (Interlocked.CompareExchange(ref _confirmationProbeArmed, 1, 0) == 0)
        {
            Interlocked.Exchange(ref _confirmationProbeMisses, 0);
        }
    }

    internal static void AdvanceSequence(ref long target, long sequence)
    {
        long current;
        do
        {
            current = Volatile.Read(ref target);
            if (sequence <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, sequence, current) != current);
    }
    private bool _waitingReported;
    private DateTimeOffset _waitingReportedAt = DateTimeOffset.MinValue;

    /// <summary>Route set cached for the current OCR fingerprint (predicted-first routing).</summary>
    private IReadOnlyList<FrameRoute<ChaosModePage>> _routedRoutes = [];
    private string _routedFingerprint = string.Empty;
    private int _routedReuseCount;
    private int _routedReuse;

    /// <summary>Frames a cached route set may serve before a full re-evaluation.</summary>
    private const int RoutedReuseLimit = 4;

    /// <summary>
    /// Minimum gap between "no new frame" reports. A static screen produces no frames at all,
    /// so reporting every poll flooded the log with warning pairs.
    /// </summary>
    private static readonly TimeSpan WaitingLogInterval = TimeSpan.FromSeconds(15);
    private bool _runtimeFeatureTemplatesInitialized;
    private DateTimeOffset _lastPerformanceLogAt = DateTimeOffset.MinValue;
    private string _lastUnhandledPageSignature = string.Empty;
    private DateTimeOffset _lastUnhandledPageLogAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan RestConfirmationTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Watchdog for one synchronous consumer call. A handler only computes and clicks; its
    /// bounded costs are one freshness peek per click (≤200 ms), the event double-click gap
    /// (150 ms) and at most a handful of clicks per equipment/member flow, so the realistic
    /// worst case stays near 1–3 s. Ten seconds keeps roughly a 3× margin while still
    /// surfacing a genuine hang inside one screen cycle, instead of freezing the run.
    /// </summary>
    public static readonly TimeSpan SynchronousConsumerTimeout = TimeSpan.FromSeconds(10);

    public ChaosModeTask(
        TimeSpan? targetMemberArchiveTimeout = null,
        bool useFrameDispatchBus = false,
        bool synchronousFrameBus = true)
    {
        _useFrameDispatchBus = useFrameDispatchBus;
        _synchronousFrameBus = useFrameDispatchBus && synchronousFrameBus;
        _targetMemberArchiveFlow = new TargetMemberArchiveFlow(
            targetMemberArchiveTimeout ?? TimeSpan.FromSeconds(8));
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FrameDispatchBus<ChaosModePage>? bus;
        lock (_frameDispatchBusGate)
        {
            bus = _frameDispatchBus;
            _frameDispatchBus = null;
        }

        if (bus is not null)
        {
            await bus.DisposeAsync().ConfigureAwait(false);
        }

        _frameActionGate.Dispose();
    }

    public string ModuleId => "ChaosMode";
    public string DisplayName => "自动卡厄思模式";

    public void DispatchEscapeCommand(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("逃脱指令必须包含原因。", nameof(reason));
        }

        _commandBus.Dispatch(new EscapeCommand(reason.Trim(), DateTimeOffset.UtcNow));
    }
    /// <summary>当前单局运行状态（对应 Python node_status），供后续处理器读写与测试。</summary>
    public ChaosRunState RunState => _state;

    public async ValueTask<bool> RunOnceAsync(
        TaskContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ocr = context.Ocr
            ?? throw new InvalidOperationException("自动卡厄思模式需要 OCR 服务，但当前会话没有加载 OCR。 ");

        EnsureRuntimeFeatureTemplates(context);

        if (_useFrameDispatchBus)
        {
            return await RunFrameBusOnceAsync(context, ocr, cancellationToken).ConfigureAwait(false);
        }

        var runStarted = Stopwatch.GetTimestamp();
        FrameLease frameLease;
        try
        {
            frameLease = Volatile.Read(ref _lastSequence) == 0
                ? await context.GetLatestFrameAsync(cancellationToken).ConfigureAwait(false)
                : await context
                    .GetNextFrameAsync(Volatile.Read(ref _lastSequence), FrameWaitTimeout, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!_waitingReported)
            {
                _waitingReported = true;
                context.Activity?.Report(new SessionActivity(
                    SessionActivityKind.Waiting,
                    ModuleId,
                    DisplayName,
                    "waiting-frame",
                    "等待游戏画面",
                    "抓帧暂时没有新画面，卡厄思处理器继续等待。",
                    null,
                    null,
                    DateTimeOffset.Now));
                context.LogInfo("等待新画面超时，卡厄思处理器将继续重试。", "warning");
            }

            return true;
        }

        var frameWaitMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
        _waitingReported = false;
        using (frameLease)
        {
            if (frameLease is not IBgraFrameLease bgraFrameLease)
            {
                throw new InvalidOperationException(
                    $"自动卡厄思模式仅支持 BGRA 帧，当前帧类型为 {frameLease.GetType().Name}。 ");
            }

            var ocrStarted = Stopwatch.GetTimestamp();
            var analysis = _frameOcrAnalyzer.Analyze(
                context.SessionId,
                frameLease,
                ocr,
                _eventBus);
            var recognized = analysis.Recognition;
            var ocrMs = Stopwatch.GetElapsedTime(ocrStarted).TotalMilliseconds;
            AdvanceLastSequence(frameLease.Sequence);
            var page = new ChaosModePage(
                context,
                bgraFrameLease.Frame,
                frameLease.Sequence,
                recognized,
                _state,
                _actionArbiter,
                _commandBus,
                frameLease,
                ArmCenterConfirmationProbe);

            var centerConfirmation = FindCenterConfirmation(page);
            var frameObservation = PageObservation.FromOcr(
                context.SessionId,
                page.FrameSequence,
                page.Frame.Width,
                page.Frame.Height,
                page.Recognized,
                centerConfirmation?.Point,
                frameLease.CapturedAt);
            page.Observation = frameObservation;
            ObserveEquipmentInstallLifecycle(page);
            // Python #1/#2/#5/#6/#7：每帧在路由之前执行（见 ChaosModeTask.Progress.cs）。
            if (RunFramePrelude(page))
            {
                return true;
            }

            // ResolveFrameRoutes 与 _frameRouter.ResolveCandidates(page) 结果相同；真实匹配器下先并行预取。
            IReadOnlyList<FrameRoute<ChaosModePage>> observedRoutes =
                _targetMemberArchiveFlow.IsActive
                    ? []
                    : ResolveFrameRoutes(page);
            ObserveSnowWhiteMemoryLifecycle(page, observedRoutes.Count > 0);
            page.Observation = page.Observation with
            {
                RouteIds = observedRoutes.Select(route => route.Id).ToArray()
            };
            ObserveEventOptionPageLifecycle(page);
            RouteObserver?.Invoke(new ChaosRouteTrace(
                page.FrameSequence,
                page.Observation.RouteIds,
                null,
                LastFeaturePrefetch?.FrameSequence == page.FrameSequence ? LastFeaturePrefetch : null));
            var observedRoute = observedRoutes.FirstOrDefault();
            var observedActionKey = observedRoute is null
                ? null
                : ResolveActionBoundaryKey(observedRoute.Id, page);
            var observationDecision = _actionArbiter.ObservePage(
                page.Observation,
                observedActionKey,
                GetActionRecoveryWaitFrames(page));
            if (observationDecision.Kind == ActionDecisionKind.SuppressDuplicate)
            {
                context.LogDebug(
                    $"继续处理帧 #{page.FrameSequence}；页面观察未释放动作权，由消费者决定等待或重试。");
            }

            var handlersStarted = Stopwatch.GetTimestamp();
            var handled = false;
            if (_targetMemberArchiveFlow.IsActive)
            {
                handled = await TryHandlePriorityOverlayAsync(page, cancellationToken).ConfigureAwait(false);
                if (!handled)
                {
                    handled = await HandleTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                handled = await HandlePageAsync(page, cancellationToken).ConfigureAwait(false);
            }

            if (handled == false)
            {
                AdvanceLastSequence(page.FrameSequence);
                _lastUnhandledPageSignature = string.Empty;
                _lastUnhandledPageLogAt = DateTimeOffset.MinValue;
            }

            var handlersMs = Stopwatch.GetElapsedTime(handlersStarted).TotalMilliseconds;
            var totalMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
            if (!handled)
            {
                ReportUnhandledPage(context, recognized);
            }

            ReportSlowFrame(
                context,
                frameWaitMs,
                ocrMs,
                handlersMs,
                0,
                0,
                0,
                0,
                totalMs);
            return handled;
        }
    }

    private void EnsureRuntimeFeatureTemplates(TaskContext context)
    {
        if (_runtimeFeatureTemplatesInitialized)
        {
            return;
        }

        _runtimeFeatureTemplatesInitialized = true;
        var store = context.RuntimeFeatureTemplates;
        if (store is null || context.FeatureMatcher is not IRuntimeFeatureMatcher matcher)
        {
            return;
        }

        var targetName = context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
        if (targetName.Length == 0)
        {
            return;
        }

        var loaded = 0;
        var avatarVariants = 0;
        foreach (var runtimeFeature in TargetMemberAvatarCatalog.Features)
        {
            var templates = store.Load(runtimeFeature.Name);
            if (runtimeFeature.Name == TargetMemberAvatarCatalog.BaseFeatureName)
            {
                avatarVariants = templates.Count;
            }

            foreach (var template in templates)
            {
                matcher.RegisterRuntimeTemplate(runtimeFeature.Name, template);
                loaded++;
            }
        }

        if (loaded == 0)
        {
            return;
        }

        if (avatarVariants > 0)
        {
            _state.SaveTargetMember = true;
            context.LogInfo(
                $"已从任务方案加载主战员「{targetName}」的头像变体 {avatarVariants} 个（模板 {loaded} 项），本轮跳过主界面头像确认。",
                "activity");
            return;
        }

        context.LogInfo(
            $"已从任务方案加载主战员「{targetName}」的头像候选（{loaded} 项），缺少基础头像，仍需进入主界面确认。",
            "activity");
    }

    private void ReportUnhandledPage(TaskContext context, OcrFrameResult recognized)
    {
        var signature = string.Join(
            " | ",
            recognized.Lines
                .Select(line => line.Text.Trim())
                .Where(text => text.Length > 0)
                .Take(30));
        if (signature.Length > 800)
        {
            signature = signature[..800];
        }

        if (!string.Equals(
                signature,
                _lastUnhandledPageSignature,
                StringComparison.Ordinal))
        {
            _lastUnhandledPageSignature = signature;
        }

        var now = DateTimeOffset.Now;
        if (_lastUnhandledPageLogAt != DateTimeOffset.MinValue
            && now - _lastUnhandledPageLogAt < TimeSpan.FromSeconds(15))
        {
            return;
        }

        _lastUnhandledPageLogAt = now;
        context.LogInfo(
            string.IsNullOrWhiteSpace(signature)
                ? "未识别页面，没有匹配处理器，且 OCR 为空。"
                : $"未识别页面，没有匹配处理器。OCR={signature}",
            "warning");
    }
    private void ReportSlowFrame(
        TaskContext context,
        double frameWaitMs,
        double ocrMs,
        double handlersMs,
        double routeMs,
        double sampleCreateMs,
        double archiveMs,
        double publishMs,
        double totalMs)
    {
        if (frameWaitMs < 250
            && ocrMs < 300
            && handlersMs < 300
            && routeMs < 300
            && sampleCreateMs < 100
            && archiveMs < 100
            && totalMs < 800)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (now - _lastPerformanceLogAt < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastPerformanceLogAt = now;
        context.LogInfo($"[performance] wait={frameWaitMs:0}ms ocr={ocrMs:0}ms route={routeMs:0}ms sample={sampleCreateMs:0}ms archive={archiveMs:0}ms publish={publishMs:0}ms total={totalMs:0}ms", "performance");
    }

    private static async ValueTask CaptureDecisionSnapshotAsync(
        ChaosModePage page,
        string reasonId,
        string? candidateActionLabel = null,
        double? candidateX = null,
        double? candidateY = null,
        CancellationToken cancellationToken = default,
        string candidateActionSource = "任务当前候选操作",
        string? contextLogs = null,
        bool force = false)
    {
        var sink = page.Context.DecisionSnapshots;
        if (sink is null || (!sink.IsEnabled && !force))
        {
            return;
        }

        var definition = DecisionSnapshotCatalog.Resolve(reasonId);
        IReadOnlyList<DecisionCandidateAction> candidateActions =
            candidateActionLabel is null
                ? []
                :
                [
                    new DecisionCandidateAction(
                        candidateActionLabel,
                        candidateX,
                        candidateY,
                        candidateActionSource)
                ];
        var request = definition.CreateRequest(
            page.Context.SessionId,
            page.FrameSequence,
            DateTimeOffset.Now,
            candidateActions,
            contextLogs ?? string.Empty);

        try
        {
            var directory = await sink.CaptureAsync(
                    request,
                    page.Frame,
                    page.Recognized,
                    force: force,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (directory is not null)
            {
                page.Context.LogInfo(
                    $"开发标注样本已保存：{definition.PageLabel} → {directory}",
                    "developer");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            page.Context.LogInfo(
                $"开发标注样本保存失败：{definition.PageLabel} · {exception.Message}",
                "warning");
        }
    }

    // Python handle_close_page (utils.py:2010)：出现"点击屏幕"提示时点掉。
    private static async ValueTask<bool> HandleClosePageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindTextAnywhere(page, GameText(page, "点击屏幕"))
                   ?? FindTextAnywhere(page, GameText(page, "点击空白"));
        if (line is null)
        {
            return false;
        }

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.CenterSkipReasonId,
                "点击提示文字",
                (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
                (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height,
                cancellationToken)
            .ConfigureAwait(false);

        if (!TryBeginOneShotClick(page, "close-page"))
        {
            return true;
        }

        // 实机 2026-12-29：「点击屏幕可关闭」页的奖励特效让点击前校验拦了 22 次，8 秒内同一点击全部成功（都是动画）。
        await ClickTextAsync(page, line, "点击屏幕事件", cancellationToken, animatedPage: true)
            .ConfigureAwait(false);
        return true;
    }

    private static async ValueTask<bool> HandleValidationCardPromptAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var prompt = page.Recognized.Lines.FirstOrDefault(line =>
            line.Text.Contains("不使用战利品验证卡", StringComparison.Ordinal)
            || line.Text.Contains("不使用戰利品驗證卡", StringComparison.Ordinal));
        if (prompt is null)
        {
            return false;
        }

        var confirm = FindText(
            page,
            new RelativeRegion(0.200, 0.500, 0.800, 0.780),
            GameText(page, "确认"));
        if (confirm is null)
        {
            return false;
        }
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.ValidationCardPromptReasonId,
                "点击弹窗确认",
                (confirm.Region.X + (confirm.Region.Width / 2d)) / page.Frame.Width,
                (confirm.Region.Y + (confirm.Region.Height / 2d)) / page.Frame.Height,
                cancellationToken)
            .ConfigureAwait(false);

        if (!page.State.ValidationCardPromptDontShowClicked)
        {
            var checkbox = FindText(
                page,
                new RelativeRegion(0.250, 0.450, 0.750, 0.620),
                GameText(page, "下次登录前不再显示"));
            if (checkbox is not null)
            {
                var checkboxX = (checkbox.Region.X - Math.Max(8, checkbox.Region.Height * 0.5))
                                / page.Frame.Width;
                var checkboxY = (checkbox.Region.Y + (checkbox.Region.Height / 2d))
                                / page.Frame.Height;
                await ClickPointAsync(
                        page,
                        new RelativePoint(checkboxX, checkboxY),
                        "战利品验证卡弹窗：勾选下次不再显示",
                        cancellationToken)
                    .ConfigureAwait(false);
                page.State.ValidationCardPromptDontShowClicked = true;
            }
        }

        await ClickTextAsync(
                page,
                confirm,
                "战利品验证卡弹窗：确认继续",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.ValidationCardPromptConfirmedAt = DateTimeOffset.UtcNow;
        return true;
    }
    private static async ValueTask<bool> HandleSharedConfirmationAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var confirmation = FindCenterConfirmation(page);
        if (confirmation is null)
        {
            return false;
        }

        var observation = page.Observation;
        var decision = page.ActionArbiter.ObserveConfirmation(observation);
        if (decision.Kind == ActionDecisionKind.ExecuteConfirm
            && decision.Command is not null)
        {
            LogConfirmationDialogText(page, decision.Command.Target);
            await ExecuteInputCommandAsync(page, decision.Command, cancellationToken)
                .ConfigureAwait(false);
            if (page.State.AwaitingRestConfirmation)
            {
                // Keep the rest intent alive through the transition. If the page remains
                // unchanged after the timeout, HandleRestAsync may safely retry the action.
                page.State.RestConfirmationStartedAt = DateTimeOffset.Now;
            }

            return true;
        }

        if (decision.Kind is ActionDecisionKind.SuppressDuplicate or ActionDecisionKind.Wait)
        {
            page.Context.LogInfo(decision.Reason, "activity");
            return true;
        }

        return false;
    }
    /// <summary>
    /// Log the text row band around the confirmed button. Without it the log only says
    /// "中心确认弹窗，点击 (x, y)" and there is no way to tell which dialog was accepted
    /// (a shop refresh, a rest, or a training confirmation all look identical).
    /// </summary>
    private static void LogConfirmationDialogText(ChaosModePage page, RelativePoint confirmPoint)
    {
        var frameAgeMs = (DateTimeOffset.Now - page.Observation.CapturedAt).TotalMilliseconds;
        var band = page.Recognized.Lines
            .Where(line =>
            {
                var centerY = (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
                return Math.Abs(centerY - confirmPoint.Y) <= 0.30;
            })
            .OrderBy(line => line.Region.Y)
            .ThenBy(line => line.Region.X)
            .Select(line => line.Text);

        page.Context.LogInfo(
            $"[confirm] 弹窗文本={string.Join(" | ", band)}，点击=({confirmPoint.X:0.000},{confirmPoint.Y:0.000})，帧龄={frameAgeMs:0}ms",
            "analysis");
    }

    private static CenterConfirmation? FindCenterConfirmation(ChaosModePage page)
    {
        var region = CenterConfirmationProbeRegion;
        var line = FindText(page, region, GameText(page, "确认"));
        if (line is null)
        {
            return null;
        }

        var cancel = FindText(page, region, GameText(page, "取消"));
        if (cancel is null)
        {
            // A translucent modal can overlay page text on the same row, which makes the
            // OCR box merger fuse "取消" into the text behind it (observed on the shop
            // refresh dialog). Fall back to the modal title shape instead of failing closed.
            if (!LooksLikeModalConfirmTitle(
                    page.Recognized.Lines,
                    line,
                    page.Frame.Width,
                    page.Frame.Height))
            {
                page.Context.LogDebug("检测到孤立的“确认”文字但没有同一行的“取消”按钮，不按中心确认弹窗处理。");
                return null;
            }

            page.Context.LogDebug("[center-confirm] 未找到取消按钮，按居中提问标题判定为模态确认弹窗。");
        }
        else
        {
            var confirmY = (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
            var cancelY = (cancel.Region.Y + (cancel.Region.Height / 2d)) / page.Frame.Height;
            if (Math.Abs(confirmY - cancelY) > 0.08)
            {
                page.Context.LogDebug("“确认”和“取消”不在同一按钮行，不按中心确认弹窗处理。");
                return null;
            }
        }

        if (!IsButtonActive(page.Frame, line))
        {
            page.Context.LogInfo("页面中央确认按钮未激活，跳过点击。", "activity");
            return null;
        }

        var point = new RelativePoint(
            (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
            (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height).Clamp();
        return new CenterConfirmation(point);
    }

    /// <summary>
    /// Fallback recognition for confirmation modals whose cancel label is missing from
    /// OCR: a centered question title directly above a confirm button inside the modal
    /// band. Deliberately conservative — the confirm must sit in the modal area rather
    /// than the footer, and the title must not overlap it.
    /// </summary>
    internal static bool LooksLikeModalConfirmTitle(
        IReadOnlyList<OcrTextLine> lines,
        OcrTextLine confirmLine,
        int frameWidth,
        int frameHeight)
    {
        if (lines.Count == 0 || frameWidth <= 0 || frameHeight <= 0)
        {
            return false;
        }

        if (confirmLine.Region.Width <= 0 || confirmLine.Region.Height <= 0)
        {
            return false;
        }

        var confirmCenterY = (confirmLine.Region.Y + (confirmLine.Region.Height / 2d)) / frameHeight;
        if (confirmCenterY is < 0.35 or > 0.90)
        {
            // Footer confirmations belong to the normal page flow, not to a modal.
            return false;
        }

        var confirmTop = confirmLine.Region.Y;
        foreach (var candidate in lines)
        {
            if (ReferenceEquals(candidate, confirmLine))
            {
                continue;
            }

            var text = candidate.Text.Trim();
            if (text.Length < 4)
            {
                continue;
            }

            var isQuestion = text.EndsWith('？')
                             || text.EndsWith('?')
                             || text.Contains("是否", StringComparison.Ordinal);
            if (!isQuestion)
            {
                continue;
            }

            // Never auto-confirm a modal that offers to abandon the run. Without the
            // cancel label we cannot tell which button is which, so failing closed is
            // the only safe choice.
            if (ContainsAnyDestructiveVerb(text))
            {
                continue;
            }

            if (candidate.Region.Width < frameWidth * 0.05)
            {
                continue;
            }

            var centerX = (candidate.Region.X + (candidate.Region.Width / 2d)) / frameWidth;
            if (centerX is < 0.25 or > 0.75)
            {
                continue;
            }

            var centerY = (candidate.Region.Y + (candidate.Region.Height / 2d)) / frameHeight;
            if (centerY >= confirmCenterY)
            {
                continue;
            }

            if (confirmCenterY - centerY > 0.45)
            {
                continue;
            }

            if (candidate.Region.Y + candidate.Region.Height > confirmTop)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool ContainsAnyDestructiveVerb(string text)
        => text.Contains("离开", StringComparison.Ordinal)
           || text.Contains("離開", StringComparison.Ordinal)
           || text.Contains("放弃", StringComparison.Ordinal)
           || text.Contains("放棄", StringComparison.Ordinal)
           || text.Contains("退出", StringComparison.Ordinal)
           || text.Contains("删除", StringComparison.Ordinal)
           || text.Contains("刪除", StringComparison.Ordinal);

    // Python handle_confirm (utils.py:3319)：通用"确认"按钮，灰色禁用时不点。
    private static async ValueTask<bool> HandleConfirmAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindFooterConfirmBox(page);
        if (line is null)
        {
            return false;
        }

        if (!IsButtonActive(page.Frame, line))
        {
            page.Context.LogInfo("确认按钮未激活，跳过点击。", "activity");
            return false;
        }

        await ClickFooterConfirmAsync(page, line, "检测到确认按钮", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static OcrTextLine? FindActiveFooterConfirmBox(ChaosModePage page)
    {
        var line = FindFooterConfirmBox(page);
        return line is not null && IsButtonActive(page.Frame, line) ? line : null;
    }

    private static async ValueTask ClickFooterConfirmAsync(
        ChaosModePage page,
        OcrTextLine line,
        string message,
        CancellationToken cancellationToken,
        TimeSpan? maximumFrameAge = null)
    {
        var ocrCenter = new RelativePoint(
            (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
            (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height).Clamp();
        // The footer confirm sits in the same corner as the next page's 跳过 button in several
        // flows. Once a confirm is sent from a page, do not send another one from the very same
        // page within the cooldown: the game may still be switching, and the second click
        // would land on the next screen's 跳过 (lost the copy reward four times this way).
        var fingerprint = page.Observation.Fingerprint.Value;
        if (page.State.FooterConfirmClickedAt != default
            && string.Equals(page.State.FooterConfirmFingerprint, fingerprint, StringComparison.Ordinal)
            && DateTimeOffset.Now - page.State.FooterConfirmClickedAt < FooterConfirmCooldown)
        {
            page.Context.LogInfo(
                $"[click] confirm-cooldown msg=\"{message}\" 同一页面 {(int)FooterConfirmCooldown.TotalSeconds}s 内只确认一次，等待页面切换。",
                "analysis");
            return;
        }

        page.State.FooterConfirmClickedAt = DateTimeOffset.Now;
        page.State.FooterConfirmFingerprint = fingerprint;
        var clickPoint = ocrCenter.X >= 0.85 && ocrCenter.Y >= 0.90
            ? FooterConfirmButtonHotspot
            : ocrCenter;
        if (clickPoint != ocrCenter)
        {
            page.Context.LogDebug(
                $"确认按钮 OCR 中心=({ocrCenter.X:0.000}, {ocrCenter.Y:0.000})，使用底部确认控件稳定热点 ({clickPoint.X:0.000}, {clickPoint.Y:0.000})。");
        }

        await ClickPointAsync(
                page,
                clickPoint,
                message,
                cancellationToken,
                maximumFrameAge: maximumFrameAge)
            .ConfigureAwait(false);
    }

    // Python handle_leave (utils.py:4286)：右下角"离开"按钮，灰色禁用时不点。
    private static async ValueTask<bool> HandleLeaveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.945, 0.918);
        if (line is null || !MatchesAny(page, line, "离开"))
        {
            return false;
        }

        if (!IsButtonActive(page.Frame, line))
        {
            page.Context.LogInfo("离开按钮未激活，跳过点击。", "activity");
            return false;
        }

        await ClickTextAsync(page, line, "检测到离开按钮", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_next_step (utils.py:4299)：区域(0.833,0.885,0.954,0.957)内
    // 文本与"下一步"编辑距离 <=2 即点击。
    private static async ValueTask<bool> HandleNextStepAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var region = new RelativeRegion(0.833, 0.885, 0.954, 0.957);
        var line = page.Recognized.Lines.FirstOrDefault(
            candidate => region.Contains(candidate, page.Frame.Width, page.Frame.Height)
                         && EditDistanceWithin(candidate.Text, "下一步", 2));
        if (line is null)
        {
            return false;
        }

        await ClickTextAsync(page, line, "检测到下一步按钮", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_settlement (utils.py:2057)：右下角"结算"按钮，点击固定相对坐标。
    private static async ValueTask<bool> HandleSettlementAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.941, 0.917);
        if (line is null || !MatchesAny(page, line, "结算"))
        {
            return false;
        }
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.BattleSettlementReasonId,
                "点击结算",
                0.941,
                0.917,
                cancellationToken)
            .ConfigureAwait(false);

        await ClickPointAsync(
                page,
                new RelativePoint(0.941, 0.917),
                "检测到结算按钮",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.BattleEvent.Complete();
        // 对应 Python：结算页若已标记 reach_final_boss，说明刚通关底，层数 +1 并重置层状态。
        if (page.State.ReachFinalBoss)
        {
            page.State.PassFinalBossCount++;
            page.Context.LogInfo(
                $"检测到boss结算页面且 reach_final_boss=True，通关层数+1 (当前: {page.State.PassFinalBossCount})",
                "activity");
            page.State.ResetLayer();
        }

        return true;
    }

    // Python handle_chaos_reward_settlement (utils_chaos.py:1464)：卡厄思奖励结算页。
    // 由 _finish_only_first_layer 判断是否退出重刷/结束第一层；已逃脱时交给后面的路由。
    // 有意差异（用户 12/28 决定）：⚙「领取奖励(只使用验证卡)」开启时点结算页「获得」的分支随该设置删除，
    // 行为等于 Python 该设置为 False 时（Python 那条「配置为False」日志也一并去掉）。
    private static async ValueTask<bool> HandleChaosRewardSettlementAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var title = FindBoxAtPoint(page, 0.552, 0.067);
        if (title is null || !ContainsAny(page, title, "结算"))
        {
            return false;
        }

        page.Context.LogInfo("检测到卡厄思奖励结算页面", "activity");
        return page.State.IsEscaped
            ? false
            : await TryFinishOnlyFirstLayerAsync(page, cancellationToken).ConfigureAwait(false);
    }

    // Python handle_chaos_reward_claim (utils_chaos.py:971)：卡厄思奖励领取页。
    private static async ValueTask<bool> HandleChaosRewardClaimAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (IsFlashEffectPage(page))
        {
            return false;
        }

        var claim = FindBoxAtPoint(page, 0.568, 0.711);
        if (claim is null || !ContainsAny(page, claim, "获得"))
        {
            return false;
        }

        page.Context.LogInfo("检测到卡厄思模式奖励领取页面", "activity");
        var verify = FindBoxAtPoint(page, 0.959, 0.281);
        var verifyMatch = verify is null
            ? Match.Empty
            : Regex.Match(verify.Text, @"(\d+)/(\d+)", RegexOptions.CultureInvariant);
        if (verifyMatch.Success
            && int.TryParse(verifyMatch.Groups[1].Value, out var currentCards)
            && int.TryParse(verifyMatch.Groups[2].Value, out var maxCards))
        {
            page.Context.LogInfo($"战利品验证卡: {currentCards}/{maxCards}", "activity");
            if (currentCards > 0)
            {
                page.Context.LogInfo($"当前战利品验证卡{currentCards}>0，点击获得", "activity");
                await ClickTextAsync(page, claim, "领取卡厄思战利品", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            page.Context.LogInfo("当前战利品验证卡为0，点击取消", "activity");
        }
        else
        {
            page.Context.LogInfo("未检测到战利品验证卡信息，点击取消", "activity");
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.352, 0.708),
                "取消领取卡厄思战利品",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python _finish_only_first_layer (utils.py:5408)：只打第一层的统一退出判断。
    private static async ValueTask<bool> TryFinishOnlyFirstLayerAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (page.State.PassFinalBossCount < 1)
        {
            return false;
        }

        // Python _finish_only_first_layer (utils.py:6215)：混沌装备不符重开已安排退出（r.chaos-equipment），
        // 第一层结算页面直接点 (0.959, 0.051) 退出。
        if (page.State.ChaosEquipmentEscape.Length > 0)
        {
            page.Context.LogInfo("混沌装备不符重开: 已通关第一层，退出结算页面重开", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.959, 0.051),
                    "混沌装备不符重开：退出结算页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python utils.py:6221（r.first-layer-engraving）：第一层Boss后刻印数量不达标时同样点 (0.959, 0.051) 退出。
        if (FirstLayerEngravingCheckFailed(page))
        {
            page.Context.LogInfo("第一层Boss后刻印数量不达标: 已通关第一层，退出结算页面重开", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.959, 0.051),
                    "第一层Boss后刻印数量不达标：退出结算页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (page.Context.GetTaskConfig("首层刷特定闪光", false)
            && !page.State.GetSpecificFlash)
        {
            page.State.SuccessRounds++;
            page.Context.LogInfo("未刷到指定闪光且已通关第一层，退出重刷", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.959, 0.051),
                    "退出第一层重新刷取特定闪光",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (page.Context.GetTaskConfig("只打第一层", false))
        {
            page.State.SuccessRounds++;
            page.Context.LogInfo(
                $"只打第一层任务已完成，success_rounds + 1 (当前: {page.State.SuccessRounds})，退出结算页面",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.959, 0.051),
                    "退出结算页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        return false;
    }
    // Python handle_continue (utils.py:3293)：通用"继续"按钮。
    private static async ValueTask<bool> HandleContinueAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindText(
            page,
            new RelativeRegion(0.459, 0.858, 0.992, 0.988),
            GameText(page, "继续"));
        if (line is null)
        {
            return false;
        }

        if (page.State.ValidationCardPromptConfirmedAt is { } confirmedAt
            && DateTimeOffset.UtcNow - confirmedAt < TimeSpan.FromSeconds(12))
        {
            page.Context.LogInfo("战利品验证卡已确认，等待页面切换，暂不点击继续。", "activity");
            return false;
        }

        if (!TryBeginOneShotClick(page, "continue"))
        {
            return true;
        }

        // 实机 2026-12-29：被拦 3 次，8 秒内同一点击全部成功（动画）。
        await ClickTextAsync(page, line, "检测到继续按钮", cancellationToken, animatedPage: true)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_enter (utils.py:3467)：通用"进入"按钮。
    private static async ValueTask<bool> HandleEnterAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindText(
            page,
            new RelativeRegion(0.017, 0.771, 0.996, 0.992),
            GameText(page, "进入"));
        if (line is null)
        {
            return false;
        }

        await ClickTextAsync(page, line, "检测到进入按钮", cancellationToken)
            .ConfigureAwait(false);
        // Python handle_enter (utils.py:4049)：点了「进入」就是开新一局，reset_mission_status。
        // 点击被新鲜度检查拦下时没有真的进入，不重置。
        if (!page.State.LastClickBlocked)
        {
            page.State.ResetMission();
        }

        return true;
    }

    // Python handle_skip (utils.py:2072)：右下角"跳过"按钮。
    private static async ValueTask<bool> HandleSkipAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindTextPreferSmallest(
            page,
            new RelativeRegion(0.620, 0.883, 0.990, 0.983),
            GameText(page, "跳过"));
        if (line is null)
        {
            return false;
        }

        await ClickSkipTextAsync(page, line, "检测到跳过按钮", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_convert (utils.py:3347)：通用"转换"按钮；未激活时记录现场，禁止固定坐标兜底。
    private static async ValueTask<bool> HandleConvertAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {

        if (await TryConfirmSelectionAsync(page, "确认已选中的奖励", cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        var line = FindBoxAtPoint(page, 0.945, 0.918);
        if (line is null || !MatchesAny(page, line, "转换"))
        {
            return false;
        }

        if (IsButtonActive(page.Frame, line))
        {
            page.State.ResetRecognitionMiss(ConvertInactiveActionKey);
            await ClickTextAsync(page, line, "检测到转换按钮", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        await HandleRecognitionFailureAsync(
                page,
                ConvertInactiveActionKey,
                "转换按钮仍不可用",
                new RelativePoint(0.776, 0.926),
                cancellationToken)
            .ConfigureAwait(false);
        return false;
    }

    // Python handle_close_button (utils.py:5489)：通用"关闭"按钮。
    private static async ValueTask<bool> HandleCloseButtonAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        // 卡牌详情浮层（长按卡牌打开）：标题「查看详情」+ 底部橙色「关闭」。OCR 读到的关闭
        // 位置偶尔偏下，点不中，所以直接按底部固定位置点，避免浮层挡住后续流程。
        if (page.Recognized.Lines.Any(text =>
                text.Text.Contains("查看详情", StringComparison.Ordinal)
                || text.Text.Contains("查看詳情", StringComparison.Ordinal)))
        {
            if (!TryBeginOneShotClick(page, "card-detail-close"))
            {
                return true;
            }

            page.Context.LogInfo("检测到卡牌详情浮层，点击底部关闭。", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.508, 0.905),
                    "关闭卡牌详情",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var line = FindBoxAtPoint(page, 0.512, 0.929);
        if (line is null || !MatchesAny(page, line, "关闭"))
        {
            return false;
        }

        if (!TryBeginOneShotClick(page, "close-button"))
        {
            return true;
        }

        await ClickTextAsync(page, line, "检测到关闭按钮", cancellationToken).ConfigureAwait(false);
        return true;
    }

    // Python handle_flash (utils.py:3411)：通用"闪光"按钮。
    // 注意：Python 原版用子串包含（'闪光' in name），会把"重新闪光""赋予闪光"
    // 一起吃掉，导致 handle_reflash/handle_grant_flash 不可达。这里改为精确匹配，
    // 让这三个按钮各走各的分支（"闪光"本身不受影响）。
    private static ValueTask<bool> HandleFlashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page, 0.945, 0.918, "闪光", "闪光", substringMatch: false, cancellationToken,
            snapshotReasonId: DecisionSnapshotCatalog.FlashReasonId);

    // Python handle_reflash (utils.py:3425)：通用"重新闪光"按钮，点击后等待 2 秒。
    private static ValueTask<bool> HandleReflashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page,
            0.945,
            0.918,
            "重新闪光",
            "重新闪光",
            substringMatch: true,
            cancellationToken,
            snapshotReasonId: DecisionSnapshotCatalog.ReflashReasonId);

    // Python handle_grant_flash (utils.py:3439)：通用"赋予闪光"按钮。
    private static ValueTask<bool> HandleGrantFlashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page, 0.945, 0.918, "赋予闪光", "赋予闪光", substringMatch: false, cancellationToken,
            snapshotReasonId: DecisionSnapshotCatalog.GrantFlashReasonId);

    // Python handle_copy (utils.py:3453)：通用"复制"按钮。
    private static ValueTask<bool> HandleCopyAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page, 0.945, 0.918, "复制", "复制", substringMatch: false, cancellationToken);

    // Python handle_craft (utils.py:4314)：通用"合成"按钮。
    private static ValueTask<bool> HandleCraftAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page, 0.938, 0.903, "合成", "合成", substringMatch: false, cancellationToken);

    // Python handle_select (utils.py:4328)：通用"选择"按钮。
    private static ValueTask<bool> HandleSelectAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page, 0.945, 0.918, "选择", "选择", substringMatch: false, cancellationToken);

    // Python handle_equipment_recast (utils.py:3494)：装备重铸页面，点固定位置跳过。
    private static async ValueTask<bool> HandleEquipmentRecastAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.501, 0.128);
        if (line is null || !ContainsAny(page, line, "装备重铸"))
        {
            return false;
        }

        await ClickSkipPointAsync(
                page,
                new RelativePoint(0.749, 0.932),
                "检测到装备重铸页面，点击跳过",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_minimizemap (utils.py:5729)：检测到小地图按钮时点击关闭。
    private static async ValueTask<bool> HandleMinimizemapAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var feature = FindFeatureOne(page, "minimizemap");
        if (feature is null)
        {
            return false;
        }

        var point = new RelativePoint(
            feature.CenterX(page.Frame.Width),
            feature.CenterY(page.Frame.Height));
        await ClickPointAsync(
                page,
                point,
                "检测到地图页面，点击关闭小地图",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_battle_crash (utils.py:1999)：战斗信息错乱或通讯不稳时点击屏幕中央。
    private static async ValueTask<bool> HandleBattleCrashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var matched = page.Recognized.Lines.Any(line =>
            line.Text.Contains("出现错乱", StringComparison.Ordinal)
            || line.Text.Contains("点击重试", StringComparison.Ordinal)
            || Regex.IsMatch(
                line.Text,
                "通讯不稳定.*重新尝试",
                RegexOptions.CultureInvariant));
        if (!matched)
        {
            return false;
        }
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.CenterSkipReasonId,
                "点击画面中心恢复",
                0.5,
                0.5,
                cancellationToken)
            .ConfigureAwait(false);

        await ClickPointAsync(
                page,
                new RelativePoint(0.5, 0.5),
                "战斗信息出现错乱，点击恢复",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }
    // Python handle_weakness_info (utils.py:5720)：怪物弱点信息页，点固定位置关闭。
    private static async ValueTask<bool> HandleWeaknessInfoAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.387, 0.107);
        if (line is null || !ContainsAny(page, line, "弱点"))
        {
            return false;
        }

        if (!TryBeginOneShotClick(page, "weakness-info"))
        {
            return true;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.502, 0.092),
                "检测到怪物信息页面，点击关闭",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_obtain_reward (utils.py:4275)：获得奖励页面，点击领取。
    private static async ValueTask<bool> HandleObtainRewardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.924, 0.922);
        // Exact matching is fine here: CleanMatch tolerates a counted badge merged into the
        // label ("获得3"), so the claim button is recognised without loosening the predicate.
        if (line is null || !MatchesAny(page, line, "获得"))
        {
            return false;
        }

        // 批次 W2（实机 2026-12-28 23:54）：帧总线对 obtain-reward 只等 2 帧就 repair 重点，
        // 同页防重点的窗口跟着缩到 3 帧，否则画面文字没变时 repair 那一帧仍会被挡下。
        if (!TryBeginOneShotClick(page, "obtain-reward", ObtainRewardRepairAfterSuppressedFrames + 1))
        {
            return true;
        }

        ArmLootRouteGroup(page);
        await ClickTextAsync(page, line, "检测到获得奖励页面，点击领取", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Boss equipment rewards are claimed before equipment choice and member allocation.
    private static async ValueTask<bool> HandleBossEquipmentRewardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var claimBox = FindText(
            page,
            new RelativeRegion(0.850, 0.865, 0.995, 0.975),
            GameText(page, "\u83B7\u5F97"));
        if (claimBox is null)
        {
            return false;
        }

        page.Context.LogInfo(
            "\u68C0\u6D4B\u5230 Boss \u88C5\u5907\u5956\u52B1\uFF0C\u5148\u9886\u53D6\u88C5\u5907\uFF0C\u968F\u540E\u8FDB\u5165\u4E8C\u9009\u4E00\u548C\u4E3B\u6218\u5458\u5206\u914D\u3002",
            "activity");
        // 战利品列表的内容决定接下来会出现哪些页面（闪光 / 装备 / 复制），先登记约束。
        ArmLootRouteGroup(page);
        await ClickTextAsync(
                page,
                claimBox,
                "\u9886\u53D6 Boss \u88C5\u5907\u5956\u52B1",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.BossEquipmentRewardAwaitingAllocation = true;
        return true;
    }
    // Python handle_go_to_chaos_core (utils_chaos.py)：前往卡厄思核心按钮。
    private static ValueTask<bool> HandleGoToChaosCoreAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => TryActiveButtonAsync(
            page, 0.945, 0.918, "前往卡厄思核心", "前往卡厄思核心", substringMatch: false, cancellationToken);

    // Python handle_zero_system_home (utils_chaos.py:446)：零式系统首页，点击"法典"。
    private static async ValueTask<bool> HandleZeroSystemHomeAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var title = FindBoxAtPoint(page, 0.120, 0.046);
        var codex = FindBoxAtPoint(page, 0.812, 0.469);
        if (title is null
            || !ContainsAny(page, title, "零式系统")
            || codex is null
            || !MatchesAny(page, codex, "法典"))
        {
            return false;
        }

        await ClickTextAsync(
                page,
                codex,
                "检测到零式系统首页，点击法典",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_codex_search (utils_chaos.py:458)：法典搜索页，点击搜索新坐标。
    private static async ValueTask<bool> HandleCodexSearchAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var title = FindBoxAtPoint(page, 0.5, 0.438);
        if (title is null || !MatchesAny(page, title, "法典"))
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.5, 0.760),
                "检测到法典搜索页面，点击搜索新坐标",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_expedition_unlock (utils_chaos.py:889)：解锁探险记录页面。
    private static async ValueTask<bool> HandleExpeditionUnlockAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.5, 0.151);
        if (line is null || !ContainsAny(page, line, "解锁的探险记录"))
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.5, 0.95),
                "检测到解锁探险记录页面，点击页面",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_memory_elimination (utils_chaos.py:469)：记忆消除页面。
    private static async ValueTask<bool> HandleMemoryEliminationAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.589, 0.703);
        if (line is null || !ContainsAny(page, line, "记忆消除"))
        {
            return false;
        }

        await ClickTextAsync(
                page,
                line,
                "检测到记忆消除页面，点击记忆消除",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_chaos_craft (utils_chaos.py:480)：卡厄思合成页面。
    private static async ValueTask<bool> HandleChaosCraftAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.774, 0.925);
        if (line is not null && ContainsAny(page, line, "卡厄思合成"))
        {
            await ClickTextAsync(
                    page,
                    line,
                    "检测到卡厄思合成页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        line = FindBoxAtPoint(page, 0.563, 0.922);
        if (line is not null && ContainsAny(page, line, "免费合成"))
        {
            await ClickTextAsync(
                    page,
                    line,
                    "检测到卡厄思合成页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        return false;
    }

    // Python handle_conquer_difficulty (utils_chaos.py:497)：征服新难度页面。
    private static async ValueTask<bool> HandleConquerDifficultyAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.502, 0.572);
        if (line is null || !ContainsAny(page, line, "征服新难度"))
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.502, 0.943),
                "检测到征服新难度页面，点击关闭",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_treating (utils_chaos.py:938)：治疗进行中页面。
    private static async ValueTask<bool> HandleTreatingAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindTextAnywhere(page, GameText(page, "选择哪种方法进行治疗"));
        if (line is null)
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.765, 0.500),
                "检测到治疗进行中",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_treat_approve (utils_chaos.py:947)：治疗完成页面，点击批准。
    private static async ValueTask<bool> HandleTreatApproveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindTextAnywhere(page, GameText(page, "点击批准"));
        if (line is null)
        {
            return false;
        }

        if (!TryBeginOneShotClick(page, "treat-approve"))
        {
            return true;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.768, 0.810),
                "检测到治疗完成，点击批准",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_held_cards_page (utils.py:5711)：持有卡牌页面，点击关闭。
    private static async ValueTask<bool> HandleHeldCardsPageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.500, 0.056);
        if (line is null || !MatchesAny(page, line, "持有卡牌"))
        {
            return false;
        }

        if (!TryBeginOneShotClick(page, "held-cards"))
        {
            return true;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.966, 0.053),
                "检测到持有卡牌页面，点击关闭",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_stage_end_data_details (utils_chaos.py:868)：关卡结束数据详情页。
    private static async ValueTask<bool> HandleStageEndDataDetailsAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var region = new RelativeRegion(0.111, 0.103, 0.338, 0.243);
        var text = RegionText(page, region);
        if (!GameText(page, "存储数据").Any(expected => text.Contains(expected, StringComparison.Ordinal)))
        {
            return false;
        }

        if (!TryBeginOneShotClick(page, "stage-end-details"))
        {
            return true;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.883, 0.156),
                "检测到关卡结束数据详情页面，点击关闭",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }
    // 逃脱页面必须由命令总线明确下发逃脱指令；没有指令时只退出页面，不结束本局。
    private static async ValueTask<bool> HandleEscapeAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.952, 0.928);
        if (line is null
            || (!ContainsAny(page, line, "逃脱") && !ContainsAny(page, line, "脱逃")))
        {
            return false;
        }

        if (!page.Commands.TryConsumeEscape(out var command))
        {
            var cancel = FindTextAnywhere(page, GameText(page, "取消"));
            if (cancel is null)
            {
                return false;
            }

            await ClickTextAsync(
                    page,
                    cancel,
                    "未收到逃脱指令，取消逃脱并返回",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        await ClickTextAsync(
                page,
                line,
                $"收到逃脱指令（{command!.Reason}），点击逃脱",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.IsEscaped = true;
        return true;
    }
    // Python handle_refine_equipment_credit (utils.py:2020)：提炼装备信用点页面。
    private static async ValueTask<bool> HandleRefineEquipmentCreditAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.598, 0.635);
        if (line is null || !ContainsAny(page, line, "以信用点接收"))
        {
            return false;
        }

        await ClickTextAsync(
                page,
                line,
                "检测到提炼装备信用点页面，点击以信用点接收",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_convert_card (utils.py:3271)：转换卡牌页面，依次点两处跳过。
    private static async ValueTask<bool> HandleConvertCardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {

        if (await TryConfirmSelectionAsync(page, "确认已选中的奖励", cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        var line = FindBoxAtPoint(page, 0.226, 0.046);
        if (line is null || !ContainsAny(page, line, "转换的卡牌"))
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.776, 0.926),
                "检测到卡牌转换选择，点击跳过（第一步）",
                cancellationToken)
            .ConfigureAwait(false);
        await ClickPointAsync(
                page,
                new RelativePoint(0.661, 0.632),
                "检测到卡牌转换选择，点击跳过（第二步）",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python handle_negotiation (utils.py:3283)：谈判失败页，点下一步跳过。
    // 注：Python 写的是 `title.name in "失败"`（方向写反的笔误），此处按本意用"包含失败"实现。
    private static async ValueTask<bool> HandleNegotiationAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {

        if (await TryConfirmSelectionAsync(page, "确认已选中的奖励", cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        var title = FindBoxAtPoint(page, 0.498, 0.683);
        if (title is null || !MatchesAny(page, title, "失败"))
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.665, 0.899),
                "检测到掷骰子失败，跳过掷骰子",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }
    // Python handle_expedition_result (utils.py:5327)：探险结果页面，结算本局并重置单局状态。
    // 注意 Python 末尾是 return False —— 它不算"已处理"，外层会继续跑后续处理器。
    private static async ValueTask<bool> HandleExpeditionResultAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsExpeditionResultPage(page))
        {
            return false;
        }
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.ExpeditionResultReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        page.Context.LogInfo("检测到探险结果页面", "activity");

        var complete = FindBoxAtPoint(page, 0.928, 0.122);
        var failed = FindBoxAtPoint(page, 0.296, 0.719);
        var state = page.State;
        var onlyFirstLayer = page.Context.GetTaskConfig("只打第一层", false);

        // 实机 2026-12-29 22:38：同一张结果页在 repair 后又被处理一次，计成 2/2（3 局显示 4/4）。
        // 一局要十几分钟，60 秒内再次看到结果页只可能是同一张，不重复计数。
        var now = ResolveOperationTimestamp(page);
        if (state.ExpeditionResultCountedAt is { } countedAt
            && now - countedAt >= TimeSpan.Zero
            && now - countedAt < ExpeditionResultRecountWindow)
        {
            page.Context.LogDebug("同一张探险结果页已经结算过，不重复计数。");
            return false;
        }

        state.ExpeditionResultCountedAt = now;
        state.TotalRounds++;

        if (complete is not null && ContainsAny(page, complete, "完成"))
        {
            state.SuccessRounds++;
            page.Context.LogInfo("出击模式探险结果: 成功", "activity");
        }
        else if (complete is not null && ContainsAny(page, complete, "失败"))
        {
            if (!onlyFirstLayer)
            {
                page.Context.LogInfo("出击模式探险结果: 失败", "activity");
            }
            else if (state.PassFinalBossCount == 0)
            {
                page.Context.LogInfo("出击模式探险结果: 失败", "activity");
            }
        }
        else if (complete is null && failed is null)
        {
            if (onlyFirstLayer && state.PassFinalBossCount >= 1)
            {
                page.Context.LogInfo("卡厄思模式探险结果: 成功", "activity");
            }
            else if (!onlyFirstLayer && !state.IsEscaped)
            {
                state.SuccessRounds++;
                page.Context.LogInfo("卡厄思模式探险结果: 成功", "activity");
            }
            else
            {
                page.Context.LogInfo("卡厄思模式探险结果: 失败", "activity");
            }
        }
        else
        {
            page.Context.LogInfo("卡厄思模式探险结果: 失败", "activity");
        }

        page.Context.LogInfo(
            $"探险完成，成功次数/总次数={state.SuccessRounds}/{state.TotalRounds}",
            "activity");

        // 刻印日志：现行 Python handle_expedition_result (utils.py:6138-6178) 不调用 engraving_log，
        // ok_tasks 和工程里也没有 engraving_log 模块（批次 B2b 核对），这里没有要迁移的调用。
        state.ResetMission();
        page.ActionArbiter.MarkPageActionSent("expedition-result", page.Observation);
        return false;
    }

    private static bool IsExpeditionResultPage(ChaosModePage page)
    {
        var title = FindBoxAtPoint(page, 0.625, 0.122);
        return title is not null && ContainsAny(page, title, "探险结果");
    }

    // Python handle_mental_breakdown (utils_chaos.py:902)：精神崩溃页面，按配置决定是否去治疗。
    private static async ValueTask<bool> HandleMentalBreakdownAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.496, 0.186);
        if (line is null || !ContainsAny(page, line, "精神崩溃发生"))
        {
            return false;
        }

        // 配置"治疗崩溃"默认 True；为 False 时不处理，交给后续处理器。
        if (!page.Context.GetTaskConfig("治疗崩溃", true))
        {
            return false;
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.706, 0.915),
                "检测到精神崩溃发生，去创伤中心治疗",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }
    private static async ValueTask ClickTextAsync(
        ChaosModePage page,
        OcrTextLine line,
        string message,
        CancellationToken cancellationToken,
        bool animatedPage = false)
    {
        var point = new RelativePoint(
            (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
            (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height).Clamp();
        await ClickPointAsync(page, point, message, cancellationToken, animatedPage: animatedPage)
            .ConfigureAwait(false);
    }

    private static async ValueTask ExecuteInputCommandAsync(
        ChaosModePage page,
        InputCommand command,
        CancellationToken cancellationToken)
    {
        if (command.Kind == InputCommandKind.ConfirmCenterDialog)
        {
            var meditationFrame = page.State.AwaitingMeditationConfirmFrameSequence;
            if (meditationFrame > 0 && page.FrameSequence - meditationFrame <= 4)
            {
                // The 冥想 dialog was accepted: the meditation is paid for and done. Leaving the
                // pending flags set made every later rest screen meditate again.
                page.State.AwaitingMeditationConfirmFrameSequence = 0;
                var cleared = page.State.MeditationCards.Keys.ToArray();
                foreach (var name in cleared)
                {
                    page.State.MeditationCards[name] = false;
                }

                page.Context.LogInfo(
                    $"冥想已确认，清除待冥想状态（{string.Join("、", cleared)}），本次节点不再冥想。",
                    "activity");
            }

            await CaptureDecisionSnapshotAsync(
                    page,
                    DecisionSnapshotCatalog.CenterConfirmReasonId,
                    "点击中心确认",
                    command.Target.X,
                    command.Target.Y,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await ClickPointAsync(
                page,
                command.Target,
                command.Purpose,
                cancellationToken)
            .ConfigureAwait(false);
        page.ActionArbiter.MarkCommandSent(command);
    }

    private static async ValueTask ClickSkipTextAsync(
        ChaosModePage page,
        OcrTextLine line,
        string message,
        CancellationToken cancellationToken)
    {
        var point = new RelativePoint(
            (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
            (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height).Clamp();
        await ClickSkipPointAsync(page, point, message, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask ClickSkipPointAsync(
        ChaosModePage page,
        RelativePoint point,
        string message,
        CancellationToken cancellationToken)
    {
        var observation = page.Observation;
        var intent = new SkipCurrentContentIntent(
            IntentId.New(),
            CooldownKeys.SkipCurrentContent,
            page.FrameSequence,
            observation.Fingerprint,
            message);
        var decision = page.ActionArbiter.SubmitSkip(intent, observation, point);
        if (decision.Kind != ActionDecisionKind.ExecuteSkip || decision.Command is null)
        {
            page.Context.LogInfo(decision.Reason, "activity");
            return;
        }

        page.ExpectCenterConfirmationAfterAction(message);
        await ClickPointAsync(page, decision.Command.Target, message, cancellationToken)
            .ConfigureAwait(false);
        page.ActionArbiter.MarkCommandSent(decision.Command);
    }

    /// <summary>
    /// Screen difference (mean absolute luminance on a 64x36 signature) above which a pending
    /// click is abandoned because the screen no longer matches the frame it was decided on.
    /// Deliberately high: same-page animation must still be clickable, while the observed
    /// mis-clicks (map -&gt; safe zone) measured 47-62.
    /// </summary>
    private const double ClickFreshnessMaeThreshold = 20.0;

    /// <summary>
    /// Frames older than this are corroborated before a click is sent: either with a frame the
    /// capture loop produced after the decision, or with a fresh capture. A page that changed in
    /// between (the copy member page swaps to the picker whose 跳过 sits on the same spot as the
    /// 确认 that was just pressed) then never receives the click.
    /// </summary>
    private static readonly TimeSpan ClickMaxFrameAge = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Signature difference above which the corroborating frame is a different page.
    /// Calibrated on live frames: a real page swap measures ~40+, while a pulsing/glowing
    /// button on an otherwise static page measures 16-30, so 35 keeps those clicks alive.
    /// </summary>
    private const double ClickCorroborationMaeThreshold = 35.0;

    private static readonly TimeSpan ClickCorroborationTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Confirms that the screen the click was computed from is still on screen. Cheap when the
    /// capture loop already queued a newer frame; pays one capture otherwise.
    /// </summary>
    private static async ValueTask<bool> EnsureClickScreenStillCurrentAsync(
        ChaosModePage page,
        string message,
        CancellationToken cancellationToken,
        bool animatedPage = false)
    {
        var capturedAt = page.Observation.CapturedAt;
        if (capturedAt == default)
        {
            return true;
        }

        var age = DateTimeOffset.Now - capturedAt;
        if (age <= ClickMaxFrameAge)
        {
            return true;
        }

        var queued = page.Context.TryTakeFreshFrame(page.FrameSequence);
        if (queued is null)
        {
            try
            {
                queued = await page.Context
                    .CaptureFrameNowAsync(ClickCorroborationTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                queued = null;
            }
        }

        if (queued is not IBgraFrameLease fresh)
        {
            queued?.Dispose();
            page.Context.LogInfo(
                $"[click] verify-skip msg=\"{message}\" 帧龄={age.TotalMilliseconds:0}ms 且无法重新截图，放弃本次点击。",
                "analysis");
            page.State.LastClickBlocked = true;
            return false;
        }

        try
        {
            var before = Automation.Core.Diagnostics.FrameSignature.Compute(page.Frame);
            var after = Automation.Core.Diagnostics.FrameSignature.Compute(fresh.Frame);
            var change = before.MeanAbsoluteDifference(after);
            // 批次 W6（实机 2026-12-28 23:48）：动画页面的整屏差异被特效带到 35.7–39.2，不再按整屏判断换页，
            // 改比固定界面文字（锚点），见 ChaosModeTask.AnimatedClick.cs。
            if (animatedPage)
            {
                return VerifyAnimatedPageStillCurrent(page, fresh.Frame, message, age, change);
            }

            if (double.IsNaN(change) || change > ClickCorroborationMaeThreshold)
            {
                page.Context.LogInfo(
                    $"[click] verify-changed msg=\"{message}\" 帧龄={age.TotalMilliseconds:0}ms 重新核对画面差异={change:0.0}，放弃本次点击，等新帧重新判断。",
                    "analysis");
                page.State.LastClickBlocked = true;
                return false;
            }

            page.Context.LogDebug(
                $"[click] verify-ok msg=\"{message}\" 帧龄={age.TotalMilliseconds:0}ms 画面差异={change:0.0}");
            return true;
        }
        finally
        {
            queued.Dispose();
        }
    }

    /// <summary>
    /// Frames captured back-to-back when a single-frame template check missed. Own-path capture
    /// is ~0.5-0.7 s per frame (WindowsGraphicsCapture sync), so the burst is capped at three
    /// frames and a 1.2 s budget: it must stay well below the cost of one retry frame.
    /// </summary>
    private const int BurstCaptureFrames = 3;

    private static readonly TimeSpan BurstCaptureBudget = TimeSpan.FromMilliseconds(1200);

    private static readonly TimeSpan BurstCaptureTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Best match across a short capture burst. Returns null when the frame source cannot
    /// capture (tests, unsupported targets) or nothing reaches the threshold.
    /// </summary>
    private static async ValueTask<FeatureBox?> TryBurstMatchFeatureAsync(
        ChaosModePage page,
        string featureName,
        RelativeRegion region,
        double threshold,
        CancellationToken cancellationToken)
    {
        if (page.Context.FeatureMatcher is not { } matcher)
        {
            return null;
        }

        // 稳定模式：一次决策只用一张整屏截图。连拍会在决策中途另拍新画面，
        // 这里直接放弃，让下一轮用新的稳定帧重新做单帧判断。
        if (IsStableMode(page.Context))
        {
            page.Context.LogDebug($"[stable] 稳定模式不连拍「{featureName}」，等下一轮新画面再判断。");
            return null;
        }

        var searchRegion = new FeatureSearchRegion(
            region.Left,
            region.Top,
            region.Right,
            region.Bottom);
        FeatureBox? best = null;
        var started = Stopwatch.GetTimestamp();
        for (var index = 0; index < BurstCaptureFrames; index++)
        {
            if (index > 0 && Stopwatch.GetElapsedTime(started) > BurstCaptureBudget)
            {
                page.Context.LogDebug(
                    $"连拍已达到时间预算 {(int)BurstCaptureBudget.TotalMilliseconds}ms，提前结束。");
                break;
            }

            var lease = await page.Context
                .CaptureFrameNowAsync(BurstCaptureTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (lease is not IBgraFrameLease bgra)
            {
                lease?.Dispose();
                continue;
            }

            try
            {
                foreach (var hit in matcher.Find(bgra.Frame, featureName, searchRegion, threshold))
                {
                    if (best is null || hit.Confidence > best.Confidence)
                    {
                        best = hit;
                    }
                }
            }
            finally
            {
                lease.Dispose();
            }
        }

        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        page.Context.LogDebug(
            best is null
                ? $"连拍 {BurstCaptureFrames} 帧未命中「{featureName}」，耗时 {elapsedMs:0}ms。"
                : $"连拍 {BurstCaptureFrames} 帧命中「{featureName}」，最高分 {best.Confidence:0.0000}，耗时 {elapsedMs:0}ms。");
        return best;
    }

    /// <summary>Feature switch lookup for a page (see <see cref="ChaosFeatureFlags"/>).</summary>
    private static bool IsFeatureEnabled(ChaosModePage page, string featureId)
        => ChaosFeatureFlags.IsEnabled(page.Context, featureId);

    /// <summary>Consecutive stale blocks before the click is sent anyway (fail-open).</summary>
    private const int ClickFreshnessMaxBlocks = 3;

    /// <summary>Minimum gap between two footer-confirm clicks sent from the same page.</summary>
    private static readonly TimeSpan FooterConfirmCooldown = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Mean luminance change allowed **inside the control being clicked**, between the decision
    /// frame and the newest frame. The global check above dilutes local changes: on the loot
    /// dialog the whole-screen difference was 0.4 while the button itself had already vanished
    /// (the dialog closed and the inventory showed through), so the click hit an item icon and
    /// opened its detail page.
    ///
    /// Live calibration (2026-10-29): the real "control vanished" case measures 47.5, while an
    /// idle rest/meditation icon that pulses measures 16.5–29.8 with a whole-screen difference
    /// below 10. The old 15 refused those legitimate clicks — two rest clicks in a row and the
    /// equipment member selection were dropped on static pages — so the bar is 35: it still
    /// refuses a genuinely replaced control and no longer mistakes an animation for one.
    /// </summary>
    private const double ClickRegionMaeThreshold = 35.0;

    /// <summary>
    /// Compares a small window around the click point between two frames, as a 16x8 grid of
    /// mean luminance. Cheap enough to run on every click, and local enough to notice that the
    /// control under the cursor was replaced.
    /// </summary>
    internal static double? MeasureRegionChange(
        BgraFrame before,
        BgraFrame after,
        RelativePoint center,
        OcrTextRegion? labelRegion = null)
    {
        if (before.Width <= 0 || before.Height <= 0
            || before.Width != after.Width || before.Height != after.Height)
        {
            return null;
        }

        int left;
        int right;
        int top;
        int bottom;
        if (labelRegion is { Width: > 0, Height: > 0 } label)
        {
            // Verify exactly the evidence the decision was based on: the label box itself.
            // A fixed window around the click point can land on a card border that looks the
            // same for every card, which is how a rerolled memory card slipped through.
            var marginX = Math.Max(2, label.Width / 10);
            var marginY = Math.Max(2, label.Height / 10);
            left = Math.Clamp(label.X - marginX, 0, before.Width - 1);
            right = Math.Clamp(label.X + label.Width + marginX, left + 1, before.Width);
            top = Math.Clamp(label.Y - marginY, 0, before.Height - 1);
            bottom = Math.Clamp(label.Y + label.Height + marginY, top + 1, before.Height);
        }
        else
        {
            var halfWidth = Math.Max(8, (int)(before.Width * 0.05));
            var halfHeight = Math.Max(8, (int)(before.Height * 0.035));
            var centerX = (int)(center.X * before.Width);
            var centerY = (int)(center.Y * before.Height);
            left = Math.Clamp(centerX - halfWidth, 0, before.Width - 1);
            right = Math.Clamp(centerX + halfWidth, left + 1, before.Width);
            top = Math.Clamp(centerY - halfHeight, 0, before.Height - 1);
            bottom = Math.Clamp(centerY + halfHeight, top + 1, before.Height);
        }

        const int gridX = 16;
        const int gridY = 8;
        double total = 0;
        var cells = 0;
        for (var gy = 0; gy < gridY; gy++)
        {
            var y0 = top + ((bottom - top) * gy / gridY);
            var y1 = top + ((bottom - top) * (gy + 1) / gridY);
            for (var gx = 0; gx < gridX; gx++)
            {
                var x0 = left + ((right - left) * gx / gridX);
                var x1 = left + ((right - left) * (gx + 1) / gridX);
                double sumBefore = 0;
                double sumAfter = 0;
                var samples = 0;
                for (var y = y0; y < y1; y++)
                {
                    var row = y * before.Stride;
                    for (var x = x0; x < x1; x++)
                    {
                        var offset = row + (x * 4);
                        sumBefore += (before.Pixels[offset] + before.Pixels[offset + 1] + before.Pixels[offset + 2]) / 3.0;
                        sumAfter += (after.Pixels[offset] + after.Pixels[offset + 1] + after.Pixels[offset + 2]) / 3.0;
                        samples++;
                    }
                }

                if (samples == 0)
                {
                    continue;
                }

                total += Math.Abs((sumAfter / samples) - (sumBefore / samples));
                cells++;
            }
        }

        return cells == 0 ? null : total / cells;
    }

    /// <summary>
    /// Compare the highest-scoring decision frame with the newest captured frame. The pipeline
    /// needs ~2 s per frame, so without this check a click can land on a screen that has
    /// already changed — the "clicked rest but hit training / shop entrance" failures.
    /// Returns null when the source cannot peek (never blocks the click then).
    /// </summary>
    private static double? MeasureChangeSinceDecisionFrame(ChaosModePage page, out FrameLease? freshLease)
    {
        freshLease = page.Context.TryPeekLatestFrame();
        if (freshLease is not IBgraFrameLease fresh || freshLease.Sequence <= page.FrameSequence)
        {
            return null;
        }

        var after = Automation.Core.Diagnostics.FrameSignature.Compute(fresh.Frame);
        var before = Automation.Core.Diagnostics.FrameSignature.Compute(page.Frame);
        var difference = after.MeanAbsoluteDifference(before);
        return double.IsNaN(difference) ? null : difference;
    }

    /// <summary>
    /// Labels that must never be clicked: 训练 is either disabled («无法使用») or leads to a
    /// training page no route recognises, and 无法使用 marks a greyed-out control.
    /// </summary>
    internal static bool IsForbiddenClickTargetText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("训练", StringComparison.Ordinal)
               || text.Contains("無法使用", StringComparison.Ordinal)
               || text.Contains("无法使用", StringComparison.Ordinal);
    }

    /// <param name="animatedPage">
    /// 批次 W1（实机 2026-12-28 23:36 / 23:48、12-29 00:12）：已知会自己动的页面（闪光效果页的卡面特效、
    /// 休息页的休息图标）。整屏差异 28–33、落点差异 32–42 都是动画，不是换页；豁免整屏 / 落点差异拦截，
    /// 其它保护（帧龄上限、点击后用新帧、禁止点击的控件、旧帧重新截图核对是否已换页）照旧。只由调用处显式传入。
    /// 批次 W6：旧帧重新截图核对（第一道复核）对动画页面改比锚点区域，不再看整屏差异（ChaosModeTask.AnimatedClick.cs）。
    /// </param>
    private static async ValueTask ClickPointAsync(
        ChaosModePage page,
        RelativePoint point,
        string message,
        CancellationToken cancellationToken,
        bool ignoreRegionChange = false,
        TimeSpan? maximumFrameAge = null,
        bool animatedPage = false)
    {
        var clamped = point.Clamp();
        ArmRouteGroup(page, message);

        // A page that is about to change must not be clicked on a frame captured before the
        // change: the click then lands on whatever replaced it (observed: the member-confirm
        // click of the copy flow landing on the next page's 跳过 and silently abandoning the
        // copy reward). Callers that act right before a known transition pass a tight age.
        if (maximumFrameAge is { } maxAge
            && page.Observation.CapturedAt != default
            && DateTimeOffset.Now - page.Observation.CapturedAt > maxAge)
        {
            page.Context.LogInfo(
                $"[click] stale-frame msg=\"{message}\" age={(DateTimeOffset.Now - page.Observation.CapturedAt).TotalMilliseconds:0}ms limit={maxAge.TotalMilliseconds:0}ms，本帧不点击，等新帧。",
                "analysis");
            return;
        }

        // 动作之后一律用新帧判断：本次画面变化是我们自己造成的，旧帧/旧识别不可再用。
        if (page.State.SkipClickFreshnessOnce)
        {
            page.State.SkipClickFreshnessOnce = false;
            page.State.ForceRecognitionRefresh = true;
            // 批次 W7：耗时细分（只计时），写进 [click] sent 行和采集 action 记录的 in。
            var skipCheckTiming = new ClickTiming(Stopwatch.GetTimestamp());
            page.Context.LogInfo(
                $"[click] skip-check msg=\"{message}\" （本次画面变化由上一次动作造成）",
                "analysis");
            page.Context.LogInfo(
                $"{message}，点击 ({clamped.X:0.000}, {clamped.Y:0.000})。",
                "activity");
            page.State.LastClickBlocked = false;
            skipCheckTiming.LogsWritten();
            await page.Context.ClickRelativeAsync(clamped, cancellationToken).ConfigureAwait(false);
            skipCheckTiming.Input = page.Context.LastInput;
            WriteClickSample(page, clamped, message, skipCheckTiming);
            page.Context.LogInfo(
                $"[click] sent msg=\"{message}\" input={Stopwatch.GetElapsedTime(skipCheckTiming.Started).TotalMilliseconds:0}ms"
                + FormatClickTiming(skipCheckTiming),
                "analysis");
            // 动作已发出：下一帧必须用新画面重新识别，不能再复用动作前的识别结果。
            page.State.ForceRecognitionRefresh = true;
            page.State.LastActionFrameSequence = page.FrameSequence;
            return;
        }

        // Some controls must never be clicked, whatever route asked for the click. The camp
        // screen carries a 训练 button that is either disabled (「无法使用」) or opens a page
        // nothing recognises, so a stray click there wastes the turn and the bot then flails on
        // an unknown selection screen.
        var targetUnderPoint = FindBoxAtPoint(page, clamped.X, clamped.Y);
        if (IsForbiddenClickTargetText(targetUnderPoint?.Text))
        {
            page.Context.LogInfo(
                $"[click] blocked-forbidden msg=\"{message}\" target=\"{targetUnderPoint!.Text.Trim()}\" x={clamped.X:0.000} y={clamped.Y:0.000}",
                "analysis");
            page.State.LastClickBlocked = true;
            page.Context.LogInfo(
                $"落点是「{targetUnderPoint.Text.Trim()}」，属于禁止点击的控件，放弃本次点击「{message}」。",
                "warning");
            return;
        }

        // Frame age = how stale the evidence behind this click is. With a ~1 s OCR+route
        // cycle a click can land well after the screen moved, which is the main way a
        // click ends up on a control the handler never chose.
        var frameAgeMs = (DateTimeOffset.Now - page.Observation.CapturedAt).TotalMilliseconds;

        // A stale decision frame is only checked against whatever the capture loop produced;
        // when nothing newer exists the old mechanism silently lets the click through. Pay one
        // capture instead and compare, so a page that swapped in the meantime is never clicked.
        if (!await EnsureClickScreenStillCurrentAsync(page, message, cancellationToken, animatedPage)
                .ConfigureAwait(false))
        {
            return;
        }

        FrameLease? freshLease = null;
        try
        {
            var screenChange = MeasureChangeSinceDecisionFrame(page, out freshLease);
            // Local check: the control under the cursor must still look the same. A dialog
            // closing under the click point changes almost nothing globally but everything
            // locally, which is exactly how a confirm click landed on an inventory item.
            var regionChange = freshLease is IBgraFrameLease freshFrame
                ? MeasureRegionChange(page.Frame, freshFrame.Frame, clamped, targetUnderPoint?.Region)
                : null;
            var stale = screenChange is >= ClickFreshnessMaeThreshold
                        || (!ignoreRegionChange && regionChange is >= ClickRegionMaeThreshold);
            var animatedExempt = animatedPage && stale;
            if (animatedExempt)
            {
                stale = false;
                page.Context.LogInfo(
                    $"[click] animated msg=\"{message}\" age={frameAgeMs:0}ms mae={screenChange?.ToString("0.0") ?? "-"} region={regionChange?.ToString("0.0") ?? "-"} 动画页面，跳过画面变化校验",
                    "analysis");
            }

            if (stale)
            {
                page.State.ConsecutiveStaleClickBlocks++;
                page.Context.LogInfo(
                    $"[click] blocked msg=\"{message}\" age={frameAgeMs:0}ms mae={screenChange?.ToString("0.0") ?? "-"} region={regionChange?.ToString("0.0") ?? "-"} blocks={page.State.ConsecutiveStaleClickBlocks}",
                    "analysis");
                if (page.State.ConsecutiveStaleClickBlocks < ClickFreshnessMaxBlocks)
                {
                    page.State.LastClickBlocked = true;
                    page.Context.LogInfo(
                        $"画面已变化（整屏差异={screenChange?.ToString("0.0") ?? "-"}，落点差异={regionChange?.ToString("0.0") ?? "-"}，帧龄={frameAgeMs:0}ms），放弃本次点击「{message}」，等待下一帧重新判断。",
                        "warning");
                    return;
                }

                page.Context.LogInfo(
                    $"画面连续 {page.State.ConsecutiveStaleClickBlocks} 次判定已变化，为避免停摆仍执行点击「{message}」（帧龄={frameAgeMs:0}ms）。",
                    "warning");
            }

            page.State.ConsecutiveStaleClickBlocks = 0;
            var inputStarted = Stopwatch.GetTimestamp();
            // 批次 W7：耗时细分（只计时），写进 [click] sent 行和采集 action 记录的 in。
            var clickTiming = new ClickTiming(inputStarted);
            page.Context.LogInfo(
                $"[click] ok msg=\"{message}\" x={clamped.X:0.000} y={clamped.Y:0.000} age={frameAgeMs:0}ms mae={screenChange?.ToString("0.0") ?? "-"} region={regionChange?.ToString("0.0") ?? "-"}",
                "analysis");
            page.Context.LogInfo(
                $"{message}，点击 ({clamped.X:0.000}, {clamped.Y:0.000})，帧龄={frameAgeMs:0}ms，画面差异={screenChange?.ToString("0.0") ?? "-"}"
                + (animatedExempt
                    ? $"，落点差异={regionChange?.ToString("0.0") ?? "-"}（动画页面，跳过画面变化校验）。"
                    : "。"),
                "activity");
            page.State.LastClickBlocked = false;
            clickTiming.LogsWritten();
            await page.Context.ClickRelativeAsync(clamped, cancellationToken).ConfigureAwait(false);
            clickTiming.Input = page.Context.LastInput;
            WriteClickSample(page, clamped, message, clickTiming);
            // The click line is written before the input call, so the dispatch cost was
            // invisible; log it to attribute slow handlers (e.g. the event double tap).
            page.Context.LogInfo(
                $"[click] sent msg=\"{message}\" input={Stopwatch.GetElapsedTime(inputStarted).TotalMilliseconds:0}ms"
                + FormatClickTiming(clickTiming),
                "analysis");
            // 动作已发出：下一帧必须用新画面重新识别，不能再复用动作前的识别结果。
            page.State.ForceRecognitionRefresh = true;
            page.State.LastActionFrameSequence = page.FrameSequence;
        }
        finally
        {
            freshLease?.Dispose();
        }

        page.MarkInputDispatched(message);
    }

    private static async ValueTask PressKeyAsync(
        ChaosModePage page,
        InputKey key,
        string message,
        CancellationToken cancellationToken)
    {
        page.Context.LogInfo($"{message}，按键 {key}。", "activity");
        await page.Context.KeyAsync(key, cancellationToken).ConfigureAwait(false);
        page.MarkInputDispatched(message);
    }

    private static OcrTextLine? FindText(
        ChaosModePage page,
        RelativeRegion region,
        IReadOnlyList<string> expectedTexts)
        => page.Recognized.Lines.FirstOrDefault(
            line => region.Contains(line, page.Frame.Width, page.Frame.Height)
                    && expectedTexts.Any(expected => CleanMatch(line.Text, expected)));

    private static OcrTextLine? FindTextPreferSmallest(
        ChaosModePage page,
        RelativeRegion region,
        IReadOnlyList<string> expectedTexts)
        => page.Classification.FindOcrBoxes(region)
            .Where(line => expectedTexts.Any(expected => CleanMatch(line.Text, expected)))
            .OrderBy(line => (long)line.Region.Width * line.Region.Height)
            .FirstOrDefault();

    // Python find_text：全画面子串搜索（不限定区域、不做清理）。
    private static OcrTextLine? FindTextAnywhere(
        ChaosModePage page,
        IReadOnlyList<string> expectedTexts)
        => page.Recognized.Lines.FirstOrDefault(
            line => expectedTexts.Any(expected => line.Text.Contains(expected, StringComparison.Ordinal)));

    // Python find_box_at_point：返回包含该相对坐标点、且面积最小的文本行。
    private static OcrTextLine? FindBoxAtPoint(
        ChaosModePage page,
        double relativeX,
        double relativeY)
        => page.Classification.FindBoxAtPoint(relativeX, relativeY);

    private static string TruncateForLog(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    private static IReadOnlyList<FeatureBox> FindFeatures(
        ChaosModePage page,
        string featureName,
        RelativeRegion? region = null,
        double? threshold = null,
        FeatureScaleRange? scales = null)
        => page.Classification.FindFeatures(featureName, region, threshold, scales);

    private static FeatureBox? FindFeatureOne(
        ChaosModePage page,
        string featureName,
        RelativeRegion? region = null,
        double? threshold = null,
        FeatureScaleRange? scales = null)
        => FindFeatures(page, featureName, region, threshold, scales)
            .OrderByDescending(feature => feature.Confidence)
            .FirstOrDefault();

    private static bool MatchesAny(ChaosModePage page, OcrTextLine line, string simplified)
        => GameText(page, simplified).Any(expected => CleanMatch(line.Text, expected));

    // Python 部分处理器用 `子串 in box.name` 判断（不做清理），对应这个方法。
    private static bool ContainsAny(ChaosModePage page, OcrTextLine line, string simplified)
        => GameText(page, simplified).Any(expected => line.Text.Contains(expected, StringComparison.Ordinal));

    // Python 里一批"右下角实体按钮"处理器结构完全一致：
    // 按点取框 -> 匹配文案 -> 判断是否激活 -> 点击。这里统一实现，避免重复。
    private static async ValueTask<bool> TryActiveButtonAsync(
        ChaosModePage page,
        double probeX,
        double probeY,
        string term,
        string label,
        bool substringMatch,
        CancellationToken cancellationToken,
        string? snapshotReasonId = null)
    {
        var line = FindBoxAtPoint(page, probeX, probeY);
        if (line is null)
        {
            return false;
        }

        var matched = substringMatch ? ContainsAny(page, line, term) : MatchesAny(page, line, term);
        if (!matched)
        {
            return false;
        }

        if (!IsButtonActive(page.Frame, line))
        {
            page.Context.LogInfo($"{label}按钮未激活，跳过点击。", "activity");
            return false;
        }

        if (snapshotReasonId is not null)
        {
            await CaptureDecisionSnapshotAsync(
                    page,
                    snapshotReasonId,
                    label,
                    (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
                    (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await ClickTextAsync(page, line, label, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // Python _get_region_text：把区域内所有 OCR 文本去空白后拼接返回。
    private static string RegionText(ChaosModePage page, RelativeRegion region)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var line in page.Recognized.Lines)
        {
            if (region.Contains(line, page.Frame.Width, page.Frame.Height))
            {
                builder.Append(line.Text.Trim());
            }
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> GameText(ChaosModePage page, string simplified)
    {
        var traditional = string.Equals(
            page.Context.GetTaskConfig(GameLanguageKey, "简体中文"),
            TraditionalChinese,
            StringComparison.Ordinal);
        // C# OCR 直接返回客户端字形，因此同时容纳简繁字形；
        // 繁中客户端另有词汇差异（见 Python assets/game_text_map/zh_tw.py），额外补上。
        return simplified switch
        {
            "点击屏幕" when traditional => ["点击屏幕", "點擊屏幕", "点击画面", "點擊畫面"],
            "点击屏幕" => ["点击屏幕", "點擊屏幕"],
            "点击屏幕可关闭" when traditional =>
                ["点击屏幕可关闭", "點擊屏幕可關閉", "点击屏幕关闭", "點擊屏幕關閉"],
            "点击屏幕可关闭" => ["点击屏幕可关闭", "點擊屏幕可關閉"],
            "纯白的记忆" when traditional => ["纯白的记忆", "純白的記憶", "纯白记忆", "純白記憶"],
            "纯白的记忆" => ["纯白的记忆", "純白的記憶"],
            "选择铭刻的记忆" when traditional => ["选择铭刻的记忆", "選擇銘刻的記憶", "选择铭刻记忆", "選擇銘刻記憶"],
            "选择铭刻的记忆" => ["选择铭刻的记忆", "選擇銘刻的記憶"],
            "铭刻的记忆" when traditional => ["铭刻的记忆", "銘刻的記憶", "铭刻记忆", "銘刻記憶"],
            "铭刻的记忆" => ["铭刻的记忆", "銘刻的記憶"],
            "领受计划的指示" when traditional => ["领受计划的指示", "領受計劃的指示", "领受计划的指示", "領受計畫的指示"],
            "领受计划的指示" => ["领受计划的指示", "領受計劃的指示"],
            "精密加工记忆" when traditional => ["精密加工记忆", "精密加工記憶"],
            "精密加工记忆" => ["精密加工记忆", "精密加工記憶"],
            "加工记忆" when traditional => ["加工记忆", "加工記憶"],
            "加工记忆" => ["加工记忆", "加工記憶"],
            "重新搜索" when traditional => ["重新搜索", "重新搜尋", "重新探索"],
            "重新搜索" => ["重新搜索", "重新搜尋"],
            "前往记忆之末" when traditional => ["前往记忆之末", "前往記憶之末"],
            "前往记忆之末" => ["前往记忆之末", "前往記憶之末"],
            "主战员" => ["主战员", "主戰員"],
            "继续" when traditional => ["继续", "繼續", "继续进行", "繼續進行"],
            "继续" => ["继续", "繼續"],
            "闪光" when traditional => ["闪光", "閃光", "灵光一闪", "靈光一閃"],
            "闪光" => ["闪光", "閃光"],
            "重新闪光" when traditional => ["重新闪光", "重新閃光", "再次灵光", "再次靈光"],
            "重新闪光" => ["重新闪光", "重新閃光"],
            "装备重铸" when traditional => ["装备重铸", "裝備重鑄", "重铸装备", "重鑄裝備"],
            "装备重铸" => ["装备重铸", "裝備重鑄"],
            "零式系统" when traditional => ["零式系统", "零式系統", "零号系统", "零號系統"],
            "零式系统" => ["零式系统", "零式系統"],
            "记忆消除" when traditional => ["记忆消除", "記憶消除", "消除记忆", "消除記憶"],
            "记忆消除" => ["记忆消除", "記憶消除"],
            "解锁的探险记录" when traditional =>
                ["解锁的探险记录", "解鎖的探險記錄", "解锁的探索纪录", "解鎖的探索紀錄"],
            "解锁的探险记录" => ["解锁的探险记录", "解鎖的探險記錄"],
            "选择哪种方法进行治疗" when traditional =>
                ["选择哪种方法进行治疗", "選擇哪種方法進行治療", "选择什么方法来治疗", "選擇什麼方法來治療"],
            "选择哪种方法进行治疗" => ["选择哪种方法进行治疗", "選擇哪種方法進行治療"],
            "点击批准" when traditional => ["点击批准", "點擊批准", "点击以批准", "點擊以批准"],
            "点击批准" => ["点击批准", "點擊批准"],
            "存储数据" when traditional => ["存储数据", "存儲數據", "存档资料", "存檔資料"],
            "存储数据" => ["存储数据", "存儲數據"],
            "确认" => ["确认", "確認"],
            "进入" => ["进入", "進入"],
            "结算" => ["结算", "結算"],
            "跳过" => ["跳过", "跳過"],
            "离开" => ["离开", "離開"],
            "转换" => ["转换", "轉換"],
            "关闭" => ["关闭", "關閉"],
            "赋予闪光" => ["赋予闪光", "賦予閃光"],
            "复制" => ["复制", "複製"],
            "合成" => ["合成"],
            "选择" => ["选择", "選擇"],
            "弱点" => ["弱点", "弱點"],
            "获得" => ["获得", "獲得"],
            "前往卡厄思核心" => ["前往卡厄思核心"],
            "法典" => ["法典"],
            "卡厄思合成" => ["卡厄思合成"],
            "免费合成" => ["免费合成", "免費合成"],
            "征服新难度" => ["征服新难度", "征服新難度"],
            "持有卡牌" when traditional => ["持有卡牌", "持有中的卡牌"],
            "持有卡牌" => ["持有卡牌"],
            "逃脱" when traditional => ["逃脱", "逃脫", "撤退"],
            "逃脱" => ["逃脱", "逃脫"],
            "脱逃" => ["脱逃", "脫逃"],
            "以信用点接收" when traditional =>
                ["以信用点接收", "以信用點接收", "以信用点数接收", "以信用點數接收"],
            "以信用点接收" => ["以信用点接收", "以信用點接收"],
            "转换的卡牌" when traditional =>
                ["转换的卡牌", "轉換的卡牌", "变更的卡牌", "變更的卡牌"],
            "转换的卡牌" => ["转换的卡牌", "轉換的卡牌"],
            "失败" => ["失败", "失敗"],
            "探险结果" when traditional => ["探险结果", "探險結果", "探索结果", "探索結果"],
            "探险结果" => ["探险结果", "探險結果"],
            "完成" => ["完成"],
            "精神崩溃发生" when traditional =>
                ["精神崩溃发生", "精神崩潰發生", "触发精神异常", "觸發精神異常"],
            "精神崩溃发生" => ["精神崩溃发生", "精神崩潰發生"],
            "移除卡牌" => ["移除卡牌"],
            "德朗商店" => ["德朗商店"],
            "免费" => ["免费", "免費"],
            "冥想" => ["冥想"],
            "购买卡牌" => ["购买卡牌", "購買卡牌"],
            "请选择要接受卡牌的主战员" => ["请选择要接受卡牌的主战员", "請選擇要接受卡牌的主戰員"],
            "请选择要复制的卡牌" when traditional =>
                ["请选择要复制的卡牌", "請選擇要複製的卡牌", "请选择要复制的卡片", "請選擇要複製的卡片"],
            "请选择要复制的卡牌" => ["请选择要复制的卡牌", "請選擇要複製的卡牌"],
            "选择要复制卡牌的主战员" when traditional =>
                ["选择要复制卡牌的主战员", "選擇要複製卡牌的主戰員", "选择要复制卡牌的战斗员", "選擇要複製卡牌的戰鬥員"],
            "选择要复制卡牌的主战员" => ["选择要复制卡牌的主战员", "選擇要複製卡牌的主戰員"],
            "请选择你的命运" => ["请选择你的命运", "請選擇你的命運"],
            "无法获得" => ["无法获得", "無法獲得"],
            "请决定闪光效果" when traditional => ["请决定闪光效果", "請決定閃光效果", "請決定閃光效果。"],
            "请决定闪光效果" => ["请决定闪光效果", "請決定閃光效果"],
            "请选择获得" => ["请选择获得", "請選擇欲獲得", "请选择欲获得", "請選擇獲得"],
            "刷新" => ["刷新"],
            "购买" => ["购买", "購買"],
            "取消" => ["取消"],
            // 批次 R：繁中卡牌类型写「基本」（Python zh_tw.py:41 "基础": "基本"），事件删卡按它找基础卡。
            "基础" when traditional => ["基础", "基礎", "基本"],
            "基础" => ["基础", "基礎"],
            "故事" => ["故事"],
            "营救" => ["营救", "營救"],
            "方舟城市" => ["方舟城市"],
            "获得法典" => ["获得法典", "獲得法典", "取得法典"],
            // 新功能的词条登记在各自文件的 [ChaosGameText] 表里（见 ChaosModeTask.GameTextRegistry.cs）。
            _ => RegisteredGameText(simplified, traditional)
        };
    }

    internal static bool CleanMatch(string? actual, string target)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var observed = CleanText(actual);
        var expected = CleanText(target);
        if (string.Equals(observed, expected, StringComparison.Ordinal))
        {
            return true;
        }

        // OCR merges a counted badge into the label: the claim button reads "获得3" when three
        // rewards are pending, so an exact comparison against "获得" fails and the whole page
        // goes unrecognised. Strip a trailing number from the *observed* text only, and only
        // when the expected label does not itself end with a digit — that keeps genuinely
        // different labels ("闪光" vs "重新闪光", "第1层" vs "第2层") apart.
        if (expected.Length == 0 || char.IsDigit(expected[^1]))
        {
            return false;
        }

        var trimmed = observed.TrimEnd(DigitCharacters);
        return trimmed.Length > 0
               && !string.Equals(trimmed, observed, StringComparison.Ordinal)
               && string.Equals(trimmed, expected, StringComparison.Ordinal);
    }

    private static readonly char[] DigitCharacters =
        ['0', '1', '2', '3', '4', '5', '6', '7', '8', '9',
         '０', '１', '２', '３', '４', '５', '６', '７', '８', '９'];

    private static string CleanText(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            if ((character >= '\u4e00' && character <= '\u9fff')
                || char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    // Python _edit_distance：判断实际文本与目标的编辑距离是否 <= maxDistance。
    private static bool EditDistanceWithin(string? actual, string target, int maxDistance)
    {
        actual ??= string.Empty;
        if (Math.Abs(actual.Length - target.Length) > maxDistance)
        {
            return false;
        }

        var previous = new int[target.Length + 1];
        for (var column = 0; column <= target.Length; column++)
        {
            previous[column] = column;
        }

        var current = new int[target.Length + 1];
        for (var row = 1; row <= actual.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= target.Length; column++)
            {
                var cost = actual[row - 1] == target[column - 1] ? 0 : 1;
                current[column] = Math.Min(
                    Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[target.Length] <= maxDistance;
    }

    private static bool IsButtonActive(BgraFrame frame, OcrTextLine line)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || line.Region.Width <= 0 || line.Region.Height <= 0)
        {
            return false;
        }

        var leftWidth = (int)(line.Region.Width * 0.67);
        var leftHeight = (int)(line.Region.Height * 0.83);
        var leftX = line.Region.X - (int)(leftWidth * 1.1);
        var leftY = line.Region.Y + (int)(line.Region.Height * 0.1);
        leftX = Math.Clamp(leftX, 0, frame.Width);
        leftY = Math.Clamp(leftY, 0, frame.Height);
        leftWidth = Math.Min(leftWidth, frame.Width - leftX);
        leftHeight = Math.Min(leftHeight, frame.Height - leftY);
        if (leftWidth <= 0 || leftHeight <= 0)
        {
            return false;
        }

        long blue = 0;
        long green = 0;
        long red = 0;
        var count = leftWidth * leftHeight;
        for (var row = 0; row < leftHeight; row++)
        {
            var pixelOffset = ((leftY + row) * frame.Stride) + (leftX * 4);
            for (var column = 0; column < leftWidth; column++)
            {
                blue += frame.Pixels[pixelOffset];
                green += frame.Pixels[pixelOffset + 1];
                red += frame.Pixels[pixelOffset + 2];
                pixelOffset += 4;
            }
        }

        var averageBlue = (double)blue / count;
        var averageGreen = (double)green / count;
        var averageRed = (double)red / count;
        var inDisabledRange =
            averageBlue is >= 120 and <= 200
            && averageGreen is >= 120 and <= 200
            && averageRed is >= 120 and <= 200;
        var maximumDifference = Math.Max(
            Math.Abs(averageBlue - averageGreen),
            Math.Max(
                Math.Abs(averageGreen - averageRed),
                Math.Abs(averageRed - averageBlue)));
        return !(inDisabledRange && maximumDifference < 5);
    }

    private bool HandlePendingRestConfirmation(ChaosModePage page)
    {
        if (!page.State.AwaitingRestConfirmation)
        {
            return false;
        }

        // Python handle_rest (utils.py:4965、4979) + _wait_for_rest_confirm (utils.py:4864)：点了休息/冥想后
        // 出现确认按钮才写 flash_or_rest = False（确认按钮本身留给中央确认处理器去点）。
        MarkRestConsumedWhenConfirmVisible(page);

        if (page.Observation.HasCenterConfirmation)
        {
            return false;
        }

        // A rest area is not supposed to change pages: the only reliable success signal is
        // that the free-rest offer disappears. Waiting for a "page change" here made the run
        // sit on the rest page for the whole timeout and then re-arm the click. Two frames are
        // required so one OCR miss right after the click cannot end the wait early.
        if (!HasFreeRestOffer(page))
        {
            if (page.State.IncrementRecognitionMiss(RestCompletionActionKey) >= 2)
            {
                page.State.AwaitingRestConfirmation = false;
                page.State.RestConfirmationStartedAt = default;
                page.State.ResetRecognitionMiss(RestCompletionActionKey);
                page.Context.LogInfo("休息已完成：免费休息标签已消失，结束等待。", "activity");
                return false;
            }
        }
        else
        {
            page.State.ResetRecognitionMiss(RestCompletionActionKey);
        }

        if (DateTimeOffset.Now - page.State.RestConfirmationStartedAt < RestConfirmationTimeout)
        {
            page.Context.LogInfo("已发送休息操作，等待确认弹窗或页面切换。", "activity");
            return true;
        }

        page.State.AwaitingRestConfirmation = false;
        page.State.RestConfirmationStartedAt = default;
        page.Context.LogInfo(
            "休息确认后页面仍未变化，恢复休息判断并允许重新点击。",
            "warning");
        return false;
    }

    /// <summary>Free-rest offer: the 「免费」 tag next to the rest button.</summary>
    private static bool HasFreeRestOffer(ChaosModePage page)
        => FindFreeRestBox(page) is not null;

    /// <summary>Recognition-miss key used to debounce "the free-rest tag is gone".</summary>
    private const string RestCompletionActionKey = "rest-completion";

    /// <summary>OCR region that carries the free-rest tag on the rest page.</summary>
    private static readonly RelativeRegion FreeRestTagRegion = new(0.154, 0.602, 0.359, 0.847);

    private static OcrTextLine? FindFreeRestBox(ChaosModePage page)
        => FindOcrBoxes(page, FreeRestTagRegion)
            .FirstOrDefault(line =>
                line.Text.Contains("免费", StringComparison.Ordinal)
                || line.Text.Contains("免費", StringComparison.Ordinal));

    private static string ResolveActionBoundaryKey(string routeId, ChaosModePage page)
    {
        if (string.Equals(routeId, "card-assign", StringComparison.Ordinal))
        {
            if (page.State.CardAssignmentConfirmClickedFrameSequence > 0)
            {
                return $"card-assign-confirm-{page.State.CardAssignmentConfirmClickedFrameSequence}";
            }

            return page.State.CardAssignmentMemberClickedFrameSequence > 0
                ? "card-assign-confirm"
                : "card-assign-select";
        }

        if (string.Equals(routeId, "event-task", StringComparison.Ordinal))
        {
            return ResolveEventTaskActionKey(page);
        }

        if (string.Equals(routeId, "leave", StringComparison.Ordinal))
        {
            return ResolveLeaveActionKey(page);
        }

        if (string.Equals(routeId, "snow-season", StringComparison.Ordinal))
        {
            return $"{ResolveSnowSeasonActionStage(page)}-{page.State.SnowSeasonInputVersion}";
        }

        if (string.Equals(routeId, "select-card", StringComparison.Ordinal))
        {
            return $"select-card-{page.State.CardSelectionInputVersion}";
        }

        if (!string.Equals(routeId, "equipment", StringComparison.Ordinal))
        {
            return routeId;
        }

        var isInstallPage = IsEquipmentInstallPage(page);
        var stagePrefix = "equipment";
        var stageKey = page.State.EquipmentInstallAwaitingConfirm
            ? $"{stagePrefix}-confirm"
            : isInstallPage
                ? $"{stagePrefix}-install"
                : page.State.EquipmentChoiceAwaitingInstall
                    ? $"{stagePrefix}-awaiting-install"
                    : page.State.EquipmentChoiceConfirmAwaitingAllocation
                        ? $"{stagePrefix}-choice-confirm-pending"
                        : $"{stagePrefix}-choice";
        LogEquipmentStageEvidence(page, stageKey, isInstallPage);
        return stageKey;
    }

    private static void LogEquipmentStageEvidence(
        ChaosModePage page,
        string stageKey,
        bool isInstallPage)
    {
        var evidence = page.Recognized.Lines
            .Where(line => line.Text.Contains("装备", StringComparison.Ordinal)
                           || line.Text.Contains("主战员", StringComparison.Ordinal)
                           || line.Text.Contains("长按已佩戴", StringComparison.Ordinal)
                           || line.Text.Contains("長按已佩戴", StringComparison.Ordinal)
                           || line.Text.Contains("确认", StringComparison.Ordinal)
                           || line.Text.Contains("提炼", StringComparison.Ordinal))
            .Select(line =>
                $"{line.Text}@{(line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width:0.000},{(line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height:0.000}");
        page.Context.LogDebug(
            $"[equipment-stage] 帧 #{page.FrameSequence} key={stageKey} awaitingInstall={page.State.EquipmentChoiceAwaitingInstall} awaitingConfirm={page.State.EquipmentInstallAwaitingConfirm} installPage={isInstallPage} 证据={string.Join(" | ", evidence)}");
    }

    private async ValueTask<bool> HandlePageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken,
        string? preferredRouteId = null)
    {
        if (HandlePendingRestConfirmation(page))
        {
            return true;
        }

        if (await TryHandlePriorityOverlayAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (await HandleResumeTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (await HandleSaveTargetMemberAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Python #17 handle_archive_target_member：没经过 #3 也认信息统计页面（流程空闲时才会进到这里）。
        if (await HandleTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        ResolveVaultInteriorResponse(page);

        // Python handle_route_selection (utils.py:4562-4570)：不是路线页面、但上一帧还在路线页面（enter_new_node）
        // → enter_new_node = False，node_count + 1，precision_memory_visited / memory_process_done 清零。
        // PrecisionMemoryVisited / MemoryProcessDone 以 NodeCount 记节点号，NodeCount + 1 后自动失效，
        // 等价于 Python 在这里清零。
        if (!IsRouteSelectionPage(page) && page.State.EnterNewNode)
        {
            page.State.EnterNewNode = false;
            page.State.NodeCount++;
            page.Context.LogInfo($"离开路线选择页面，当前节点计数: {page.State.NodeCount}", "activity");
        }

        var routes = _frameRouter.ResolveCandidates(page);
        if (!string.IsNullOrWhiteSpace(preferredRouteId))
        {
            var preferred = routes.FirstOrDefault(route =>
                string.Equals(route.Id, preferredRouteId, StringComparison.Ordinal));
            if (preferred is null)
            {
                return false;
            }

            routes = new[] { preferred }
                .Concat(routes.Where(route =>
                    !string.Equals(route.Id, preferred.Id, StringComparison.Ordinal)))
                .ToArray();
        }
        if (routes.All(route => !string.Equals(route.Id, "select-card", StringComparison.Ordinal)))
        {
            page.State.ResetCardSelectionSearch();
        }

        if (routes.All(route => !string.Equals(route.Id, "card-assign", StringComparison.Ordinal)))
        {
            page.State.ResetCardAssignmentFlow();
        }

        if (routes.Count == 0)
        {
            return false;
        }

        foreach (var route in routes)
        {
            if (await TryExecuteRouteAsync(page, route, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

        }

        // 所有命中路由都未执行动作，但这些帧已被当前页面路由认领。
        return true;
    }

    private async ValueTask<bool> TryHandlePriorityOverlayAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var route = _frameRouter.ResolvePriorityOverlay(page);
        return route is not null
               && await TryExecuteRouteAsync(page, route, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> TryExecuteRouteAsync(
        ChaosModePage page,
        FrameRoute<ChaosModePage> route,
        CancellationToken cancellationToken)
    {
        page.State.CurrentRouteId = route.Id;
        if (!route.UseActionBoundary)
        {
            var handledWithoutBoundary = await route
                .HandleAsync(page, cancellationToken)
                .ConfigureAwait(false);
            return handledWithoutBoundary || !route.AllowFallbackWhenUnhandled;
        }

        var actionKey = ResolveActionBoundaryKey(route.Id, page);
        var retryAfterFrames = route.ActionRetryAfterFrames?.Invoke(page)
            ?? GetActionRecoveryWaitFrames(page);
        var recoveryAfterFrames = GetActionRecoveryWaitFrames(page);
        var actionMaxAttempts = route.ActionMaxAttemptsResolver?.Invoke(page)
            ?? route.ActionMaxAttempts;
        if (actionMaxAttempts < 1)
        {
            throw new InvalidOperationException(
                $"Route {route.Id} resolved an invalid action attempt limit: {actionMaxAttempts}.");
        }

        var actionDecision = page.ActionArbiter.TryBeginPageAction(
            actionKey,
            page.Observation,
            retryAfterFrames,
            actionMaxAttempts,
            route.Id,
            recoveryAfterFrames);
        if (actionDecision.Kind == PageActionDecisionKind.SuppressDuplicate)
        {
            page.Context.LogInfo(actionDecision.Reason, "activity");
            return true;
        }

        if (actionDecision.Kind == PageActionDecisionKind.Recover)
        {
            PreparePageActionRecovery(page, actionKey, actionDecision);
        }

        var inputCountBefore = page.DispatchedInputCount;
        var handled = await route.HandleAsync(page, cancellationToken).ConfigureAwait(false);
        if (page.DispatchedInputCount > inputCountBefore)
        {
            page.ActionArbiter.MarkPageActionSent(actionKey, page.Observation);
        }
        else
        {
            // A consumer may deliberately observe and wait without dispatching input.
            // Release the provisional gate so later frames can continue processing.
            page.ActionArbiter.CancelPageAction(actionKey, page.Observation);
        }

        if (handled)
        {
            return true;
        }

        return !route.AllowFallbackWhenUnhandled;
    }

    private static void PreparePageActionRecovery(
        ChaosModePage page,
        string actionKey,
        PageActionDecision decision)
    {
        page.State.ResetRecognitionMiss(actionKey);
        if (actionKey.StartsWith("event-task", StringComparison.Ordinal))
        {
            ClearPendingEventOption(page.State);
        }

        var message = $"{decision.Reason} 已清理暂存状态，并重新识别当前帧。";
        if (decision.RecoveryCount <= 1)
        {
            page.Context.LogInfo(message, "warning");
        }
        else
        {
            page.Context.LogDebug(message);
        }

    }

    private sealed class ChaosModePage(
        TaskContext context,
        BgraFrame frame,
        long frameSequence,
        OcrFrameResult recognized,
        ChaosRunState state,
        ActionArbiter actionArbiter,
        ChaosCommandBus commandBus,
        FrameLease frameLease,
        Action? requestCenterConfirmationProbe = null) : IDisposable
    {
        private ChaosModeFrameClassification? _classification;
        private bool _expectsCenterConfirmation;

        public TaskContext Context { get; } = context;
        public BgraFrame Frame { get; } = frame;
        public long FrameSequence { get; private set; } = frameSequence;
        // 实机 2026-12-29：简中服的 OCR 偶尔吐出繁体字形（「主廚的御用助手」「劍」「裝備」），和配置里的简体
        // 卡名比不上 → 选卡页「未找到足够卡牌」、闪光随机选。简中服把 GB2312 以外的繁体字形换回简体（见 ChaosOcrGlyphs）。
        public OcrFrameResult Recognized { get; } = ChaosOcrGlyphs.NormalizeForGame(context, recognized);
        public ChaosModeFrameClassification Classification => _classification ??= new(this);
        public ActionArbiter ActionArbiter { get; } = actionArbiter;
        public ChaosCommandBus Commands { get; } = commandBus;
        public FrameLease FrameLease { get; } = frameLease;
        public PageObservation Observation { get; set; } = null!;

        public void DisposeFrame() => FrameLease.Dispose();

        public void Dispose() => DisposeFrame();

        public ChaosRunState State { get; } = state;
        public int DispatchedInputCount { get; private set; }
        public string LastDispatchedActionDescription { get; private set; } = string.Empty;
        public bool LastDispatchedActionExpectsCenterConfirmation { get; private set; }

        /// <summary>分支预测数据采集（ChaosModeTask.Collect.cs）；为 null 时不记录输入。</summary>
        public BranchCollectSession? Collector { get; init; }

        /// <summary>下一次输入是否预期出现中心确认（采集 action 记录的 expectCenter 用）。</summary>
        public bool ExpectsCenterConfirmation => _expectsCenterConfirmation;

        public void MarkInputDispatched(string description)
        {
            DispatchedInputCount++;
            LastDispatchedActionDescription = description;
            LastDispatchedActionExpectsCenterConfirmation = _expectsCenterConfirmation;
            _expectsCenterConfirmation = false;
            // 批次 W7：拖动 / 滚动 / 按键的耗时细分（[input] sent 行；点击已在 [click] sent 行写过）。
            LogNonClickInputSent(this, description, ref _loggedInputSequence);
            Collector?.OnInputMarked(this, description);
        }

        private long _loggedInputSequence;

        public void ExpectCenterConfirmationAfterAction(string reason)
        {
            _expectsCenterConfirmation = true;
            // 稳定模式每帧都整屏识别，不需要（也不会使用）中心区域探测。
            if (requestCenterConfirmationProbe is null || IsStableMode(Context))
            {
                return;
            }

            requestCenterConfirmationProbe();
            Context.LogDebug(
                $"[roi-probe] 帧 #{FrameSequence} 动作请求下一帧探测中心确认：{reason}。");
        }
    }

    private readonly record struct CenterConfirmation(RelativePoint Point);
    private readonly record struct RelativeRegion(
        double Left,
        double Top,
        double Right,
        double Bottom)
    {
        public bool Contains(OcrTextLine line, int frameWidth, int frameHeight)
        {
            if (frameWidth <= 0 || frameHeight <= 0)
            {
                return false;
            }

            var centerX = (line.Region.X + (line.Region.Width / 2d)) / frameWidth;
            var centerY = (line.Region.Y + (line.Region.Height / 2d)) / frameHeight;
            return centerX >= Left
                   && centerX <= Right
                   && centerY >= Top
                   && centerY <= Bottom;
        }
    }
    // Python handle_route_selection (utils.py:4554) 的页面判断 (utils.py:4557-4560)：
    // (0.335, 0.568)-(0.453, 0.751) 内有特征 position，或 (0.186, 0.850) 处文字含「无法接收到梦境号」。
    private static bool IsRouteSelectionPage(ChaosModePage page)
    {
        var positionRegion = new RelativeRegion(0.335, 0.568, 0.453, 0.751);
        var position = FindFeatureOne(page, "position", positionRegion);
        var cannotReceive = FindBoxAtPoint(page, 0.186, 0.850);
        return position is not null
               || (cannotReceive is not null && ContainsAny(page, cannotReceive, "无法接收到梦境号"));
    }

    // Python handle_route_selection (utils.py:4554)：识别右侧节点，优先按小地图规划，
    // 规划不可用或与右侧识别对不上时按路线优先级兜底；右侧一个普通节点都没有就是关底 boss。
    // 「离开路线页面时 node_count + 1」(utils.py:4562-4570) 在 HandlePageAsync 里每帧判断。
    private static async ValueTask<bool> HandleRouteSelectionActionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        // Python utils.py:4573-4588：路线页上先看「待退出重开」，到时机就点右上角菜单 (0.959, 0.053) 并返回 True，
        // 这一帧不写 enter_new_node / flash_or_rest / shop。
        // utils.py:4574 memory_escape_pending：由路由 memory-escape-route-page（优先级 8，排在本路由 10 之前）处理。
        // utils.py:4579 _chaos_equipment_escape_due：pending-chaos-equipment-escape 路由（515）在路线页上轮不到，在这里处理。
        if (ChaosEquipmentLogic.ChaosEquipmentEscapeDue(page.State))
        {
            page.Context.LogInfo("路线选择页面：刷到的混沌系列装备不是想要的，点击右上角菜单按钮执行退出重开", "activity");
            await RequestMenuEscapeAsync(page, "混沌装备不符重开", cancellationToken).ConfigureAwait(false);
            return true;
        }

        // utils.py:4584 _first_layer_engraving_check_failed（r.first-layer-engraving，见 ChaosModeTask.Engraving.cs）。
        if (FirstLayerEngravingCheckFailed(page))
        {
            page.Context.LogInfo("路线选择页面：第一层Boss后刻印数量不达标，点击右上角菜单按钮执行退出重开", "activity");
            await RequestMenuEscapeAsync(page, "第一层Boss后刻印数量不达标", cancellationToken).ConfigureAwait(false);
            return true;
        }
        page.State.ResetVaultFlow();
        page.State.CompleteShopEntryTransition();
        page.State.SnowRestActivityFlashProbeFrames = 0;
        page.State.PendingEventLanding = false;
        page.State.BattleEvent.Complete();
        // Python utils.py:4589、4593：enter_new_node = True，flash_or_rest = True。
        page.State.EnterNewNode = true;
        page.State.FlashOrRest = true;
        page.State.RestConsumedThisNode = false;
        page.Context.LogDebug("检测到路线选择页面，更新 node_status['flash_or_rest']=True");
        // Python utils.py:4598：⚙「进入商店」开启才写 shop = True；关闭时不改（由 #25 商店置回 False）。
        if (page.Context.GetTaskConfig("进入商店", false))
        {
            page.State.Shop = true;
            page.Context.LogDebug("进入商店配置为True，更新 node_status['shop']=True");
        }

        page.State.ShopRestNodeStateInitialized = false;
        ClearPendingEventOption(page.State);

        page.Context.LogInfo("检测到路线选择页面，按优先级依次点击节点", "activity");

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.RouteSelectionReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var routeRegion = new RelativeRegion(0.656, 0.053, 0.977, 0.908);
        // 帧分类里缓存的节点列表每帧共用；特殊标志写进副本，同一帧重复处理时不会重复追加。
        var nodes = page.Classification.RouteNodes
            .Select(node => new RouteNode(node.FeatureName, node.NodeType, node.Box, []))
            .ToList();

        // Python utils.py:4622：一个普通节点类型特征都没有 → 只剩关底 boss。
        if (nodes.Count == 0)
        {
            page.State.ReachFinalBoss = true;
            page.State.NodeType = "boss";
            // Python utils.py:4631 _maybe_escape_for_engraving_pro_mode(is_final_boss=True)（r.pro-mode）：⚙「刻印专业模式」和
            // ⚙「刷装备刻印」都开启、且是第二个 boss 前时检查目标主战员装备/刻印，接管本帧（达标停止任务 /
            // 不达标点「退出」/ 暂停等人工）就返回 true，放在下面的自动暂停和点 boss 之前。
            if (await MaybeEscapeForEngravingProModeAsync(page, isFinalBoss: true, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            page.Context.LogInfo("检测到最终boss节点，点击进入", "activity");
            // Python utils.py:4638-4650：⚙「第几层boss前自动暂停」≠「不暂停」、能转整数、且 层数 − 1 = 已过关底 boss 数 → 暂停。
            // 有意差异：Python 暂停后不记「已暂停过」，恢复运行时还停在本页会再次暂停；C# 用 PauseRequestedBossLayer 只暂停一次。
            var pauseConfig = page.Context.GetTaskConfig("第几层boss前自动暂停", "不暂停").Trim();
            if (!string.Equals(pauseConfig, "不暂停", StringComparison.Ordinal)
                && int.TryParse(pauseConfig, out var pauseLayer)
                && pauseLayer - 1 == page.State.PassFinalBossCount
                && page.State.PauseRequestedBossLayer != pauseLayer)
            {
                page.Context.LogInfo(
                    $"配置在第{pauseLayer}层 Boss 前暂停（当前已通过{page.State.PassFinalBossCount}层）。",
                    "activity");
                if (page.Context.RequestPause($"第{pauseLayer}层 Boss 前自动暂停"))
                {
                    page.State.PauseRequestedBossLayer = pauseLayer;
                    return true;
                }
            }

            // 实机 2026-12-29：路线图节点会闪（整屏差异 20–24、落点差异 4–23），被拦的点击 8 秒内全部重点成功。
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.815, 0.492),
                    "检测到最终 Boss 节点，点击进入",
                    cancellationToken,
                    animatedPage: true)
                .ConfigureAwait(false);
            return true;
        }

        // Python utils.py:4669-4685：右侧特殊标志（shop、kalei、seal、hard）各自分给图标中心距离最近的节点，
        // 不设距离上限，一个节点可以有多个标志。
        foreach (var specialName in RouteSpecialFeatureNames)
        {
            foreach (var specialBox in FindFeatures(page, specialName, routeRegion))
            {
                var specialX = specialBox.CenterX(page.Frame.Width);
                var specialY = specialBox.CenterY(page.Frame.Height);
                var nearest = nodes
                    .OrderBy(node => Math.Pow(RelativeCenter(node.Box, page).X - specialX, 2)
                                      + Math.Pow(RelativeCenter(node.Box, page).Y - specialY, 2))
                    .First();
                nearest.SpecialFeatures.Add(specialName);
                page.Context.LogInfo($"特殊特征「{specialName}」分配给「{nearest.NodeType}」节点");
            }
        }

        // Python utils.py:4688-4693：层号 = pass_final_boss_count（0 = 第一层，≥ 1 = 第二层）。
        var priority = new ChaosModeConfig(page.Context.Config)
            .GetRoutePriority(page.State.PassFinalBossCount);
        page.Context.LogInfo(
            $"第{page.State.PassFinalBossCount + 1}层路线优先级配置: [{string.Join(", ", priority)}]");
        page.Context.LogInfo(
            "识别到的路线节点: ["
            + string.Join(", ", nodes.Select(node => $"({node.NodeType}, [{string.Join(", ", node.SpecialFeatures)}])"))
            + "]");

        // Python utils.py:4724-4765：先按小地图规划，再用右侧同一位置的节点核对类型和特殊标志；
        // 规划失败、行号超出或核对不一致时按 sort_key 兜底。
        ChaosMapRoutePlan? routePlan = null;
        if (page.Context.FeatureMatcher is not null)
        {
            var mapInfo = ChaosMapRecognizer.Recognize(
                page.Frame,
                page.Context.FeatureMatcher,
                message => page.Context.LogInfo(message),
                MinimapRegion,
                detailLog: message => page.Context.LogDebug(message));
            routePlan = ChaosMapRoutePlanner.FindBestRouteByPriority(mapInfo, priority);
        }

        var chosen = ChoosePlannedRouteNode(nodes, routePlan, page)
                     ?? SelectVisibleRouteNode(nodes, priority, page);

        var center = RelativeCenter(chosen.Box, page);
        var clickX = center.X - 0.095;
        var clickY = center.Y - 0.0065;
        page.State.NodeType = chosen.NodeType;
        page.Context.LogInfo($"更新 node_type 为「{chosen.NodeType}」");
        page.State.PendingEventLanding = string.Equals(chosen.NodeType, "事件", StringComparison.Ordinal);
        page.Context.LogInfo(
            $"点击{chosen.NodeType}节点（特殊特征: [{string.Join(", ", chosen.SpecialFeatures)}]，位置: {clickX:0.000}, {clickY:0.000}）",
            "activity");
        await ClickPointAsync(
                page,
                new RelativePoint(clickX, clickY),
                $"选择{chosen.NodeType}节点",
                cancellationToken,
                animatedPage: true)
            .ConfigureAwait(false);
        return true;
    }

    private static RouteNode SelectVisibleRouteNode(
        IReadOnlyList<RouteNode> nodes,
        IReadOnlyList<string> priority,
        ChaosModePage page)
    {
        var priorityIndex = priority
            .Select((nodeType, index) => new { nodeType, index })
            .GroupBy(item => item.nodeType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().index, StringComparer.Ordinal);
        var specialPriorities = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["shop"] = -1,
            ["kalei"] = -1,
            ["seal"] = -1,
            ["hard"] = 1
        };
        var shopRank = priorityIndex.GetValueOrDefault("商店", -1);

        return nodes
            .OrderBy(node =>
            {
                var hasShop = node.SpecialFeatures.Contains("shop", StringComparer.Ordinal);
                var shopPriority = shopRank < 0 ? (hasShop ? 0 : 1) : 1;
                var typePriority = shopRank >= 0 && hasShop
                    ? shopRank
                    : priorityIndex.GetValueOrDefault(node.NodeType, priority.Count);
                if (node.NodeType == "结算")
                {
                    typePriority = priority.Count + 1;
                }

                var specialPriority = node.SpecialFeatures
                    .Select(name => specialPriorities.GetValueOrDefault(name, 0))
                    .DefaultIfEmpty(0)
                    .Min();
                var center = RelativeCenter(node.Box, page);
                return (shopPriority, typePriority, specialPriority, center.Y, center.X);
            })
            .First();
    }

    private static (double X, double Y) RelativeCenter(FeatureBox box, ChaosModePage page)
        => (box.CenterX(page.Frame.Width), box.CenterY(page.Frame.Height));
    // Python handle_save_target_member (utils_chaos.py:706)：从主界面进入信息统计页面。
    private async ValueTask<bool> HandleSaveTargetMemberAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var targetName = page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
        if (targetName.Length == 0
            || page.State.SaveTargetMember
            || _targetMemberArchiveFlow.IsActive)
        {
            return false;
        }

        // Python utils_chaos.py:708：生命值读成 0%（如 0/100）也当作不是主界面。
        if (GetCurrentHpPercent(page) is not > 0)
        {
            return false;
        }

        _targetMemberArchiveFlow.BeginOpeningStatistics(DateTimeOffset.UtcNow);
        page.Context.LogInfo($"前往获取刷存档主战员「{targetName}」头像特征", "activity");
        await ClickPointAsync(
                page,
                new RelativePoint(0.182, 0.081),
                "打开信息统计页面",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // 启动时如果游戏已经停在主战员信息页，可直接恢复头像捕获，不必强制回首页重进。
    private async ValueTask<bool> HandleResumeTargetMemberArchiveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        if (state.SaveTargetMember
            || _targetMemberArchiveFlow.IsActive
            || !LooksLikeTargetMemberListPage(page))
        {
            return false;
        }

        if (page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim().Length == 0)
        {
            return false;
        }

        _targetMemberArchiveFlow.BeginCapturingMemberList(DateTimeOffset.UtcNow);
        page.Context.LogInfo("检测到主战员信息页，恢复主战员头像捕获。", "activity");
        return await HandleTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
    }

    private static bool LooksLikeTargetMemberListPage(ChaosModePage page)
    {
        var topLines = FindOcrBoxes(page, new RelativeRegion(0, 0, 1, 0.25));
        var hasMainMember = topLines.Any(line =>
            line.Text.Contains("主战员", StringComparison.Ordinal)
            || line.Text.Contains("主戰員", StringComparison.Ordinal));
        var hasCompanion = topLines.Any(line =>
            line.Text.Contains("辅战员", StringComparison.Ordinal)
            || line.Text.Contains("輔戰員", StringComparison.Ordinal)
            || line.Text.Contains("辅助员", StringComparison.Ordinal)
            || line.Text.Contains("輔助員", StringComparison.Ordinal));
        var hasDestiny = topLines.Any(line =>
            line.Text.Contains("命运", StringComparison.Ordinal)
            || line.Text.Contains("命運", StringComparison.Ordinal));
        var hasSetBonus = topLines.Any(line =>
            line.Text.Contains("套装效果", StringComparison.Ordinal)
            || line.Text.Contains("套裝效果", StringComparison.Ordinal));
        return hasMainMember && (hasCompanion || hasDestiny || hasSetBonus);
    }

    /// <summary>
    /// Python utils_chaos.py:608-613：信息统计页面左侧的 memberinfo / memberinfo2，两个都找到时取相似度最高的。
    /// </summary>
    private static FeatureBox? FindTargetMemberInfoFeature(ChaosModePage page)
    {
        var region = new RelativeRegion(0.005, 0.018, 0.080, 0.343);
        return new[] { "memberinfo", "memberinfo2" }
            .Select(name => FindFeatureOne(page, name, region))
            .Where(feature => feature is not null)
            .OrderByDescending(feature => feature!.Confidence)
            .FirstOrDefault();
    }

    /// <summary>
    /// Python #17 不看是否已从 #3 进来：画面上出现 memberinfo 就处理信息统计页面。
    /// C# 只在本次任务还没取到头像（<see cref="ChaosRunState.SaveTargetMember"/> = false）时接手（有意差异：
    /// 已有头像时不因手动打开信息统计页面重复截取）。
    /// </summary>
    private static bool ShouldEnterTargetMemberArchive(ChaosModePage page)
        => !page.State.SaveTargetMember && FindTargetMemberInfoFeature(page) is not null;

    // Python handle_archive_target_member (utils_chaos.py:606)：保存目标主战员运行时头像特征。
    private async ValueTask<bool> HandleTargetMemberArchiveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!_targetMemberArchiveFlow.IsActive)
        {
            if (!ShouldEnterTargetMemberArchive(page))
            {
                return false;
            }

            _targetMemberArchiveFlow.BeginOpeningStatistics(DateTimeOffset.UtcNow);
            page.Context.LogInfo("检测到信息统计页面，接手刷存档主战员头像处理。", "activity");
        }

        var targetName = page.Context.GetTaskConfig("刷存档主战员", string.Empty).Trim();
        if (targetName.Length == 0
            && _targetMemberArchiveFlow.Phase != TargetMemberArchivePhase.ClosingStatistics)
        {
            // Python utils_chaos.py:624-628：没配置刷存档主战员时只关闭页面，不写 save_target_member。
            // 还没进到信息统计页面（看不到 memberinfo、也不是主战员列表）时不点关闭，直接退出流程。
            if (_targetMemberArchiveFlow.Phase == TargetMemberArchivePhase.OpeningStatistics
                && FindTargetMemberInfoFeature(page) is null)
            {
                _targetMemberArchiveFlow.Fail();
                page.Context.LogInfo("刷存档主战员为空，已退出主战员头像捕获。", "warning");
                return false;
            }

            page.Context.LogInfo("未配置刷存档主战员，关闭信息统计页面。", "activity");
            await CloseTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
            _targetMemberArchiveFlow.BeginClosingStatistics(DateTimeOffset.UtcNow);
            return true;
        }

        if (_targetMemberArchiveFlow.Phase == TargetMemberArchivePhase.OpeningStatistics)
        {
            var memberInfo = FindTargetMemberInfoFeature(page);
            if (memberInfo is null)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_targetMemberArchiveFlow.HasTimedOut(now))
                {
                    return true;
                }

                page.Context.LogInfo(
                    $"等待信息统计页面超时（{_targetMemberArchiveFlow.Elapsed(now).TotalSeconds:0.0}秒），已取消本次头像捕获。",
                    "warning");
                _targetMemberArchiveFlow.Fail();
                return true;
            }

            page.Context.LogInfo(
                $"检测到信息统计页面，点击「{memberInfo.FeatureName}」，相似度={memberInfo.Confidence:0.0000}",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(memberInfo.CenterX(page.Frame.Width), memberInfo.CenterY(page.Frame.Height)),
                    "打开主战员信息",
                    cancellationToken)
                .ConfigureAwait(false);
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.201, 0.056),
                    "切换到主战员列表",
                    cancellationToken)
                .ConfigureAwait(false);
            _targetMemberArchiveFlow.BeginCapturingMemberList(DateTimeOffset.UtcNow);
            return true;
        }

        if (_targetMemberArchiveFlow.Phase == TargetMemberArchivePhase.ClosingStatistics)
        {
            if (!LooksLikeTargetMemberListPage(page))
            {
                _targetMemberArchiveFlow.Complete();
                page.Context.LogInfo("信息统计页面已关闭，继续执行后续页面。", "activity");
                return await HandlePageAsync(page, cancellationToken).ConfigureAwait(false);
            }

            var closeNow = DateTimeOffset.UtcNow;
            if (!_targetMemberArchiveFlow.HasTimedOut(closeNow))
            {
                return true;
            }

            page.Context.LogInfo("关闭信息统计页面超时，继续尝试关闭。", "warning");
            _targetMemberArchiveFlow.BeginClosingStatistics(closeNow);
            await CloseTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (_targetMemberArchiveFlow.Phase != TargetMemberArchivePhase.CapturingMemberList)
        {
            _targetMemberArchiveFlow.Fail();
            return true;
        }

        var memberRegions = new[]
        {
            new FeatureSearchRegion(0.233, 0.151, 0.301, 0.269),
            new FeatureSearchRegion(0.502, 0.151, 0.570, 0.269),
            new FeatureSearchRegion(0.780, 0.151, 0.848, 0.269)
        };
        var cachedTarget = FindFeatureOne(
            page,
            "target_member",
            new RelativeRegion(0.233, 0.151, 0.848, 0.269),
            0.72);
        if (cachedTarget is not null)
        {
            var targetX = cachedTarget.CenterX(page.Frame.Width);
            var targetY = cachedTarget.CenterY(page.Frame.Height);
            var cachedIndex = Enumerable.Range(0, memberRegions.Length)
                .OrderBy(index =>
                {
                    var region = memberRegions[index];
                    var centerX = (region.Left + region.Right) / 2d;
                    var centerY = (region.Top + region.Bottom) / 2d;
                    return Math.Pow(centerX - targetX, 2) + Math.Pow(centerY - targetY, 2);
                })
                .First();
            page.State.SaveTargetMember = true;
            page.Context.LogInfo(
                $"缓存头像匹配到第{cachedIndex + 1}号主战员，相似度={cachedTarget.Confidence:0.0000}，跳过文字识别。",
                "activity");
            await CloseTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
            _targetMemberArchiveFlow.BeginClosingStatistics(DateTimeOffset.UtcNow);
            return true;
        }

        var namePoints = new[]
        {
            (X: 0.159, Y: 0.368),
            (X: 0.432, Y: 0.368),
            (X: 0.705, Y: 0.369)
        };
        var memberNames = namePoints
            .Select(point => FindBoxAtPoint(page, point.X, point.Y)?.Text.Trim() ?? string.Empty)
            .ToArray();
        if (memberNames.All(string.IsNullOrWhiteSpace))
        {
            var now = DateTimeOffset.UtcNow;
            if (!_targetMemberArchiveFlow.HasTimedOut(now))
            {
                return true;
            }

            // Python 读到三个空名字即「三个主战员均未命中」，同样写 save_target_member = True（utils_chaos.py:698-700）。
            page.Context.LogInfo(
                $"等待主战员列表超时（{_targetMemberArchiveFlow.Elapsed(now).TotalSeconds:0.0}秒），三个主战员均未命中刷存档主战员「{targetName}」，本次任务不再获取头像。",
                "warning");
            page.State.SaveTargetMember = true;
            await CloseTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
            _targetMemberArchiveFlow.BeginClosingStatistics(DateTimeOffset.UtcNow);
            return true;
        }

        page.Context.LogInfo($"信息统计页面主战员：{string.Join(" / ", memberNames)}");
        var targetIndex = Array.FindIndex(
            memberNames,
            name => name.Length > 0
                    && (name.Contains(targetName, StringComparison.Ordinal)
                        || targetName.Contains(name, StringComparison.Ordinal)));
        var matcher = page.Context.FeatureMatcher;
        if (targetIndex < 0 || matcher is not IRuntimeFeatureMatcher runtimeMatcher)
        {
            page.Context.LogInfo(
                targetIndex < 0
                    ? $"三个主战员均未命中刷存档主战员「{targetName}」，本次任务不再获取头像。"
                    : "当前特征匹配器不支持运行时模板，无法保存目标主战员头像。",
                "warning");
            // Python utils_chaos.py:698-700：没命中也写 save_target_member = True，#3 本次任务不会再打开信息统计页面。
            page.State.SaveTargetMember = true;
            await CloseTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
            _targetMemberArchiveFlow.BeginClosingStatistics(DateTimeOffset.UtcNow);
            return true;
        }

        var savedTemplates = new Dictionary<string, RuntimeFeatureTemplate>(StringComparer.Ordinal);
        foreach (var runtimeFeature in TargetMemberAvatarCatalog.Features)
        {
            var savedTemplate = runtimeMatcher.RegisterRuntimeTemplate(
                runtimeFeature.Name,
                page.Frame,
                memberRegions[targetIndex],
                runtimeFeature.TargetRegion ?? memberRegions[targetIndex]);
            savedTemplates[runtimeFeature.Name] = savedTemplate;
        }

        try
        {
            page.Context.RuntimeFeatureTemplates?.SaveBundle(savedTemplates);
        }
        catch (Exception exception)
        {
            page.Context.LogInfo(
                $"主战员头像变体保存失败：{exception.Message}",
                "warning");
        }

        page.State.SaveTargetMember = true;
        page.Context.LogInfo(
            $"已保存刷存档主战员「{targetName}」头像特征，绑定第{targetIndex + 1}号主战员。",
            "activity");
        await CloseTargetMemberArchiveAsync(page, cancellationToken).ConfigureAwait(false);
        _targetMemberArchiveFlow.BeginClosingStatistics(DateTimeOffset.UtcNow);
        return true;
    }

    private static ValueTask CloseTargetMemberArchiveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
        => ClickPointAsync(
            page,
            new RelativePoint(0.960, 0.054),
            "关闭信息统计页面",
            cancellationToken);
    // Python handle_equipment (utils.py:3193)：装备选择/安装界面。按装备位优先级 + 品质选择，遵守独特装备规则，
    // 获得装备页面检查混沌装备不符重开，并维护目标主战员的装备位记录。
    // 刻印分支（刷装备刻印 / 装备刻印优先级 / 刻印专业模式）在 HandleEquipmentInstallAsync 里，规则见 ChaosEngravingLogic。
    // C# 在 Python 之外多了选人后的确认等待、候选点击后的过渡等待（EquipmentChoice* / EquipmentInstall* 状态）。
    private static async ValueTask<bool> HandleEquipmentAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var title = FindBoxAtPoint(page, 0.499, 0.126);
        var hasEquipmentTitle = title is not null && MatchesAny(page, title, "装备");
        var isInstallPage = IsEquipmentInstallPage(page);
        if (!hasEquipmentTitle && !isInstallPage)
        {
            return false;
        }

        if (page.State.EquipmentChoiceConfirmAwaitingAllocation)
        {
            if (!isInstallPage)
            {
                var recoveryAfterFrames = GetActionRecoveryWaitFrames(page);
                if (page.FrameSequence - page.State.EquipmentChoiceConfirmFrameSequence
                    < recoveryAfterFrames)
                {
                    page.Context.LogDebug("装备选择已确认，等待安装或主战员分配页面。");
                    return true;
                }

                page.Context.LogInfo(
                    $"装备选择确认后连续 {recoveryAfterFrames} 帧未进入后续页面，释放等待状态并重新识别。",
                    "warning");
                page.State.EquipmentChoiceConfirmAwaitingAllocation = false;
                page.State.EquipmentChoiceConfirmFrameSequence = 0;
                page.State.ResetRecognitionMiss(EquipmentInstallTransitionActionKey);
                return false;
            }

            page.State.EquipmentChoiceConfirmAwaitingAllocation = false;
            page.State.EquipmentChoiceConfirmFrameSequence = 0;
            page.State.ResetRecognitionMiss(EquipmentInstallTransitionActionKey);
        }

        if (page.State.EquipmentChoiceAwaitingInstall && isInstallPage)
        {
            page.State.EquipmentChoiceAwaitingInstall = false;
            page.State.ResetRecognitionMiss(EquipmentInstallTransitionActionKey);
        }
        else if (page.State.EquipmentChoiceAwaitingInstall
                 && IsEquipmentChoiceConfirmPage(page))
        {
            var confirmBox = FindFooterConfirmBox(page);
            if (confirmBox is null)
            {
                return false;
            }

            page.Context.LogInfo(
                "装备已选中，点击本页确认进入后续安装或主战员分配。",
                "activity");
            await ClickTextAsync(page, confirmBox, "确认装备选择", cancellationToken)
                .ConfigureAwait(false);
            page.State.EquipmentChoiceAwaitingInstall = false;
            page.State.EquipmentChoiceConfirmAwaitingAllocation = true;
            page.State.EquipmentChoiceConfirmFrameSequence = page.FrameSequence;
            page.State.ResetRecognitionMiss(EquipmentInstallTransitionActionKey);
            return true;
        }
        else if (page.State.EquipmentChoiceAwaitingInstall)
        {
            var waitRounds = Math.Clamp(
                page.Context.GetTaskConfig(
                    ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
                    2),
                1,
                10);
            var missCount = page.State.IncrementRecognitionMiss(
                EquipmentInstallTransitionActionKey);
            if (missCount < waitRounds)
            {
                page.Context.LogDebug(
                    $"装备候选已点击，等待安装页 {missCount}/{waitRounds} 帧。");
                return false;
            }

            var ocrEvidence = string.Join(
                " | ",
                page.Recognized.Lines.Select(line =>
                    $"{line.Text}@{(line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width:0.000},{(line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height:0.000}"));
            page.Context.LogInfo(
                $"装备流程无法推进：帧 #{page.FrameSequence}，候选已点击但未识别到后续页面或确认页。"
                + $" awaitingInstall={page.State.EquipmentChoiceAwaitingInstall}，"
                + $" awaitingConfirm={page.State.EquipmentInstallAwaitingConfirm}，"
                + $" bossReward={page.State.BossEquipmentRewardAwaitingAllocation}，"
                + $" isInstallPage={isInstallPage}，confirmPage={IsEquipmentChoiceConfirmPage(page)}，"
                + $" OCR={ocrEvidence}",
                "error");
            page.State.EquipmentChoiceAwaitingInstall = false;
            page.State.ResetRecognitionMiss(EquipmentInstallTransitionActionKey);
            page.Context.LogInfo(
                "等待装备后续页面超时，下一帧重新识别装备候选。",
                "warning");
            return false;
        }

        page.Context.LogInfo("检测到装备页面。", "activity");

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.EquipmentChoiceReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (isInstallPage)
        {
            return await HandleEquipmentInstallAsync(page, cancellationToken).ConfigureAwait(false);
        }

        return await HandleEquipmentChoiceAsync(page, cancellationToken).ConfigureAwait(false);
    }

    private void ObserveEquipmentInstallLifecycle(ChaosModePage page)
    {
        if (!page.State.EquipmentInstallAwaitingConfirm)
        {
            ForgetTeammateEquipmentAfterLeavingInstallPage(page);
            ForgetTargetInstallDecisionAfterLeavingInstallPage(page);
            return;
        }

        var route = _frameRouter.Resolve(page);
        if (route is null || string.Equals(route.Id, "equipment", StringComparison.Ordinal))
        {
            return;
        }

        page.Context.LogDebug(
            $"装备安装页已离开，结束本次确认等待。帧 #{page.FrameSequence}，路由={route.Id}。");
        CompleteEquipmentInstallAttempt(page, installed: true);
        page.State.BossEquipmentRewardAwaitingAllocation = false;
    }

    private static void BeginEquipmentInstallConfirmation(ChaosModePage page)
    {
        page.State.EquipmentInstallAwaitingConfirm = true;
        page.State.EquipmentInstallMemberClickedFrameSequence = page.FrameSequence;
        page.State.EquipmentInstallConfirmClickedFrameSequence = 0;
        page.State.EquipmentInstallConfirmAttempts = 0;
        page.State.ResetRecognitionMiss(EquipmentInstallConfirmWaitActionKey);
    }

    private static void BeginEquipmentInstallAttempt(
        ChaosModePage page,
        int slot,
        ChaosEquipmentCandidate candidate,
        string recordedDescription)
    {
        page.State.PendingEquipmentInstall = new EquipmentPendingInstall(
            slot,
            candidate.Name,
            recordedDescription,
            candidate.Quality,
            page.State.EquipmentNames[slot],
            page.State.EquipmentDescriptions[slot],
            page.State.EquipmentQualities[slot]);
        page.State.EquipmentNames[slot] = candidate.Name;
        page.State.EquipmentDescriptions[slot] = recordedDescription;
        page.State.EquipmentQualities[slot] = candidate.Quality;
        BeginEquipmentInstallConfirmation(page);
    }

    private static void CompleteEquipmentInstallAttempt(ChaosModePage page, bool installed)
    {
        EndTeammateEquipmentAttempt(page, installed);
        EndTargetInstallAttempt(page, installed);
        if (!installed && page.State.PendingEquipmentInstall is { } pending)
        {
            page.State.EquipmentNames[pending.Slot] = pending.PreviousName;
            page.State.EquipmentDescriptions[pending.Slot] = pending.PreviousDescription;
            page.State.EquipmentQualities[pending.Slot] = pending.PreviousQuality;
        }

        page.State.PendingEquipmentInstall = null;
        page.State.EquipmentInstallAwaitingConfirm = false;
        page.State.EquipmentInstallMemberClickedFrameSequence = 0;
        page.State.EquipmentInstallConfirmClickedFrameSequence = 0;
        page.State.EquipmentInstallConfirmAttempts = 0;
        page.State.ResetRecognitionMiss(EquipmentInstallConfirmWaitActionKey);
    }

    private static async ValueTask<bool> HandleEquipmentInstallAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        page.Context.LogInfo("检测到安装装备界面。", "activity");
        if (page.State.EquipmentInstallAwaitingConfirm)
        {
            if (page.State.EquipmentInstallConfirmAttempts > 0)
            {
                if (page.FrameSequence <= page.State.EquipmentInstallConfirmClickedFrameSequence)
                {
                    page.Context.LogDebug(
                        $"忽略确认点击前的旧帧 #{page.FrameSequence}，上次确认帧 #{page.State.EquipmentInstallConfirmClickedFrameSequence}。");
                    return true;
                }

                // Give the install animation more time than the generic recovery window: the
                // page stayed up for 5 frames and the code re-clicked 确认 on a screen that was
                // already switching.
                var recoveryAfterFrames = Math.Max(
                    GetActionRecoveryWaitFrames(page),
                    EquipmentConfirmRetryFrames);
                if (page.FrameSequence - page.State.EquipmentInstallConfirmClickedFrameSequence
                    < recoveryAfterFrames)
                {
                    page.Context.LogDebug(
                        $"安装装备确认已发送，等待页面变化或自动恢复。帧 #{page.FrameSequence}。");
                    return true;
                }

                if (page.State.EquipmentInstallConfirmAttempts >= MaxEquipmentConfirmAttempts)
                {
                    page.Context.LogInfo(
                        $"安装装备确认已尝试 {page.State.EquipmentInstallConfirmAttempts} 次仍未离开当前页，回退本次装备记录并重新选择主战员。",
                        "warning");
                    CompleteEquipmentInstallAttempt(page, installed: false);
                    page.State.BossEquipmentRewardAwaitingAllocation = false;
                    return true;
                }

                page.Context.LogInfo(
                    $"安装装备确认后连续 {recoveryAfterFrames} 帧未离开当前页，释放本次确认状态并重新点击确认。",
                    "warning");
                page.State.EquipmentInstallConfirmAttempts = 0;
                page.State.EquipmentInstallConfirmClickedFrameSequence = 0;
            }

            var waitRounds = Math.Clamp(
                page.Context.GetTaskConfig(
                    ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
                    2),
                1,
                10);
            var confirmBox = FindFooterConfirmBox(page);
            if (confirmBox is null)
            {
                var missCount = page.State.IncrementRecognitionMiss(
                    EquipmentInstallConfirmWaitActionKey);
                if (missCount < waitRounds)
                {
                    page.Context.LogDebug(
                        $"主战员已选择，等待确认按钮 {missCount}/{waitRounds} 帧。");
                    return true;
                }

                page.Context.LogInfo(
                    $"安装装备确认等待超时，回退本次装备记录并重新选择主战员。等待帧数={missCount}/{waitRounds}。",
                    "warning");
                CompleteEquipmentInstallAttempt(page, installed: false);
                page.State.BossEquipmentRewardAwaitingAllocation = false;
                return true;
            }

            if (page.State.EquipmentInstallConfirmAttempts == 0
                && page.FrameSequence <= page.State.EquipmentInstallMemberClickedFrameSequence)
            {
                page.Context.LogDebug(
                    $"安装装备确认等待点击后的新帧。当前帧 #{page.FrameSequence}，选人帧 #{page.State.EquipmentInstallMemberClickedFrameSequence}。");
                return true;
            }


            // Grey means no member is selected. Clicking it did nothing and the following
            // frames logged "确认后连续 N 帧未离开" until the run stalled.
            var confirmState = FindFooterConfirmButtonState(page);
            if (confirmState.State == ConfirmButtonState.Disabled)
            {
                // 批次 W5：刷存档主战员那一行也一样，点人后第一帧灰色先再等一帧（实机 00:11:20–24 画面滞后）。
                if (ShouldWaitForTeammateConfirm(page) || ShouldWaitForTargetMemberConfirm(page))
                {
                    return true;
                }

                page.Context.LogInfo(
                    "安装装备确认按钮为灰色（未选中主战员），回到选人重新选择。",
                    "warning");
                CompleteEquipmentInstallAttempt(page, installed: false);
                return true;
            }

            await ClickFooterConfirmAsync(
                    page,
                    confirmBox,
                    "安装装备确认",
                    cancellationToken)
                .ConfigureAwait(false);
            if (page.State.LastClickBlocked)
            {
                page.Context.LogInfo(
                    "安装装备确认点击被画面校验拦下，本次不计入确认尝试，等待下一帧。",
                    "warning");
                return true;
            }

            page.State.EquipmentInstallConfirmAttempts++;
            page.State.EquipmentInstallConfirmClickedFrameSequence = page.FrameSequence;
            page.State.ResetRecognitionMiss(EquipmentInstallConfirmWaitActionKey);
            page.State.BossEquipmentRewardAwaitingAllocation = false;
            return true;
        }

        // Python handle_equipment (utils.py:3205-3264)：底部文字里取第一个含「取消」、第一个含「购买」、第一个整段都是数字的（价格）；
        // 「取消」「购买」都有就是德朗商店点开装备后的购买装备页面，否则是白拿装备的获得装备页面。
        var purchaseBottomBoxes = FindOcrBoxes(page, new RelativeRegion(0.013, 0.881, 0.992, 0.994))
            .Where(line => line.Text.Trim().Length > 0)
            .ToArray();
        var cancelBox = purchaseBottomBoxes.FirstOrDefault(line => ContainsAny(page, line, "取消"));
        var purchaseBox = purchaseBottomBoxes.FirstOrDefault(line => ContainsAny(page, line, "购买"));
        var priceBox = purchaseBottomBoxes.FirstOrDefault(line => Regex.IsMatch(line.Text.Trim(), @"^\d+$"));
        var isPurchasePage = cancelBox is not null && purchaseBox is not null;
        int? equipmentPrice = null;
        var currentCredit = 0;
        if (isPurchasePage)
        {
            OnEquipmentPurchasePageOpened(page);
            equipmentPrice = priceBox is null ? null : ParseDiscountedPrice(priceBox.Text);
            currentCredit = GetCurrentCredit(page);
            page.Context.LogInfo(
                $"购买装备页面: 当前信用点={currentCredit}，OCR价格=「{priceBox?.Text ?? string.Empty}」，"
                + $"实际价格={(equipmentPrice is int known ? known.ToString(System.Globalization.CultureInfo.InvariantCulture) : "未知")}");
            if (equipmentPrice is null)
            {
                page.Context.LogInfo("购买装备页面未识别到价格，按价格低于当前信用点继续购买");
            }
            else if (equipmentPrice.Value > currentCredit)
            {
                page.Context.LogInfo($"装备价格{equipmentPrice}大于当前信用点{currentCredit}，点击「取消」", "activity");
                await ClickTextAsync(page, cancelBox!, "取消购买装备", cancellationToken).ConfigureAwait(false);
                return true;
            }

            // Python utils.py:3252-3264：⚙「刷装备刻印」开启时，信用点低于 ⚙「刷装备刻印信用点下限」（> 0）就不评估，点「取消」。
            if (IsEquipmentEngravingEnabled(page))
            {
                var creditFloor = EngravingCreditFloor(page);
                if (creditFloor > 0 && currentCredit < creditFloor)
                {
                    page.Context.LogInfo(
                        $"刷装备刻印: 当前信用点{currentCredit}低于下限{creditFloor}，跳过本次购买评估，点击「取消」",
                        "activity");
                    await ClickTextAsync(page, cancelBox!, "刷装备刻印：信用点低于下限，取消购买装备", cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                }
            }
        }

        // Python utils.py:3269-3277：底部按钮（右下角区域、非空）全是「提炼」时直接提炼，
        // 之后弹出的「以信用点接收」由 refine-equipment-credit 路由处理。
        var bottomButtons = FindOcrBoxes(page, new RelativeRegion(0.563, 0.881, 0.998, 0.997))
            .Where(line => line.Text.Trim().Length > 0)
            .ToArray();
        var refineBoxes = bottomButtons
            .Where(line => ContainsAny(page, line, "提炼"))
            .ToArray();
        if (refineBoxes.Length > 0 && refineBoxes.Length == bottomButtons.Length)
        {
            page.Context.LogInfo("安装装备界面只有提炼按钮，直接点击提炼。", "activity");
            await ClickTextAsync(page, refineBoxes[0], "提炼装备", cancellationToken).ConfigureAwait(false);
            page.State.BossEquipmentRewardAwaitingAllocation = false;
            return true;
        }

        var candidate = ReadEquipmentCandidate(
            page,
            new RelativeRegion(0.217, 0.379, 0.469, 0.436),
            new RelativeRegion(0.188, 0.444, 0.323, 0.489),
            new RelativeRegion(0.179, 0.492, 0.542, 0.668),
            0.756,
            0.5);
        if (candidate is null)
        {
            // The install page's name/type text can be missing from the recognition taken
            // while the page was still animating. Without a forced refresh the loop keeps
            // reusing that miss (mae < 5) and the run sits on this page forever, which is
            // exactly what "卡在安装装备页" looked like.
            var candidateMiss = page.State.IncrementRecognitionMiss(
                EquipmentInstallCandidateMissKey);
            page.Context.LogInfo(
                $"未能识别待安装装备的名称或类型，等待下一帧重新识别（已请求强制刷新，{candidateMiss}/{EquipmentInstallCandidateMissLimit}）。",
                "warning");
            if (isPurchasePage)
            {
                page.Context.LogInfo("购买装备无法识别装备信息，点击「取消」", "activity");
                await ClickTextAsync(page, cancelBox!, "取消购买装备", cancellationToken).ConfigureAwait(false);
                return true;
            }

            // 有意差异（C# 既有兜底）：Python 获得装备页面认不出装备时一直返回 False 等待；
            // C# 连续 5 帧认不出就提炼本次装备，避免停在本页。
            if (candidateMiss >= EquipmentInstallCandidateMissLimit)
            {
                page.State.ResetRecognitionMiss(EquipmentInstallCandidateMissKey);
                var bailoutRefine = FindRefineBox(page);
                if (bailoutRefine is not null)
                {
                    page.Context.LogInfo(
                        "多次无法识别待安装装备，改为提炼本次装备，避免停在本页。",
                        "warning");
                    await ClickTextAsync(
                            page,
                            bailoutRefine,
                            "无法识别装备，点击提炼",
                            cancellationToken)
                        .ConfigureAwait(false);
                    page.State.BossEquipmentRewardAwaitingAllocation = false;
                    return true;
                }
            }

            return false;
        }

        page.State.ResetRecognitionMiss(EquipmentInstallCandidateMissKey);
        page.Context.LogInfo($"待安装装备描述: 「{candidate.Description}」");
        var memberTags = FindMemberLevelTags(page, new RelativeRegion(0.609, 0.290, 0.652, 0.789));
        var targetMemberIndex = FindTargetMemberIndex(
            page,
            memberTags,
            new RelativeRegion(0.607, 0.192, 0.739, 0.856),
            "target_member_tiny");
        var tracksTargetMember = TracksTargetMember(page);
        // Python utils.py:3309：跟踪刷存档主战员时目标 = 认出的那一行（可能为空）；不跟踪时取第 1 个主战员。
        int? preferredMemberIndex = tracksTargetMember
            ? targetMemberIndex
            : memberTags.Count > 0 ? 0 : null;
        if (tracksTargetMember && targetMemberIndex is null && memberTags.Count > 0)
        {
            page.Context.LogInfo(
                "未识别到刷存档主战员头像，不会把第1号主战员当作刷存档目标。",
                "warning");
        }

        var catalog = ChaosEquipmentCatalog.Default;
        var slot = candidate.Slot;
        var (currentName, _) = CurrentEquipmentForSlot(page, slot);
        var currentQuality = page.State.EquipmentQualities[slot];
        var shouldInstall = false;
        var installReason = "未找到目标主战员";

        // Python utils.py:3317-3336（r.engraving.2 ②）：购买页取商店点开商品时记下的角标结论（获得页 = 未知），
        // 再用描述里的刻印图标兜底；读 ⚙「装备刻印优先级」。结果供刻印规则和装上后的槽位描述使用。
        var shopBadge = isPurchasePage ? page.State.ShopOpenedHasEngraving : null;
        var candidateHasEngraving = ChaosEngravingLogic.ResolveCandidateEngravingFlag(shopBadge, candidate.Description);
        if (candidateHasEngraving == true && shopBadge != true)
        {
            page.Context.LogInfo(
                $"待选装备描述里检测到刻印图标，判定为自带刻印（角标信息={(shopBadge is null ? "None" : shopBadge.Value ? "True" : "False")}）");
        }

        var engravingKeywords = EngravingKeywords(page);
        var candidateUnique = ChaosEquipmentLogic.CandidateIsUnique(candidate, catalog);
        if (candidateUnique)
        {
            page.Context.LogInfo($"待安装装备「{candidate.Name}」是独特装备");
        }

        if (!isPurchasePage)
        {
            // r.chaos-equipment：混沌系列装备只由怪物（章鱼）掉落，只在获得装备页面检查，购买装备页面不查。
            // 和 Python 一样在下面按实时颜色刷新装备位之前调用，用的是上一次留下的装备位记录。
            CheckChaosEquipmentDrop(page, candidate.OcrName);
        }

        // 批次 W5（实机 2026-12-29 00:11:20–24）：刚决定装给这一行、点了人但没确认成功又回到选人时，沿用点击前的决定：
        // 不再按实时颜色刷新装备位（选中高亮会把该行的装备位取色变成「传说」），也不重新判定品质。
        var reusedInstall = TryReuseTargetInstallDecision(page, candidate, preferredMemberIndex, isPurchasePage);
        if (reusedInstall is not null)
        {
            candidate = candidate with
            {
                Priority = reusedInstall.Priority,
                Rank = reusedInstall.Rank,
                Name = reusedInstall.CandidateName
            };
            currentName = reusedInstall.CurrentName;
            currentQuality = reusedInstall.CurrentQuality;
            shouldInstall = true;
            installReason = reusedInstall.Reason;
        }

        if (preferredMemberIndex is int preferredIndex && reusedInstall is null)
        {
            RefreshTargetEquipmentSlots(page, memberTags[preferredIndex]);

            // 装备位按实时颜色刷新后，重新计算候选装备实际生效的优先级：独特装备限制依赖目标主战员当前装着什么。
            var effectivePriority = EffectiveEquipmentPriority(page, slot);
            if (!effectivePriority.SequenceEqual(candidate.Priority, StringComparer.Ordinal))
            {
                var (canonicalName, effectiveRank) = ChaosEquipmentLogic.MatchEquipmentName(
                    candidate.OcrName,
                    effectivePriority);
                candidate = candidate with
                {
                    Priority = effectivePriority,
                    Rank = effectiveRank,
                    Name = canonicalName ?? candidate.OcrName
                };
            }

            (currentName, _) = CurrentEquipmentForSlot(page, slot);
            currentQuality = page.State.EquipmentQualities[slot];
            if (IsEquipmentEngravingEnabled(page))
            {
                // Python utils.py:3372-3384 r.engraving：刷装备刻印模式整体改用「是否推进目标名+目标刻印进展」，
                // 目标名 = 该位生效优先级，不再比优先级 + 品质（独特装备限制仍在下面统一处理）。
                var decision = ChaosEngravingLogic.ShouldAssignToTargetMember(
                    currentName,
                    page.State.EquipmentDescriptions[slot],
                    candidate.Name,
                    candidate.Description,
                    candidate.Priority,
                    engravingKeywords,
                    candidateHasEngraving);
                shouldInstall = decision.ShouldInstall;
                installReason = decision.Reason;
            }
            else
            {
                var decision = ChaosEquipmentLogic.DecideInstall(currentName, currentQuality, candidate);
                // 用户 2026-12-31：开着「不需要的装备分给队友」时只有命中装备N号位优先级的才给刷存档主战员。
                // 认不出刷存档主战员（targetMemberIndex 为空）时分不了队友，照旧。
                if (!isPurchasePage && targetMemberIndex is not null && IsUnneededEquipmentToTeammateEnabled(page))
                {
                    decision = ChaosEquipmentLogic.RequirePriorityMatch(
                        decision,
                        candidate,
                        ChaosEquipmentLogic.RawPriority(RawEquipmentPriorities(page), slot));
                }

                shouldInstall = decision.ShouldInstall;
                installReason = decision.Reason;
            }

            // r.unique-equipment（所有模式）：1/2/3号位一共只能装备一件独特装备；配置了独特装备时，未配置的独特装备不占名额。
            var uniqueBlockReason = UniqueEquipmentBlockReason(page, candidate, candidateUnique);
            if (shouldInstall && uniqueBlockReason.Length > 0)
            {
                shouldInstall = false;
                installReason = uniqueBlockReason;
                page.Context.LogInfo(
                    $"独特装备限制: {slot + 1}号位装备「{candidate.Name}」不装给目标主战员（{uniqueBlockReason}）",
                    "activity");
            }
        }

        if (shouldInstall && preferredMemberIndex is int chosenIndex)
        {
            var chosen = memberTags[chosenIndex];
            var clickY = LevelTagCenter(page, chosen).Y;
            // Python utils.py:3413：不跟踪刷存档主战员，或认出了刷存档主战员，才写装备位记录（走到这里恒为真）。
            var recordSlot = !tracksTargetMember || targetMemberIndex is not null;
            var targetLabel = targetMemberIndex is int matchedIndex
                ? $"刷存档主战员（第{matchedIndex + 1}号）"
                : "第1号主战员";
            var currentNameLabel = currentName.Length == 0 ? "未知" : currentName;
            var currentQualityLabel = currentQuality.Length == 0 ? "未知" : currentQuality;
            page.State.ObtainedEquipment.Add(
                $"{slot + 1}号位「{candidate.Name}」({candidate.Quality}) 替换「{currentNameLabel}」({currentQualityLabel})");
            page.Context.LogInfo(
                $"{slot + 1}号位装备「{candidate.Name}」({candidate.Quality}) 优于当前装备"
                + $"「{currentNameLabel}」({currentQualityLabel})，原因={installReason}，安装给{targetLabel}。",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.756, clickY),
                    $"安装{slot + 1}号位装备",
                    cancellationToken)
                .ConfigureAwait(false);

            // The freshness check can drop this click (the install page keeps animating). The
            // install attempt must only start after the member click really reached the game:
            // recording it anyway made the next frame take the "member already selected" path
            // and click a still-disabled 确认 button until the run was stuck.
            if (page.State.LastClickBlocked)
            {
                page.Context.LogInfo(
                    "主战员选择点击被画面校验拦下，本帧不记录选人、不进入确认阶段，等待下一帧重新选择主战员。",
                    "warning");
                return true;
            }

            if (!isPurchasePage)
            {
                // 批次 W5：记下点击前的决定，确认没成功回到选人时沿用（见 TryReuseTargetInstallDecision）。
                RememberTargetInstallDecision(page, candidate, chosenIndex, targetLabel, currentName, currentQuality, installReason);
            }

            // Python utils.py:3415-3431（r.engraving.2 ③，所有模式）：候选不带刻印时覆盖会继承该位原刻印，
            // 该位记录的描述保留原描述；候选自带刻印才换成候选描述。
            var recordedDescription = ChaosEngravingLogic.ResolveSlotDescriptionAfterInstall(
                page.State.EquipmentDescriptions[slot],
                candidate.Description,
                engravingKeywords,
                candidateHasEngraving);
            if (recordSlot
                && !string.Equals(recordedDescription, candidate.Description.Trim(), StringComparison.Ordinal))
            {
                page.Context.LogInfo(
                    $"{slot + 1}号位装备「{candidate.Name}」不带刻印，覆盖后继承该槽位原有刻印，槽位描述继续记录为「{recordedDescription}」",
                    "activity");
            }

            if (isPurchasePage)
            {
                if (recordSlot)
                {
                    page.State.EquipmentNames[slot] = candidate.Name;
                    page.State.EquipmentDescriptions[slot] = recordedDescription;
                    page.State.EquipmentQualities[slot] = candidate.Quality;
                }

                page.Context.LogInfo(
                    $"购买装备分配完成，价格={equipmentPrice?.ToString() ?? "未知"}，当前信用点={currentCredit}，点击「购买」",
                    "activity");
                await ClickTextAsync(page, purchaseBox!, "购买装备", cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (recordSlot)
            {
                // Records the rollback snapshot, applies the slot state and starts confirmation.
                BeginEquipmentInstallAttempt(page, slot, candidate, recordedDescription);
            }
            else
            {
                BeginEquipmentInstallConfirmation(page);
            }

            return true;
        }

        var engravingMode = IsEquipmentEngravingEnabled(page);
        if (isPurchasePage && engravingMode)
        {
            // Python utils.py:3456-3470：记下这件不满足刻印（用 OCR 原名，和货架上的文字口径一致），
            // 本次货架周期内商店不再点开它；再点「取消」。
            page.Context.LogInfo(
                $"刷装备刻印: {slot + 1}号位装备「{candidate.Name}」不满足刻印进展，原因={installReason}，放弃购买，点击「取消」",
                "activity");
            MarkShopEngravingRejected(page, candidate.OcrName);
            await ClickTextAsync(page, cancelBox!, "刷装备刻印：放弃购买装备", cancellationToken).ConfigureAwait(false);
            return true;
        }

        // Python utils.py:3472：没开刷装备刻印时，已认出刷存档主战员的商店装备用不上就取消，不再买给其他主战员。
        if (isPurchasePage && tracksTargetMember && targetMemberIndex is not null)
        {
            page.Context.LogInfo(
                $"商店装备「{candidate.Name}」无需安装给目标主战员({installReason})，点击「取消」",
                "activity");
            await ClickTextAsync(page, cancelBox!, "刷存档主战员用不上，取消购买装备", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python utils.py:3479-3501 刻印专业模式（r.engraving.2 should_refine_free_equipment）：免费获得的装备
        // 不能推进刻印进展就直接提炼成信用点，不转给其他主战员；找不到「提炼」回退到原分配逻辑。
        if (ChaosEngravingLogic.ShouldRefineFreeEquipment(
                isPurchasePage,
                engravingMode,
                IsEngravingProModeEnabled(page),
                slotEvaluated: preferredMemberIndex is not null,
                assignToTargetMember: shouldInstall))
        {
            var proModeRefineBox = FindRefineBox(page);
            if (proModeRefineBox is not null)
            {
                page.Context.LogInfo(
                    $"刻印专业模式: 免费获得的{slot + 1}号位装备「{candidate.Name}」不能推进刻印进展，原因={installReason}，直接点击提炼换成信用点",
                    "activity");
                await ClickTextAsync(page, proModeRefineBox, "刻印专业模式：提炼装备", cancellationToken)
                    .ConfigureAwait(false);
                page.State.BossEquipmentRewardAwaitingAllocation = false;
                return true;
            }

            page.Context.LogInfo("刻印专业模式: 未找到提炼按钮，回退到原分配逻辑", "warning");
        }

        // Python utils.py:3506：没开刷装备刻印时，刷存档主战员不需要的免费装备直接提炼。
        // 有意差异（实机 2026-12-28，用户 2026-12-29 要求）：⚙「不需要的装备分给队友」（默认开）时先分给其他主战员
        // （该装备位为空的优先，否则队伍顺序第一位，见 ChaosEquipmentLogic.ChooseTeammate）；认不出其他主战员那一行、
        // 或他们都不能接收（独特装备限制 / 选中后确认按钮仍为灰色）时才退回「提炼」。刻印专业模式的提炼在上面，不受影响。
        var refineBox = FindRefineBox(page);
        if (!isPurchasePage
            && !engravingMode
            && tracksTargetMember
            && targetMemberIndex is int unneededTargetIndex)
        {
            var teammateEnabled = IsUnneededEquipmentToTeammateEnabled(page);
            var teammateFallback = string.Empty;
            if (teammateEnabled)
            {
                var (handled, fallbackReason) = await TryGiveUnneededEquipmentToTeammateAsync(
                        page,
                        memberTags,
                        unneededTargetIndex,
                        candidate,
                        candidateUnique,
                        currentName,
                        installReason,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (handled)
                {
                    return true;
                }

                teammateFallback = $"，不能分给其他主战员（{fallbackReason}）";
            }

            if (refineBox is not null)
            {
                page.Context.LogInfo(
                    $"{slot + 1}号位无需替换当前装备「{currentName}」({installReason}){teammateFallback}，刷存档主战员不需要的装备直接点击「提炼」",
                    "activity");
                await ClickTextAsync(page, refineBox, "刷存档主战员不需要，点击提炼", cancellationToken)
                    .ConfigureAwait(false);
                if (!page.State.LastClickBlocked)
                {
                    page.State.ResetTeammateEquipment();
                }

                page.State.BossEquipmentRewardAwaitingAllocation = false;
                return true;
            }

            if (teammateEnabled)
            {
                page.Context.LogInfo(
                    $"{slot + 1}号位装备「{candidate.Name}」刷存档主战员不需要{teammateFallback}，也没找到「提炼」按钮，等待下一帧。",
                    "warning");
                return false;
            }
        }

        // Python utils.py:3522：其他主战员 = 除目标主战员以外的（目标为空时就是全部，可能随机到刷存档主战员本人）。
        IReadOnlyList<OcrTextLine> otherMembers = memberTags
            .Where((_, index) => index != preferredMemberIndex)
            .ToArray();
        if (otherMembers.Count > 0 && candidateUnique)
        {
            // 其他主战员同样只能装一件独特装备：别的装备位已经是独特装备（颜色「传说」）的人不选。
            var freeMembers = otherMembers
                .Where(tag => !ChaosEquipmentLogic.HasUniqueInOtherSlot(ReadMemberEquipmentQualities(page, tag), slot))
                .ToArray();
            if (freeMembers.Length < otherMembers.Count)
            {
                page.Context.LogInfo(
                    $"独特装备限制: {otherMembers.Count - freeMembers.Length}名其他主战员已装备独特装备，不再分配给他们",
                    "activity");
            }

            otherMembers = freeMembers;
        }

        if (otherMembers.Count > 0)
        {
            var chosen = RandomChoice(page, otherMembers);
            var clickY = LevelTagCenter(page, chosen).Y;
            page.Context.LogInfo(
                tracksTargetMember && targetMemberIndex is null
                    ? "未识别到刷存档主战员，随机安装给其他主战员"
                    : $"{slot + 1}号位无需替换当前装备「{currentName}」，原因={installReason}，随机安装给其他主战员",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.756, clickY),
                    "安装装备给其他主战员",
                    cancellationToken)
                .ConfigureAwait(false);
            if (page.State.LastClickBlocked)
            {
                page.Context.LogInfo(
                    "主战员选择点击被画面校验拦下，本帧不记录选人、不进入确认阶段，等待下一帧重新选择主战员。",
                    "warning");
                return true;
            }

            if (isPurchasePage)
            {
                page.Context.LogInfo(
                    $"购买装备分配给其他主战员，价格={equipmentPrice?.ToString() ?? "未知"}，当前信用点={currentCredit}，点击「购买」",
                    "activity");
                await ClickTextAsync(page, purchaseBox!, "购买装备", cancellationToken).ConfigureAwait(false);
                return true;
            }

            BeginEquipmentInstallConfirmation(page);
            return true;
        }

        if (isPurchasePage)
        {
            page.Context.LogInfo("购买装备无法分配给任何主战员，点击「取消」", "activity");
            await ClickTextAsync(page, cancelBox!, "购买装备无法分配，取消", cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (refineBox is not null)
        {
            page.Context.LogInfo($"{slot + 1}号位无需替换且没有其他主战员可选，点击提炼", "activity");
            await ClickTextAsync(page, refineBox, "无需替换装备，点击提炼", cancellationToken).ConfigureAwait(false);
            page.State.BossEquipmentRewardAwaitingAllocation = false;
            return true;
        }

        page.Context.LogInfo("未找到可选择的主战员或提炼按钮。", "warning");
        return false;
    }

    private static OcrTextLine? FindFooterConfirmBox(ChaosModePage page)
        => FindText(
            page,
            new RelativeRegion(0.267, 0.867, 0.991, 0.979),
            GameText(page, "确认"));

    // Python handle_equipment (utils.py:3572-3667)：右上角没有「请选择主战员」的二选一选择装备界面（4/4）。
    // 两件都识别成功才选；先排除独特装备限制下装不上目标主战员的（只查词典），再从 1 号位到 3 号位找第一件
    // 「装备位没记录装备，或排名比当前装备靠前」的；都没有就优先随机选装备位空着的，再没有就随机选。
    // 这里不查混沌装备，也不用刻印规则。点完候选后由安装装备界面继续处理。
    private static async ValueTask<bool> HandleEquipmentChoiceAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var specs = new[]
        {
            (Name: new RelativeRegion(0.409, 0.219, 0.678, 0.276), Type: new RelativeRegion(0.384, 0.275, 0.562, 0.319), Description: new RelativeRegion(0.382, 0.324, 0.723, 0.496), ClickX: 0.518, ClickY: 0.454),
            (Name: new RelativeRegion(0.410, 0.551, 0.699, 0.608), Type: new RelativeRegion(0.384, 0.613, 0.573, 0.653), Description: new RelativeRegion(0.380, 0.658, 0.720, 0.836), ClickX: 0.521, ClickY: 0.600)
        };
        var candidates = new List<ChaosEquipmentCandidate>();
        foreach (var spec in specs)
        {
            var candidate = ReadEquipmentCandidate(
                page, spec.Name, spec.Type, spec.Description, spec.ClickX, spec.ClickY);
            if (candidate is null)
            {
                page.Context.LogInfo("选择装备界面的候选装备信息不完整，等待下轮重新识别。", "warning");
                return true;
            }

            candidates.Add(candidate);
        }

        page.Context.LogInfo(
            $"检测到选择装备界面，候选装备: {string.Join("、", candidates.Select(candidate => $"「{candidate.OcrName}」({candidate.Slot + 1}号位)"))}");

        // 独特装备限制：拿到也装不上目标主战员的独特装备不优先选（选择界面的取色位置不可靠，只按词典判断是不是独特装备）。
        var catalog = ChaosEquipmentCatalog.Default;
        var blockedIndexes = new HashSet<int>();
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var reason = UniqueEquipmentBlockReason(
                page,
                candidate,
                ChaosEquipmentLogic.CandidateIsUnique(candidate, catalog, useColor: false));
            if (reason.Length > 0)
            {
                blockedIndexes.Add(index);
                page.Context.LogInfo(
                    $"独特装备限制: 候选装备「{candidate.Name}」不优先选择（{reason}）",
                    "activity");
            }
        }

        ChaosEquipmentCandidate? chosen = null;
        for (var slot = 0; slot < 3 && chosen is null; slot++)
        {
            var (currentName, currentRank) = CurrentEquipmentForSlot(page, slot);
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                if (candidate.Slot != slot || candidate.Rank is null || blockedIndexes.Contains(index))
                {
                    continue;
                }

                if (currentName.Length == 0 || candidate.Rank < currentRank)
                {
                    chosen = candidate;
                    page.Context.LogInfo(
                        $"优先选择{slot + 1}号位装备「{candidate.Name}」，当前装备「{currentName}」",
                        "activity");
                    break;
                }
            }
        }

        if (chosen is null)
        {
            var selectable = candidates
                .Where((_, index) => !blockedIndexes.Contains(index))
                .ToArray();
            if (selectable.Length == 0)
            {
                selectable = candidates.ToArray();
            }

            var emptySlotCandidates = selectable
                .Where(candidate => CurrentEquipmentForSlot(page, candidate.Slot).Name.Length == 0)
                .ToArray();
            if (emptySlotCandidates.Length > 0)
            {
                chosen = RandomChoice(page, emptySlotCandidates);
                page.Context.LogInfo(
                    $"候选装备均未命中升级条件，优先选择空缺的{chosen.Slot + 1}号位装备「{chosen.OcrName}」",
                    "activity");
            }
            else
            {
                page.Context.LogInfo("候选装备均未命中升级条件且对应位置均非空，随机选择一个装备", "activity");
                chosen = RandomChoice(page, selectable);
            }
        }

        await ClickPointAsync(
                page,
                new RelativePoint(chosen.ClickX, chosen.ClickY),
                $"选择{chosen.Slot + 1}号位装备「{chosen.Name}」",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.EquipmentChoiceAwaitingInstall = true;
        page.State.ResetRecognitionMiss(EquipmentInstallTransitionActionKey);
        return true;
    }

    // Python _equipment_info (utils.py:3066)：读名称 / 类型 / 描述三个区域；名称为空就识别失败。
    // 先按装备词典定装备位，查不到再按类型文字（攻击力 / 防御力 / 生命值）；优先级用该位的生效优先级；
    // 品质取固定点 (0.117, 0.409) 的颜色（不识别空槽；二选一界面两件候选读的是同一个点，那里不用品质）。
    private static ChaosEquipmentCandidate? ReadEquipmentCandidate(
        ChaosModePage page,
        RelativeRegion nameRegion,
        RelativeRegion typeRegion,
        RelativeRegion descriptionRegion,
        double clickX,
        double clickY)
    {
        var ocrName = RegionText(page, nameRegion).Trim();
        var typeText = RegionText(page, typeRegion).Trim();
        var description = RegionText(page, descriptionRegion).Trim();
        if (ocrName.Length == 0)
        {
            return null;
        }

        var slot = ChaosEquipmentCatalog.Default.FindSlot(ocrName);
        if (slot is not null)
        {
            page.Context.LogDebug($"待选装备「{ocrName}」命中装备词典，装备={slot + 1}号位");
        }
        else
        {
            if (typeText.Length == 0)
            {
                return null;
            }

            slot = ChaosEquipmentLogic.SlotFromType(typeText, type => GameText(page, type));
            if (slot is null)
            {
                return null;
            }
        }

        var priority = EffectiveEquipmentPriority(page, slot.Value);
        var (canonicalName, rank) = ChaosEquipmentLogic.MatchEquipmentName(ocrName, priority);
        var quality = ChaosEquipmentLogic.QualityAt(page.Frame, 0.117, 0.409);
        page.Context.LogDebug(
            $"待选装备颜色RGB={ChaosEquipmentLogic.PixelRgb(page.Frame, 0.117, 0.409)}，识别品质={(quality.Length == 0 ? "未知" : quality)}");
        return new ChaosEquipmentCandidate(
            ocrName,
            canonicalName ?? ocrName,
            typeText,
            description,
            slot.Value,
            priority,
            rank,
            quality,
            clickX,
            clickY);
    }

    private static IReadOnlyList<OcrTextLine> FindOcrBoxes(ChaosModePage page, RelativeRegion region)
        => page.Classification.FindOcrBoxes(region);

    private static bool RelativeRegionContains(
        OcrTextLine line,
        ChaosModePage page,
        RelativeRegion region)
        => region.Contains(line, page.Frame.Width, page.Frame.Height);

    private static IReadOnlyList<OcrTextLine> FindMemberLevelTags(
        ChaosModePage page,
        RelativeRegion region)
    {
        var tags = FindFeatures(page, "leveltag", region, 0.7);
        var deduplicated = new List<FeatureBox>();
        foreach (var tag in tags.OrderByDescending(item => item.Confidence))
        {
            var centerX = tag.X + (tag.Width / 2d);
            var centerY = tag.Y + (tag.Height / 2d);
            if (deduplicated.Any(kept =>
                    Math.Sqrt(
                        Math.Pow(centerX - (kept.X + (kept.Width / 2d)), 2)
                        + Math.Pow(centerY - (kept.Y + (kept.Height / 2d)), 2))
                    < Math.Max(Math.Max(tag.Width, tag.Height), Math.Max(kept.Width, kept.Height))))
            {
                continue;
            }

            deduplicated.Add(tag);
        }

        return deduplicated
            .OrderBy(tag => tag.Y)
            .Take(3)
            .Select(tag => new OcrTextLine(
                string.Empty,
                tag.Confidence,
                new OcrTextRegion(tag.X, tag.Y, tag.Width, tag.Height)))
            .ToArray();
    }

    private static int? FindTargetMemberIndex(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> memberTags,
        RelativeRegion region,
        string featureName)
    {
        if (memberTags.Count == 0)
        {
            return null;
        }

        var target = FindFeatureOne(page, featureName, region, 0.4);
        if (target is null)
        {
            return null;
        }

        var targetMemberIndex = Enumerable.Range(0, memberTags.Count)
            .OrderBy(index =>
            {
                var centerX = memberTags[index].Region.X + (memberTags[index].Region.Width / 2d);
                var centerY = memberTags[index].Region.Y + (memberTags[index].Region.Height / 2d);
                return Math.Pow(centerX - (target.X + (target.Width / 2d)), 2)
                       + Math.Pow(centerY - (target.Y + (target.Height / 2d)), 2);
            })
            .First();
        page.Context.LogInfo(
            $"刷存档主战员头像匹配成功，相似度={target.Confidence:0.0000}，绑定第{targetMemberIndex + 1}号主战员。",
            "activity");
        // ⚙「存档保留条件」：记下队伍位次，「存储数据收集完成」页按它认刷存档主战员的存档（ArchiveRetention.cs）。
        RecordTargetMemberPosition(page, targetMemberIndex, memberTags.Count);
        return targetMemberIndex;
    }

    private static OcrTextLine? FindRefineBox(ChaosModePage page)
        => FindOcrBoxes(page, new RelativeRegion(0.522, 0.879, 0.999, 0.996))
            .FirstOrDefault(line => ContainsAny(page, line, "提炼"));

    /// <summary>
    /// Crop used only for the small-region re-OCR of the credit counter. It is a little wider
    /// than Python's band (x 0.675–0.815, y 0.025–0.085) so digits whose box straddles the band
    /// edge are not cut; the band itself is still applied to the re-read lines.
    /// </summary>
    private static readonly RelativeRegion CreditCounterRegion = new(0.665, 0.015, 0.825, 0.095);

    // Python _get_current_credit (utils.py:331)：规则见 ChaosShopLogic.ReadCurrentCredit。
    private static int GetCurrentCredit(ChaosModePage page)
    {
        var credit = ChaosShopLogic.ReadCurrentCredit(
            page.Recognized.Lines,
            page.Frame.Width,
            page.Frame.Height);
        if (credit is not null)
        {
            return credit.Value;
        }

        // 有意差异：Python 读不到直接返回 0。整帧 OCR 会把 1600x900 缩到长边 960，56x33 的金色
        // 数字常被读成 "[ba0"；这里先对同一帧的裁剪区域原尺寸重识别一次，再按同样规则取值。
        var zoomed = RecognizeSmallRegion(page, CreditCounterRegion, scale: 2);
        credit = ChaosShopLogic.ReadCurrentCredit(zoomed, page.Frame.Width, page.Frame.Height);
        if (credit is not null)
        {
            page.Context.LogDebug($"[credit] 整帧未识别，小区域识别成功：{credit}。");
            return credit.Value;
        }

        page.Context.LogInfo(
            $"信用点未识别（区域原文={(zoomed.Count == 0 ? "<空>" : string.Join("|", zoomed.Select(line => line.Text)))}），本轮按 0 处理，可能跳过全部商店商品。",
            "warning");
        return 0;
    }

    /// <summary>
    /// OCR a single small region at native resolution. Full-frame OCR downsamples the whole
    /// screen (960 long side), which destroys small decorative digits like the credit counter,
    /// shop prices or the battle hand count. Cropping first keeps them at full pixel size.
    /// Coordinates are mapped back into the source frame.
    /// </summary>
    private static IReadOnlyList<OcrTextLine> RecognizeSmallRegion(
        ChaosModePage page,
        RelativeRegion region,
        int scale = 1)
    {
        var ocr = page.Context.Ocr;
        // Only the production PP-OCR engine can be asked for an extra pass: test providers are
        // scripted sequences and would have their expected call order consumed by this probe.
        if (ocr is not IOcrDiagnosticsProvider || page.Frame.Width <= 0 || page.Frame.Height <= 0)
        {
            return [];
        }

        var left = (int)Math.Clamp(region.Left * page.Frame.Width, 0, page.Frame.Width - 1);
        var top = (int)Math.Clamp(region.Top * page.Frame.Height, 0, page.Frame.Height - 1);
        var right = (int)Math.Clamp(region.Right * page.Frame.Width, left + 1, page.Frame.Width);
        var bottom = (int)Math.Clamp(region.Bottom * page.Frame.Height, top + 1, page.Frame.Height);
        var width = right - left;
        var height = bottom - top;

        var cropped = page.Frame.Crop(left, top, width, height);
        var factor = Math.Clamp(scale, 1, 4);
        var input = factor == 1 ? cropped : ScaleBgra(cropped, factor);
        var result = ocr.Recognize(input);

        var simplify = ChaosOcrGlyphs.IsSimplifiedGame(page.Context);
        return result.Lines
            .Select(line => new OcrTextLine(
                simplify ? ChaosOcrGlyphs.ToSimplified(line.Text) : line.Text,
                line.Score,
                new OcrTextRegion(
                    left + (line.Region.X / factor),
                    top + (line.Region.Y / factor),
                    Math.Max(1, line.Region.Width / factor),
                    Math.Max(1, line.Region.Height / factor))))
            .ToArray();
    }

    private static BgraFrame ScaleBgra(BgraFrame source, int factor)
    {
        var width = source.Width * factor;
        var height = source.Height * factor;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var sourceY = y / factor;
            for (var x = 0; x < width; x++)
            {
                var sourceX = x / factor;
                var sourceIndex = ((sourceY * source.Width) + sourceX) * 4;
                var targetIndex = ((y * width) + x) * 4;
                pixels[targetIndex] = source.Pixels[sourceIndex];
                pixels[targetIndex + 1] = source.Pixels[sourceIndex + 1];
                pixels[targetIndex + 2] = source.Pixels[sourceIndex + 2];
                pixels[targetIndex + 3] = source.Pixels[sourceIndex + 3];
            }
        }

        return new BgraFrame(width, height, pixels);
    }

    internal static int? ParseDiscountedPrice(string priceText)
    {
        if (string.IsNullOrWhiteSpace(priceText))
        {
            return null;
        }

        // OCR frequently injects separators or stray glyphs ("9 6", "35|25", "¥96").
        // Keep only the digits before applying the discount-length heuristic.
        var digits = new string(priceText.Where(char.IsDigit).ToArray());
        if (digits.Length == 0)
        {
            return null;
        }

        if (digits.Length == 6)
        {
            return int.TryParse(digits[^3..], out var sixDigitPrice) ? sixDigitPrice : null;
        }

        if (digits.Length is 4 or 5)
        {
            return int.TryParse(digits[^2..], out var shortPrice) ? shortPrice : null;
        }

        return int.TryParse(digits, out var price) ? price : null;
    }

    /// <summary>
    /// Python handle_shop 读价格 (utils.py:5586-5595)：先读 (icon_x+0.099, icon_y−0.001) 处的文字；
    /// 那里没有文字框时，在图标右侧就近找能解析出价格的文字（从最右边往左取第一个，折后价在右）。
    /// 有意差异：整帧读不出价格时，对同一帧的这一小块原尺寸重识别一次，再按同样规则取值。
    /// </summary>
    private static int? FindShopPrice(
        ChaosModePage page,
        double iconX,
        double iconY,
        out string evidence)
    {
        var width = page.Frame.Width;
        var height = page.Frame.Height;
        var priceLine = FindBoxAtPoint(page, iconX + 0.099, iconY - 0.001)
                        ?? ChaosShopLogic.FindNearbyPriceLine(page.Recognized.Lines, width, height, iconX, iconY);
        var price = priceLine is null ? null : ParseDiscountedPrice(priceLine.Text);
        evidence = priceLine?.Text ?? "<空>";
        if (price is not null)
        {
            return price;
        }

        var region = new RelativeRegion(
            Math.Clamp(iconX + 0.030, 0, 1),
            Math.Clamp(iconY - 0.035, 0, 1),
            Math.Clamp(iconX + 0.165, 0, 1),
            Math.Clamp(iconY + 0.035, 0, 1));
        var zoomed = RecognizeSmallRegion(page, region, scale: 2);
        if (zoomed.Count == 0)
        {
            return null;
        }

        priceLine = ChaosShopLogic.FindLineAtPoint(zoomed, width, height, iconX + 0.099, iconY - 0.001)
                    ?? ChaosShopLogic.FindNearbyPriceLine(zoomed, width, height, iconX, iconY);
        evidence += $"；小区域={string.Join("|", zoomed.Select(line => line.Text))}";
        return priceLine is null ? null : ParseDiscountedPrice(priceLine.Text);
    }

    // Python handle_view_original (utils.py:6009) 的函数名沿用了“查看原件”，
    // 页面可能只显示顶部“查看原件/查看之前的闪光”，也可能同时显示“请决定闪光效果”。
    private static async ValueTask<bool> HandleFlashEffectAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsFlashEffectPage(page))
        {
            return false;
        }

        // Python 6011：标题区域是「加工记忆 / 记忆加工」时是记忆加工页面，不归这里管。
        var flashTitle = RegionText(page, new RelativeRegion(0.400, 0.070, 0.600, 0.175)).Replace(" ", string.Empty);
        if (GameText(page, "加工记忆").Concat(GameText(page, "记忆加工"))
            .Any(text => flashTitle.Contains(text, StringComparison.Ordinal)))
        {
            return false;
        }

        var cards = page.Classification.Cards;
        if (cards.Count == 0)
        {
            var missCount = page.State.IncrementRecognitionMiss(FlashEffectCardsActionKey);
            if (missCount == 1)
            {
                page.Context.LogInfo(
                    "检测到闪光效果页面，但未识别到卡牌；保存诊断现场并继续尝试后续路由。",
                    "warning");
                var contextLogs = BuildRecognitionFailureContext(
                    page,
                    FlashEffectCardsActionKey,
                    "未识别到卡牌候选",
                    intendedFixedPoint: null,
                    fallbackRounds: null);
                await CaptureDecisionSnapshotAsync(
                        page,
                        DecisionSnapshotCatalog.FlashEffectNoCardsReasonId,
                        contextLogs: contextLogs,
                        candidateActionSource: "识别失败诊断",
                        force: true,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            return false;
        }

        page.State.ResetRecognitionMiss(FlashEffectCardsActionKey);
        // 冥想闪光结果页：目标卡已经处理完，清掉标记，避免影响后续选择。
        page.State.SnowMeditationTargetCard = string.Empty;
        var flashPriority = page.Context.Config.GetStringList("闪光优先级");
        var chosenCard = ChaosCardRecognition.ChooseByFlashPriority(cards, flashPriority);
        if (chosenCard is null)
        {
            // Without this the log only says "未命中闪光优先级" and it is impossible to tell
            // whether the wanted variant was absent or the OCR text was unreadable.
            page.Context.LogDebug(
                "闪光候选："
                + string.Join(
                    " | ",
                    cards.Select(card =>
                        $"{card.Name}[{card.Type}]"
                        + (card.Description.Length > 0 ? $"：{TruncateForLog(card.Description, 40)}" : "：无描述")))
                + $"  配置：{string.Join("、", flashPriority)}");

            // Python 6037-6071：闪光特效刚弹出时卡面文字可能被白光挡住，最多识别 3 次。没命中优先级、
            // 且识别还不稳定（不到 3 张、平均置信度 < 0.85，或才第 1 次）时等下一帧再识别。
            if (page.FrameSequence - page.State.FlashEffectRetryFrameSequence > CardRetryMaxGapFrames)
            {
                page.State.ResetFlashEffectRetry();
            }

            var attempt = page.State.FlashEffectRetryAttempt;
            var averageConfidence = cards.Average(card => card.Confidence);
            var stable = cards.Count >= 3 && averageConfidence >= 0.85 && attempt >= 1;
            if (!stable && attempt < 2)
            {
                page.State.FlashEffectRetryAttempt = attempt + 1;
                page.State.FlashEffectRetryFrameSequence = page.FrameSequence;
                page.Context.LogInfo(
                    $"卡牌闪光页面：第{attempt + 1}次检测未命中优先级或卡面特效未稳定(平均置信度={averageConfidence:0.0000})，等待后重试",
                    "activity");
                return true;
            }
        }

        page.State.ResetFlashEffectRetry();
        if (chosenCard is not null)
        {
            page.Context.LogInfo($"闪光优先选择「{chosenCard.Name}」。", "activity");
            var firstPriority = flashPriority.FirstOrDefault(keyword => !string.IsNullOrWhiteSpace(keyword));
            if (page.Context.GetTaskConfig("首层刷特定闪光", false)
                && firstPriority is not null
                && ChaosCardRecognition.MatchesFlashPriority(chosenCard, firstPriority))
            {
                page.State.GetSpecificFlash = true;
                page.Context.LogInfo("已命中闪光优先级第一项，记录已获得特定闪光", "activity");
            }
        }

        // Python 6075-6086：先更新页面上冥想卡的状态（没选中优先级卡且没有 target → 待冥想）。
        var targetClicks = FindTargetCardClickPoints(page);
        UpdateMeditationStateFromFlashPage(page, cards, chosenCard, targetClicks.Count > 0);
        if (targetClicks.Count > 0)
        {
            var targetPoint = targetClicks[0];
            page.Context.LogInfo(
                $"卡牌闪光事件: 检测到target卡牌，点击位置({targetPoint.X:0.000}, {targetPoint.Y:0.000})",
                "activity");
            // 批次 W1：闪光效果页是动画页面（卡面特效让整屏差异常在 28–33），豁免画面变化校验。
            await ClickPointAsync(
                    page,
                    targetPoint,
                    "选择 target 卡牌",
                    cancellationToken,
                    animatedPage: true)
                .ConfigureAwait(false);
            RecordFlashChoice(page, NearestCard(cards, targetPoint), flashPriority, ChaosFlashRecord.TargetSource);
            return true;
        }

        // Python handle_view_original (utils.py:6097)：没命中闪光优先级、也没有 target 时，
        // 先尝试「再次闪光」（免费优先，其次信用点；见 ChaosModeTask.Immortal.cs），点了就等下一帧。
        if (chosenCard is null
            && await TryFlashAgainAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // 本页已决定选卡、不再闪光：结束「再次闪光确认」的上下文窗口（见 HasFlashAgainContext）。
        page.State.FlashAgainClickedAt = default;

        if (chosenCard is null)
        {
            // Keep the random pick for as long as this screen state lasts: re-rolling every
            // frame made the target jump between cards whenever a click was deferred, which
            // looked like "cancel and pick something else".
            var stateKey = page.Observation.StateKey.Value;
            if (stateKey.Length > 0
                && string.Equals(
                    page.State.FlashRandomChoiceStateKey,
                    stateKey,
                    StringComparison.Ordinal)
                && page.State.FlashRandomChoiceName is { Length: > 0 } remembered)
            {
                chosenCard = cards.FirstOrDefault(card =>
                    string.Equals(card.Name, remembered, StringComparison.Ordinal));
            }

            if (chosenCard is null)
            {
                chosenCard = cards[Random.Shared.Next(cards.Count)];
                page.State.FlashRandomChoiceStateKey = stateKey;
                page.State.FlashRandomChoiceName = chosenCard.Name;
            }

            page.Context.LogInfo($"未命中闪光优先级，随机选择「{chosenCard.Name}」。", "activity");
        }

        await ClickPointAsync(
                page,
                new RelativePoint(chosenCard.X, chosenCard.Y),
                $"选择闪光卡牌「{chosenCard.Name}」",
                cancellationToken,
                animatedPage: true)
            .ConfigureAwait(false);
        // 命中闪光优先级时 source=priority，随机选的 source=random（随机分支里没有任何一张命中）。
        RecordFlashChoice(page, chosenCard, flashPriority, source: null);
        return true;
    }
    private sealed class RouteNode(
        string featureName,
        string nodeType,
        FeatureBox box,
        List<string> specialFeatures)
    {
        public string FeatureName { get; } = featureName;
        public string NodeType { get; } = nodeType;
        public FeatureBox Box { get; } = box;
        public List<string> SpecialFeatures { get; } = specialFeatures;
    }
}
