using System.Text.RegularExpressions;
using Automation.Core.Configuration;
using Automation.Core.Dispatching;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

public enum SnowSeasonPhase
{
    None,
    PlanMemoryChoice,
    PlanCardSelected,
    PlanMemberChoice,
    PrecisionEventSelected,
    PrecisionCardChoice,
    PrecisionCardConfirmed,
    PrecisionConfirmPending
}

public sealed partial class ChaosModeTask
{
    private const int SnowMemorySlotLimit = 3;

    /// <summary>Hard cap on refresh clicks per slot when the remaining count is unreadable.</summary>
    private const int SnowMemoryRefreshAttemptCap = 6;

    /// <summary>
    /// Unchanged counter observations required before a slot is declared exhausted. A
    /// single one is ambiguous: with ~2 s frame latency a click may land late or miss.
    /// </summary>
    private const int SnowMemoryUnchangedRetryFrames = 2;

    /// <summary>Frames to wait for a complete set of refresh labels before acting anyway.</summary>
    private const int SnowMemorySlotsWaitFrames = 5;

    private const string SnowMemorySlotsActionKey = "snow-memory-slots";

    /// <summary>Frames a memory-selection screen may fail to recognise its cards before giving up.</summary>
    private const int SnowMemoryRecognitionMaxFrames = 8;

    private const string SnowMemoryCandidateMissKey = "snow-memory-candidates";

    private const string SnowMemoryTextMissKey = "snow-memory-text";

    private const string SnowMemoryRefreshLimitActionKey = "snow-memory-refresh-limit";
    private const string SnowActivityFlashFeatureName = "activity_flash";
    private const double SnowActivityFlashThreshold = 0.78;
    private static readonly FeatureScaleRange SnowActivityFlashScaleRange = new(0.90, 1.10, 0.05);
    private static readonly TimeSpan SnowActionResponseTimeout = TimeSpan.FromSeconds(3);
    private static readonly RelativeRegion SnowEventTitleRegion = new(0.080, 0.000, 0.920, 0.220);
    private static readonly RelativeRegion[] SnowMemoryFallbackRegions =
    [
        new(0.045, 0.140, 0.350, 0.820),
        new(0.350, 0.140, 0.650, 0.820),
        new(0.650, 0.140, 0.955, 0.820)
    ];

    /// <summary>
    /// <paramref name="OcrText"/> is the card title ("记忆：xxx"); <paramref name="Description"/> is the
    /// rest of the card text in the same column. Python matches 卡名 +「：:」+ 描述 (recognize_cards).
    /// </summary>
    private sealed record SnowMemoryCandidate(
        int Index,
        string OcrText,
        RelativePoint ClickPoint,
        OcrTextLine? RefreshLine,
        int? RefreshRemaining,
        int? RefreshLimit,
        RelativeRegion Region,
        string Description = "");

    private static bool IsSnowboundPromiseSeason(ChaosModePage page)
        => string.Equals(
            page.Context.GetTaskConfig(
                ChaosModeConfigSchema.SeasonSelectorKey,
                ChaosModeConfigSchema.NoSeasonContent),
            ChaosModeConfigSchema.SnowboundPromiseSeason,
            StringComparison.Ordinal);

    private static bool IsSnowShopOrRestActivityFlashPage(ChaosModePage page)
        => IsSnowboundPromiseSeason(page)
           && (IsShopPage(page) || IsRestOrMeditationPage(page))
           && FindFeatureOne(
               page,
               SnowActivityFlashFeatureName,
               threshold: SnowActivityFlashThreshold,
               scales: SnowActivityFlashScaleRange) is not null;

    private static async ValueTask<bool> HandleSnowActivityFlashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsSnowboundPromiseSeason(page)
            || !(IsShopPage(page) || IsRestOrMeditationPage(page)))
        {
            return false;
        }

        var feature = FindFeatureOne(
            page,
            SnowActivityFlashFeatureName,
            threshold: SnowActivityFlashThreshold,
            scales: SnowActivityFlashScaleRange);
        if (feature is null)
        {
            return false;
        }

        var area = IsShopPage(page) ? "商店" : "休息";
        var center = RelativeCenter(feature, page);
        page.Context.LogInfo(
            $"凝结于雪上的约定：在{area}区域检测到活动闪光，相似度={feature.Confidence:0.0000}，点击一次。",
            "activity");
        await ClickPointAsync(
                page,
                new RelativePoint(center.X, center.Y),
                "点击活动闪光",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.SnowRestActivityFlashProbeFrames = 0;
        return true;
    }

    private static bool ShouldWaitForSnowActivityFlashBeforeRest(ChaosModePage page)
    {
        if (!IsSnowboundPromiseSeason(page) || !IsRestOrMeditationPage(page))
        {
            return false;
        }

        var waitFrames = Math.Clamp(
            page.Context.GetTaskConfig(
                ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
                2),
            1,
            10);
        if (page.State.SnowRestActivityFlashProbeFrames >= waitFrames)
        {
            page.State.SnowRestActivityFlashProbeFrames = 0;
            return false;
        }

        page.State.SnowRestActivityFlashProbeFrames++;
        page.Context.LogInfo(
            $"凝结于雪上的约定：休息页暂未命中活动闪光，继续观察 {page.State.SnowRestActivityFlashProbeFrames}/{waitFrames}。",
            "activity");
        return true;
    }

    private static bool IsSnowSeasonPage(ChaosModePage page)
    {
        if (!IsSnowboundPromiseSeason(page) || FindCenterConfirmation(page) is not null)
        {
            return false;
        }

        // Python #8 handle_close_page 排在所有记忆处理器之前：记忆页面上有「点击屏幕 / 点击空白」提示时
        // 整个雪季路由让给 close-page（选择铭刻的记忆页面本身也满足下面的「无图标事件」，不能只跳过记忆分支）。
        if (ShouldYieldSnowMemoryPage(page))
        {
            return false;
        }

        // 前往记忆之末（Python #62）不在这里：它有自己的 memory-end 路由（368），
        // 排在卡厄思奖励结算 / 领取之后，不会抢在只打第一层退出或领取奖励之前点掉。
        return IsSnowWhiteMemoryPage(page)
               || IsSnowPromisePage(page)
               || IsSnowShopOrRestActivityFlashPage(page)
               || IsSnowMemorySelectionPage(page)
               || IsSnowMemberSelectionPage(page)
               || IsSnowPrecisionActionPage(page)
               || (IsSnowEventWithoutIconPage(page) && !ShouldYieldSnowEventFallback(page));
    }

    /// <summary>
    /// 无图标事件按 F1 是 C# 自己的事件兜底（Python 对应 #83 handle_event_task）。Python #79 handle_escape、
    /// #80 handle_pending_memory_escape 都排在 #83 之前，所以记忆逃脱待执行（生命值可读）或逃脱路由要处理
    /// 右下角「逃脱」（有逃脱指令 / 菜单带「取消」）时，不按 F1，交给对应路由。
    /// </summary>
    private static bool ShouldYieldSnowEventFallback(ChaosModePage page)
        => IsMemoryEscapeActionable(page) || ShouldHandleEscapePage(page);

    private static bool ShouldYieldSnowMemoryPage(ChaosModePage page)
        => ShouldYieldSnowMemoryPageToClosePage(page)
           && (IsSnowMemorySelectionPage(page) || IsSnowPrecisionActionPage(page));

    private static string ResolveSnowSeasonActionStage(ChaosModePage page)
    {
        if (IsSnowWhiteMemoryPage(page))
        {
            return $"snow-white-memory-{page.State.SnowWhiteMemorySessionVersion}";
        }

        if (IsSnowEventWithoutIconPage(page))
        {
            return "snow-event-no-icon";
        }

        if (IsSnowMemberSelectionPage(page))
        {
            return "snow-member";
        }

        if (IsSnowMemorySelectionPage(page))
        {
            return IsSnowPrecisionMemoryPage(page)
                ? "snow-precision-card"
                : "snow-plan-card";
        }

        if (IsSnowPrecisionActionPage(page))
        {
            return "snow-precision-action";
        }

        return "snow-season";
    }

    private static async ValueTask<bool> HandleSnowSeasonAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsSnowboundPromiseSeason(page))
        {
            return false;
        }

        // 活动闪光（休息页/商店页出现）：以前是独立路由（优先级 3），会和雪季主路由抢帧，
        // 现在作为雪季流程的第一个分支处理。
        if (await HandleSnowActivityFlashAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // 约定选择页（凝结于雪上的约定）：和雪季其它页面同一路由，避免再开一条路由抢帧。
        if (IsSnowPromisePage(page))
        {
            return await HandleSnowPromiseAsync(page, cancellationToken).ConfigureAwait(false);
        }

        // A revealed-card splash ("点击屏幕可关闭") is its own page. Every phase-specific branch
        // below waits for a main page that never comes while it is up, so close it first.
        if (FindSnowResultSplashLine(page) is { } splashLine)
        {
            page.State.SnowSeasonPhase = SnowSeasonPhase.None;
            page.State.SnowSeasonConfirmFrameSequence = 0;
            page.Context.LogInfo("检测到卡牌结果页，点击关闭。", "activity");
            await ClickTextAsync(page, splashLine, "关闭卡牌结果页", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (await HandleSnowWhiteMemoryAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Python #8 handle_close_page 排在所有记忆处理器之前：记忆页面上出现「点击屏幕 / 点击空白」
        // 提示时交给 close-page 路由，不在提示下面点记忆页面的按钮（路由判断里已经让出，这里再防一次）。
        if (ShouldYieldSnowMemoryPage(page))
        {
            return false;
        }

        if (await HandleSnowMemorySelectionAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (await HandleSnowMemberSelectionAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (await HandleSnowPrecisionActionAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Python #79 handle_escape / #80 handle_pending_memory_escape 排在事件处理（#83）之前：
        // 记忆逃脱待执行且生命值可读、或逃脱菜单已打开时，不按 F1 推进事件，交给对应路由。
        if (ShouldYieldSnowEventFallback(page))
        {
            return false;
        }

        return await HandleSnowEventWithoutIconAsync(page, cancellationToken).ConfigureAwait(false);
    }

    private static EventOption? FindSnowSeasonPriorityEventOption(
        ChaosModePage page,
        out SnowSeasonPhase phase)
    {
        phase = SnowSeasonPhase.None;
        if (!IsSnowboundPromiseSeason(page))
        {
            return null;
        }

        var options = RecognizeEventOptions(page);
        var planInstruction = options.FirstOrDefault(option =>
            ContainsSnowText(page, option.Description, "领受计划的指示"));
        if (planInstruction is not null)
        {
            phase = SnowSeasonPhase.PlanMemoryChoice;
            return planInstruction;
        }

        // Python handle_event_task (utils.py:4145-4180)：本节点进入过精密加工记忆（记忆雕琢）页面后
        // 选「就此离开 / 离开 / 事件结束」结束事件，否则优先进入雕琢记忆。
        // 不这样做的话，雕琢完成离开后事件对话仍有「精密加工记忆」选项，会反复进入。
        if (page.State.PrecisionMemoryVisited)
        {
            var leave = options.FirstOrDefault(option => IsSnowPrecisionLeaveOption(page, option.Description));
            if (leave is not null)
            {
                page.Context.LogInfo("已进入过精密加工记忆/雕琢记忆，选择「离开」结束事件。", "activity");
            }

            return leave;
        }

        var precision = options.FirstOrDefault(option => IsSnowPrecisionEventOption(page, option.Description));
        if (precision is not null)
        {
            phase = SnowSeasonPhase.PrecisionEventSelected;
            return precision;
        }

        return null;
    }

    /// <summary>Python utils.py:4167：选项描述含「雕琢记忆 / 记忆雕琢 / 精密加工」。</summary>
    private static bool IsSnowPrecisionEventOption(ChaosModePage page, string description)
        => ContainsSnowText(page, description, "精密加工")
           || ContainsSnowText(page, description, "记忆雕琢")
           || ContainsSnowText(page, description, "雕琢记忆");

    /// <summary>Python utils.py:4152：选项描述含「就此离开 / 离开 / 事件结束」。</summary>
    private static bool IsSnowPrecisionLeaveOption(ChaosModePage page, string description)
        => ContainsSnowText(page, description, "离开")
           || description.Contains("事件结束", StringComparison.Ordinal)
           || description.Contains("事件結束", StringComparison.Ordinal);

    private static string? ResolveSnowSeasonEventSelectionKey(EventOption option)
    {
        var description = option.Description.Replace(" ", string.Empty, StringComparison.Ordinal);
        return description.Contains("领受计划的指示", StringComparison.Ordinal)
            || description.Contains("傾受計劃的指示", StringComparison.Ordinal)
            ? "领受计划的指示"
            : description.Contains("精密加工", StringComparison.Ordinal)
              || description.Contains("记忆雕琢", StringComparison.Ordinal)
              || description.Contains("記憶雕琢", StringComparison.Ordinal)
              || description.Contains("雕琢记忆", StringComparison.Ordinal)
              || description.Contains("雕琢記憶", StringComparison.Ordinal)
                ? "精密加工记忆"
                : description.Contains("离开", StringComparison.Ordinal)
                  || description.Contains("離開", StringComparison.Ordinal)
                  || description.Contains("事件结束", StringComparison.Ordinal)
                  || description.Contains("事件結束", StringComparison.Ordinal)
                    ? "离开"
                    : null;
    }

    private static void ResetSnowMemoryAttempts(ChaosRunState state)
    {
        state.SnowMemoryRefreshAttempts.Clear();
        state.SnowMemoryRefreshAttempts.AddRange(Enumerable.Repeat(0, SnowMemorySlotLimit));
        state.SnowMemoryLastRemaining.Clear();
        state.SnowMemoryLastRemaining.AddRange(Enumerable.Repeat(-1, SnowMemorySlotLimit));
        state.SnowMemoryExhausted.Clear();
        state.SnowMemoryExhausted.AddRange(Enumerable.Repeat(false, SnowMemorySlotLimit));
        state.SnowMemoryUnchangedStreak.Clear();
        state.SnowMemoryUnchangedStreak.AddRange(Enumerable.Repeat(0, SnowMemorySlotLimit));
        state.SnowMemoryRefreshLimit = 0;
        state.SnowCardSelectionWaitLogged = false;
        state.SnowSelectedMemoryName = string.Empty;
    }

    private static bool IsSnowWhiteMemoryPage(ChaosModePage page)
        => FindSnowLine(page, "纯白的记忆") is not null;

    private static void ObserveSnowWhiteMemoryLifecycle(ChaosModePage page, bool hasRecognizedRoute)
    {
        if (!IsSnowboundPromiseSeason(page))
        {
            return;
        }

        ClearSnowPhaseOnRoutePage(page);

        var state = page.State;
        if (IsSnowWhiteMemoryPage(page))
        {
            if (!state.SnowWhiteMemoryPageActive)
            {
                state.SnowWhiteMemoryPageActive = true;
                state.SnowWhiteMemoryInputSent = false;
                state.SnowWhiteMemoryInputFrameSequence = 0;
                state.SnowWhiteMemorySessionVersion++;
            }
            else if (state.SnowWhiteMemoryInputSent
                     && page.FrameSequence - state.SnowWhiteMemoryInputFrameSequence
                         >= GetActionRecoveryWaitFrames(page))
            {
                page.Context.LogInfo(
                    "纯白的记忆关闭动作后页面长时间未变化，释放单页点击门闩并允许重新点击。",
                    "warning");
                state.SnowWhiteMemoryInputSent = false;
                state.SnowWhiteMemoryInputFrameSequence = 0;
            }

            return;
        }

        // 单帧 OCR 漏识别时保留会话，只有页面已切换到其他可识别路由后才允许下一次进入重新点击。
        if (state.SnowWhiteMemoryPageActive && hasRecognizedRoute)
        {
            state.SnowWhiteMemoryPageActive = false;
        }
    }

    private static bool IsSnowMemorySelectionPage(ChaosModePage page)
    {
        // Python handle_memory_card_select a2 (utils_chaos.py:231) 只看标题区域；C# 也接受其他位置的
        // 「选择铭刻的记忆」文字（原有行为），繁中服另认「选择刻印的记忆」。
        if (FindSnowMemorySelectTitleLine(page) is not null || HasSnowMemorySelectTitle(page))
        {
            return true;
        }

        // Python handle_memory_process a2/a3 (utils_chaos.py:82-87)：加工记忆三选一按标题区域识别。
        if (IsMemoryProcessPickerTitlePage(page))
        {
            return true;
        }

        // The 加工记忆 picker has no "选择铭刻的记忆" title; it is recognised by the phase set
        // when the 加工记忆 button was clicked plus the "查看原件" control that only that page has.
        if (IsSnowPrecisionCardChoicePage(page))
        {
            return true;
        }

        return page.State.SnowSeasonPhase == SnowSeasonPhase.PlanCardSelected
               && FindActiveFooterConfirmBox(page) is not null;
    }

    /// <summary>The "加工记忆" card picker (three cards side by side, "查看原件" top-right).</summary>
    private static bool IsSnowPrecisionCardChoicePage(ChaosModePage page)
    {
        // Structural detection: the task may be attached while the picker is already open
        // (the phase then never got set by the 加工记忆 click), and the title "加工记忆" alone
        // also appears on the overview page. "查看原件" plus two or more 记忆 titles exist only
        // on the picker.
        if (FindSnowLine(page, "查看原件") is null
            || FindSnowLine(page, "加工记忆") is null)
        {
            return false;
        }

        var memoryTitles = page.Recognized.Lines.Count(line =>
            NormalizeSnowMatchText(line.Text).StartsWith("记忆", StringComparison.Ordinal));
        return memoryTitles >= 2;
    }

    private static bool IsSnowPrecisionMemoryPage(ChaosModePage page)
        => page.State.SnowSeasonPhase == SnowSeasonPhase.PrecisionCardChoice
           || IsMemoryProcessPickerTitlePage(page)
           || (FindSnowLine(page, "选择铭刻的记忆") is not null
               && FindSnowLine(page, "加工记忆") is not null);

    private static bool IsSnowMemberSelectionPage(ChaosModePage page)
    {
        if (page.State.SnowSeasonPhase != SnowSeasonPhase.PlanMemberChoice)
        {
            return false;
        }

        return FindSnowLine(page, "主战员") is not null
               || FindActiveFooterConfirmBox(page) is not null
               || FindFeatureOne(page, "target_member_large") is not null;
    }

    private static bool IsSnowPrecisionActionPage(ChaosModePage page)
    {
        // Routing stays OCR-based on purpose: this predicate runs for every frame, and a
        // full-screen match of two 250x76 templates per frame would cost hundreds of ms.
        // The templates are only used once the page is routed here.
        // The 加工记忆 picker also contains a "加工记忆" title, so it must not be treated as
        // the action page ("查看原件" only exists on the picker).
        // Python handle_precision_memory_process a2 (utils_chaos.py:1376) 认标题区域的
        // 「精密加工记忆 / 精密加工 / 记忆雕琢」；C# 另外认按钮文字（原有行为）。繁中服的
        // 「记忆雕琢 / 记忆加工」也算（zh_tw.py:21、23）。
        return FindSnowMemorySelectTitleLine(page) is null
               && FindSnowLine(page, "查看原件") is null
               && !IsMemoryProcessPickerTitlePage(page)
               && RecognizeEventOptions(page).Count == 0
               && (HasPrecisionMemoryTitle(page)
                   || page.Recognized.Lines.Any(line =>
                       ContainsMemoryProcessTerm(page, line.Text)
                       && !ContainsPrecisionButtonTerm(page, line.Text))
                   || page.Recognized.Lines.Any(line => ContainsPrecisionButtonTerm(page, line.Text)));
    }

    /// <summary>
    /// The two processing buttons, located by template. OCR cannot separate them from the
    /// identical header banners ("加工记忆" also appears as a title above the description),
    /// which is why the click used to land on the title instead of the button.
    /// Measured on a live 1616x939 frame: the real buttons score 1.0000, the title banners
    /// 0.59/0.65 and the opposite button 0.68/0.73 — 0.85 separates them cleanly.
    /// </summary>
    private const string MemoryProcessFeatureName = "memory_process";
    private const string MemoryFineProcessFeatureName = "memory_fine_process";
    private const double MemoryActionThreshold = 0.85;
    private static readonly FeatureScaleRange MemoryActionScales = new(0.95, 1.05, 0.025);

    /// <summary>
    /// Bottom action band that contains both buttons (measured y 0.755–0.836 on a live frame).
    /// Restricting the search keeps it fast and excludes the identical title banners higher up.
    /// </summary>
    private static readonly RelativeRegion MemoryActionRegion = new(0.0, 0.70, 1.0, 0.88);

    /// <summary>
    /// Wider band for the OCR fallback: the real buttons sit at y 0.755-0.836, but older frames
    /// and tests put the labels lower. It still excludes the title banners at y~0.13.
    /// </summary>
    private static readonly RelativeRegion MemoryActionTextRegion = new(0.0, 0.55, 1.0, 0.99);

    private static RelativePoint? FindMemoryActionPoint(ChaosModePage page, string featureName)
    {
        var feature = FindFeatureOne(
            page,
            featureName,
            MemoryActionRegion,
            MemoryActionThreshold,
            MemoryActionScales);
        return feature is null ? null : new RelativePoint(
            feature.CenterX(page.Frame.Width),
            feature.CenterY(page.Frame.Height));
    }

    /// <summary>Frame limit before a stuck confirm wait is abandoned.</summary>
    private const int SnowSeasonConfirmWaitFrameLimit = 6;

    private static OcrTextLine? FindSnowResultSplashLine(ChaosModePage page)
        => page.Recognized.Lines
            .Where(line =>
                line.Text.Contains("点击屏幕可关闭", StringComparison.Ordinal)
                || line.Text.Contains("點擊螢幕可關閉", StringComparison.Ordinal))
            .OrderByDescending(line => line.Score)
            .FirstOrDefault();

    /// <summary>
    /// Python handle_go_to_memory_end (utils_chaos.py:1321)：右下区域含「记忆之末」的文字框，或区域文字拼起来含
    /// 「记忆之末」。C# 另外接受其他位置的「前往记忆之末」（原有行为）。
    /// </summary>
    private static bool IsSnowMemoryEndPage(ChaosModePage page)
        => FindMemoryEndButtonLine(page) is not null
           || HasMemoryEndRegionText(page)
           || FindSnowLine(page, "前往记忆之末") is not null;

    private static bool IsSnowEventWithoutIconPage(ChaosModePage page)
    {
        if (!IsSnowboundPromiseSeason(page)
            || IsRouteSelectionPage(page)
            || RecognizeEventOptions(page).Count > 0
            || FindFeatureOne(page, "taskreward") is not null
            || EventFeatureNames.Any(name => FindFeatureOne(page, name, EventOptionsRegion) is not null))
        {
            return false;
        }

        // 记忆加工/加工记忆这类页面有自己的处理分支；它们没有事件图标、也没有事件选项，
        // 之前会被"无图标事件"兜底逻辑误判成事件页而一直按 F1（页面纹丝不动）。
        foreach (var nonEventTitle in new[]
                 {
                     "\u52a0\u5de5\u8bb0\u5fc6",
                     "\u7cbe\u5bc6\u52a0\u5de5",
                     "\u79bb\u5f00",
                     "\u7cbe\u5bc6\u52a0\u5de5\u5b8c\u6210"
                 })
        {
            if (FindTextAnywhere(page, GameText(page, nonEventTitle)) is not null)
            {
                return false;
            }
        }

        var title = RegionText(page, SnowEventTitleRegion);
        if (ContainsSnowText(page, title, "事件")
            || FindSnowLine(page, "铭刻的记忆") is not null)
        {
            return true;
        }

        // 玩家刚从路线图选择事件节点时，事件标题本身不一定包含“事件”二字。
        // 此时只接受已有标题文本、且没有任何事件图标/选项的落地页，避免在空白过场帧误按 F1。
        return page.State.PendingEventLanding
               && string.Equals(page.State.NodeType, "事件", StringComparison.Ordinal)
               && !string.IsNullOrWhiteSpace(title)
               && FindTextAnywhere(page, GameText(page, "点击屏幕")) is not null;
    }

    private static async ValueTask<bool> HandleSnowWhiteMemoryAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindSnowLine(page, "纯白的记忆");
        if (line is null)
        {
            return false;
        }

        var state = page.State;
        if (state.SnowWhiteMemoryInputSent)
        {
            page.Context.LogDebug("纯白的记忆本次页面已点击关闭，等待页面变化，不重复点击。");
            return true;
        }

        var closeHint = FindSnowLine(page, "点击屏幕可关闭");
        if (closeHint is not null)
        {
            page.Context.LogInfo("检测到纯白的记忆，点击“点击屏幕可关闭”。", "activity");
            await ClickTextAsync(
                    page,
                    closeHint,
                    "点击纯白的记忆关闭提示",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            page.Context.LogInfo("检测到纯白的记忆，未找到关闭提示，点击屏幕中心兜底。", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.5, 0.5),
                    "点击纯白的记忆画面跳过",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        state.SnowWhiteMemoryInputSent = true;
        state.SnowWhiteMemoryInputFrameSequence = page.FrameSequence;
        return true;
    }

    private static async ValueTask<bool> HandleSnowMemorySelectionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsSnowMemorySelectionPage(page))
        {
            return false;
        }

        var state = page.State;
        var pickerEvidence = IsMemoryProcessPickerTitlePage(page) || IsSnowPrecisionCardChoicePage(page);
        var precision = IsSnowPrecisionMemoryPage(page)
                        || pickerEvidence
                        || state.SnowSeasonPhase is SnowSeasonPhase.PrecisionEventSelected
                            or SnowSeasonPhase.PrecisionCardConfirmed;
        // Python handle_memory_process a4 (utils_chaos.py:91)：认出加工记忆页面就记
        // memory_process_done / precision_memory_visited，回到记忆雕琢页面不再点「记忆加工」。
        if (pickerEvidence)
        {
            state.MemoryProcessDone = true;
            state.PrecisionMemoryVisited = true;
        }

        var phaseBeforeFrame = state.SnowSeasonPhase;
        if (precision)
        {
            // Only bootstrap the phase; a later precision phase must survive this frame.
            if (state.SnowSeasonPhase is SnowSeasonPhase.None or SnowSeasonPhase.PrecisionCardChoice)
            {
                state.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardChoice;
            }

            // Python handle_memory_process b2-b7 (utils_chaos.py:117-137)：新词条单卡展示 / 确认已变橙。
            if (await TryHandleMemoryProcessResultAsync(page, phaseBeforeFrame, cancellationToken)
                    .ConfigureAwait(false))
            {
                return true;
            }
        }
        else if (state.SnowSeasonPhase is SnowSeasonPhase.None or SnowSeasonPhase.PlanMemoryChoice)
        {
            state.SnowSeasonPhase = SnowSeasonPhase.PlanMemoryChoice;
        }

        // 加工记忆: the card was clicked, now confirm it with the bottom-right 确认/免费 button.
        if (precision && state.SnowSeasonPhase == SnowSeasonPhase.PrecisionEventSelected)
        {
            var precisionConfirm = FindActiveFooterConfirmBox(page);
            if (precisionConfirm is not null)
            {
                await ClickFooterConfirmAsync(
                        page,
                        precisionConfirm,
                        "确认选择的加工记忆卡牌",
                        cancellationToken)
                    .ConfigureAwait(false);
                state.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardConfirmed;
                state.ResetRecognitionMiss(SnowPrecisionCardConfirmMissKey);
                MarkSnowInput(state);
                return true;
            }

            var confirmMiss = state.IncrementRecognitionMiss(SnowPrecisionCardConfirmMissKey);
            if (confirmMiss < 2)
            {
                if (!state.SnowCardSelectionWaitLogged)
                {
                    state.SnowCardSelectionWaitLogged = true;
                    page.Context.LogDebug("加工记忆卡牌已选择，等待确认按钮出现。");
                }

                return true;
            }

            state.ResetRecognitionMiss(SnowPrecisionCardConfirmMissKey);
            // Python handle_memory_process d6 (utils_chaos.py:172)：找不到确认按钮时点固定确认位置 (0.885, 0.935)。
            await ClickPointAsync(
                    page,
                    MemoryProcessConfirmFallbackPoint,
                    "确认选择的加工记忆卡牌（固定热点兜底）",
                    cancellationToken)
                .ConfigureAwait(false);
            state.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardConfirmed;
            MarkSnowInput(state);
            return true;
        }

        // 加工记忆: confirmation was sent; wait for the main processing page to come back.
        if (precision && state.SnowSeasonPhase == SnowSeasonPhase.PrecisionCardConfirmed)
        {
            // The confirmation ends on a full-screen card splash ("点击屏幕可关闭"). The phase
            // used to wait here forever for the main page, so the bot froze on the splash.
            // Safety net: never wait on this phase longer than a few frames.
            if (state.SnowSeasonConfirmFrameSequence > 0
                && page.FrameSequence - state.SnowSeasonConfirmFrameSequence
                    > SnowSeasonConfirmWaitFrameLimit)
            {
                state.SnowSeasonPhase = SnowSeasonPhase.None;
                state.SnowSeasonConfirmFrameSequence = 0;
                page.Context.LogInfo(
                    "加工记忆确认后超过等待上限仍未回到主页面，重置阶段重新识别。",
                    "warning");
                return true;
            }

            if (!HasRecentSnowInput(state))
            {
                var retryConfirm = FindActiveFooterConfirmBox(page);
                if (retryConfirm is not null)
                {
                    await ClickFooterConfirmAsync(
                            page,
                            retryConfirm,
                            "重试确认选择的加工记忆卡牌",
                            cancellationToken)
                        .ConfigureAwait(false);
                    MarkSnowInput(state);
                }
            }

            if (state.SnowSeasonConfirmFrameSequence == 0)
            {
                state.SnowSeasonConfirmFrameSequence = page.FrameSequence;
            }

            page.Context.LogDebug("加工记忆确认已下发，等待回到加工记忆主页面。");
            return true;
        }

        if (!precision
            && state.SnowSeasonPhase is SnowSeasonPhase.PlanCardSelected or SnowSeasonPhase.PlanMemberChoice)
        {
            // Use the bound confirm templates: orange = a card is selected, grey = nothing is.
            // Clicking a grey button does nothing and used to leave the flow waiting forever.
            var confirmState = FindFooterConfirmButtonState(page);
            if (confirmState.State == ConfirmButtonState.Disabled)
            {
                state.SnowSeasonPhase = SnowSeasonPhase.PlanMemoryChoice;
                state.SnowCardSelectionWaitFrames = 0;
                state.SnowCardSelectionWaitLogged = false;
                page.Context.LogInfo(
                    "确认按钮为灰色（未选中卡牌），回到选卡重新选择。",
                    "warning");
                return true;
            }

            var confirm = confirmState.Point;

            if (confirm is null)
            {
                if (!state.SnowCardSelectionWaitLogged)
                {
                    state.SnowCardSelectionWaitLogged = true;
                    page.Context.LogDebug("铭刻记忆卡牌已选择，等待确认按钮或主战员页面出现。");
                }

                state.SnowCardSelectionWaitFrames++;
                if (state.SnowCardSelectionWaitFrames >= 4)
                {
                    state.SnowCardSelectionWaitFrames = 0;
                    page.Context.LogInfo(
                        "铭刻记忆未识别到确认按钮，按底部固定位置点击确认。",
                        "warning");
                    await ClickPointAsync(
                            page,
                            FooterConfirmButtonHotspot,
                            "确认选择的铭刻记忆（固定位置）",
                            cancellationToken)
                        .ConfigureAwait(false);
                    state.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;
                    MarkSnowInput(state);
                }

                return true;
            }

            if (state.SnowSeasonPhase == SnowSeasonPhase.PlanMemberChoice
                && HasRecentSnowInput(state))
            {
                page.Context.LogDebug("铭刻记忆确认已下发，等待主战员选择页面。");
                return true;
            }

            await ClickPointAsync(
                    page,
                    confirm.Value,
                    "确认选择的铭刻记忆",
                    cancellationToken)
                .ConfigureAwait(false);
            if (page.State.LastClickBlocked)
            {
                return true;
            }

            state.SnowSeasonPhase = SnowSeasonPhase.PlanMemberChoice;
            MarkSnowInput(state);
            return true;
        }

        // Python handle_memory_card_select b3-b6 (utils_chaos.py:246-255)：带 target 钉子标记的卡最优先。
        if (!precision
            && await TrySelectSnowMemoryTargetAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Python handle_memory_process c1-d7 (utils_chaos.py:139-182)：按加工记忆词条选卡，未命中
        // （包括没有任何词条）点跳过。加工记忆三选一到这里就处理完，下面只剩铭刻记忆。
        if (precision)
        {
            return await TryHandleMemoryProcessSelectionAsync(page, cancellationToken).ConfigureAwait(false);
        }

        var candidates = ReadSnowMemoryCandidates(page, includeRefreshButtons: !precision);
        if (candidates.Count == 0)
        {
            var candidateMiss = state.IncrementRecognitionMiss(SnowMemoryCandidateMissKey);
            if (candidateMiss < SnowMemoryRecognitionMaxFrames)
            {
                page.Context.LogInfo(
                    $"铭刻记忆页面未识别到候选卡牌，等待下一帧（{candidateMiss}/{SnowMemoryRecognitionMaxFrames}）。",
                    "warning");
                return true;
            }

            // Bounded: hand the frame back so another route can act instead of waiting forever.
            state.ResetRecognitionMiss(SnowMemoryCandidateMissKey);
            page.Context.LogInfo(
                $"铭刻记忆页面连续{SnowMemoryRecognitionMaxFrames}帧未识别到候选卡牌，放弃本次选择，交给后续路由处理。",
                "warning");
            return false;
        }
        state.ResetRecognitionMiss(SnowMemoryCandidateMissKey);

        LogSnowMemoryCandidates(page, precision, candidates);
        var recognizedCandidates = candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.OcrText))
            .ToArray();
        if (recognizedCandidates.Length == 0)
        {
            var textMiss = state.IncrementRecognitionMiss(SnowMemoryTextMissKey);
            if (textMiss < SnowMemoryRecognitionMaxFrames)
            {
                page.Context.LogInfo(
                    $"铭刻记忆候选卡牌文字识别为空，等待下一帧（{textMiss}/{SnowMemoryRecognitionMaxFrames}）。",
                    "warning");
                return true;
            }

            state.ResetRecognitionMiss(SnowMemoryTextMissKey);
            page.Context.LogInfo(
                $"铭刻记忆候选卡牌文字连续{SnowMemoryRecognitionMaxFrames}帧为空，放弃本次选择，交给后续路由处理。",
                "warning");
            return false;
        }
        state.ResetRecognitionMiss(SnowMemoryTextMissKey);

        var priorityKey = ChaosModeConfigSchema.SnowMemoryPriorityKey;

        // Python handle_memory_card_select b7-b11 (utils_chaos.py:257-266)：命中「指定记忆卡牌」
        // （C# 键「选择铭刻的记忆」，可填多项，按顺序匹配 卡名 +「：:」+ 描述）。
        var chosen = FindConfiguredSnowMemoryCandidate(
            page,
            recognizedCandidates,
            ReadMemoryKeywordItems(page, priorityKey));
        if (chosen is not null)
        {
            if (!precision)
            {
                ClearMemoryEscape(page);
            }

            await SelectSnowMemoryCandidateAsync(
                    page,
                    chosen,
                    precision,
                    $"命中配置「{priorityKey}」",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (!precision)
        {
            var refreshCandidates = candidates
                .Where(candidate => candidate.RefreshLine is not null)
                .ToArray();

            // No "wait until all three slots are recognised" gate: on this page the refresh
            // rows exist, and OCR routinely reads only one or two of them. Work with what
            // was recognised; a slot is finished when its remaining count stops changing.
            state.ResetRecognitionMiss(SnowMemorySlotsActionKey);
            state.ResetRecognitionMiss(SnowMemoryRefreshLimitActionKey);

            EnsureSnowMemoryAttempts(state);
            var observedRefreshLimit = refreshCandidates
                .Where(candidate =>
                    candidate.RefreshRemaining.HasValue
                    && candidate.RefreshLimit.HasValue)
                .Select(candidate => candidate.RefreshLimit!.Value)
                .DefaultIfEmpty(0)
                .Max();
            if (observedRefreshLimit > 0)
            {
                state.SnowMemoryRefreshLimit = Math.Max(
                    state.SnowMemoryRefreshLimit,
                    observedRefreshLimit);
            }

            var attemptCap = state.SnowMemoryRefreshLimit > 0
                ? state.SnowMemoryRefreshLimit
                : SnowMemoryRefreshAttemptCap;

            foreach (var candidate in refreshCandidates)
            {
                var refreshLine = candidate.RefreshLine;
                if (refreshLine is null)
                {
                    continue;
                }

                var slot = candidate.Index;
                state.EnsureSnowMemorySlot(slot);
                var remaining = candidate.RefreshRemaining;

                // "Clicked and nothing moved": the remaining count is identical to what it
                // was when this slot was last clicked. One unchanged frame is not proof —
                // the click may have landed late or missed — so retry once before giving up.
                if (remaining.HasValue
                    && state.SnowMemoryRefreshAttempts[slot] > 0
                    && state.SnowMemoryLastRemaining[slot] == remaining.Value)
                {
                    state.SnowMemoryUnchangedStreak[slot]++;
                    if (state.SnowMemoryUnchangedStreak[slot] >= SnowMemoryUnchangedRetryFrames)
                    {
                        if (!state.SnowMemoryExhausted[slot])
                        {
                            state.SnowMemoryExhausted[slot] = true;
                            page.Context.LogInfo(
                                $"铭刻记忆第{slot + 1}张连续{state.SnowMemoryUnchangedStreak[slot]}次重新搜索后次数未变化（仍为{remaining.Value}），判定该槽位已无可刷新。",
                                "activity");
                        }

                        continue;
                    }

                    page.Context.LogInfo(
                        $"铭刻记忆第{slot + 1}张重新搜索后次数未变化（仍为{remaining.Value}），重试一次。",
                        "activity");
                }
                else
                {
                    state.SnowMemoryUnchangedStreak[slot] = 0;
                }

                if (state.SnowMemoryExhausted[slot])
                {
                    // 只有"确认剩余为 0"或"达到点击上限"才算耗尽。OCR 读不到剩余次数时
                    // 必须允许继续尝试，否则这个槽位会被永久跳过——一次"重新搜索"都不会点。
                    if (remaining is null or > 0
                        && state.SnowMemoryRefreshAttempts[slot] < attemptCap)
                    {
                        state.SnowMemoryExhausted[slot] = false;
                        page.Context.LogInfo(
                            $"铭刻记忆第{slot + 1}张此前被判为无可刷新，但剩余次数={remaining?.ToString() ?? "未识别"}，恢复尝试重新搜索。",
                            "activity");
                    }
                    else
                    {
                        page.Context.LogInfo(
                            $"铭刻记忆第{slot + 1}张已判定无可刷新（剩余={remaining?.ToString() ?? "未识别"}，已点{state.SnowMemoryRefreshAttempts[slot]}/{attemptCap}次），跳过该槽位。",
                            "debug");
                        continue;
                    }
                }

                if (remaining is <= 0)
                {
                    state.SnowMemoryExhausted[slot] = true;
                    page.Context.LogInfo(
                        $"铭刻记忆第{slot + 1}张剩余搜索次数为 0，判定无可刷新。",
                        "activity");
                    continue;
                }

                if (state.SnowMemoryRefreshAttempts[slot] >= attemptCap)
                {
                    state.SnowMemoryExhausted[slot] = true;
                    page.Context.LogInfo(
                        $"铭刻记忆第{slot + 1}张重新搜索已达 {attemptCap} 次上限，判定该槽位结束。",
                        "activity");
                    continue;
                }

                state.SnowMemoryRefreshAttempts[slot]++;
                if (remaining.HasValue)
                {
                    state.SnowMemoryLastRemaining[slot] = remaining.Value;
                }

                MarkSnowInput(state);
                page.Context.LogInfo(
                    $"铭刻记忆未命中配置，点击第{slot + 1}张卡牌的重新搜索（{state.SnowMemoryRefreshAttempts[slot]}/{attemptCap}，OCR剩余{remaining?.ToString() ?? "未识别"}）。",
                    "activity");
                await ClickTextAsync(
                        page,
                        refreshLine,
                        $"重新搜索第{slot + 1}张铭刻记忆",
                        cancellationToken)
                    .ConfigureAwait(false);
                if (page.State.LastClickBlocked)
                {
                    // The freshness check dropped this click, so the game never refreshed:
                    // refund the budget and do not let it look like "refresh did nothing".
                    state.SnowMemoryRefreshAttempts[slot]--;
                    state.SnowMemoryUnchangedStreak[slot] = 0;
                    page.Context.LogInfo(
                        $"重新搜索第{slot + 1}张的点击被画面校验拦下，本次不计入刷新次数（{state.SnowMemoryRefreshAttempts[slot]}/{attemptCap}）。",
                        "warning");
                }

                return true;
            }

            // Python handle_memory_card_select c2/c3 (utils_chaos.py:270-277)：要退出本局之前，
            // 先确认卡面和刷新按钮都加载完（最多再等 2 帧）。
            // Python e1-e4 (utils_chaos.py:293-303)：刷新用尽仍未命中 → memory_escape_pending，第一次点右上角。
            if (ShouldWaitForSnowMemoryLoad(page, candidates, refreshCandidates)
                || await TryBeginSnowMemoryEscapeAsync(page, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        // Python handle_memory_card_select e5/e6 (utils_chaos.py:305-310)：已点过右上角仍在弹窗里时，
        // 随机选一张卡关掉弹窗，之后由 pending-memory-escape 点菜单逃脱（「选择铭刻的记忆」留空时也一样）。
        // 同一屏只摇一次：每次重试都重新随机会让目标来回跳，点击被拦后永远提交不了。
        var memoryStateKey = page.Observation.StateKey.Value;
        SnowMemoryCandidate? randomChoice = null;
        if (memoryStateKey.Length > 0
            && string.Equals(page.State.SnowMemoryRandomStateKey, memoryStateKey, StringComparison.Ordinal)
            && page.State.SnowMemoryRandomName is { Length: > 0 } rememberedMemory)
        {
            randomChoice = recognizedCandidates.FirstOrDefault(candidate =>
                string.Equals(candidate.OcrText, rememberedMemory, StringComparison.Ordinal)
                || string.Equals(candidate.OcrText, rememberedMemory, StringComparison.Ordinal));
        }

        if (randomChoice is null)
        {
            randomChoice = recognizedCandidates[Random.Shared.Next(recognizedCandidates.Length)];
            page.State.SnowMemoryRandomStateKey = memoryStateKey;
            page.State.SnowMemoryRandomName = randomChoice.OcrText;
        }

        chosen = randomChoice;
        await SelectSnowMemoryCandidateAsync(
                page,
                chosen,
                precision,
                precision ? "加工记忆未命中配置，随机选择" : "重新搜索耗尽后随机选择",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static async ValueTask SelectSnowMemoryCandidateAsync(
        ChaosModePage page,
        SnowMemoryCandidate candidate,
        bool precision,
        string reason,
        CancellationToken cancellationToken)
    {
        await ClickPointAsync(
                page,
                candidate.ClickPoint,
                $"选择铭刻记忆「{candidate.OcrText}」：{reason}",
                cancellationToken)
            .ConfigureAwait(false);
        if (page.State.LastClickBlocked)
        {
            // The freshness check dropped the card click: nothing is selected in game, so the
            // confirm button would stay grey. Do not advance the phase.
            page.Context.LogInfo(
                $"选择铭刻记忆「{candidate.OcrText}」的点击被画面校验拦下，本帧不进入确认阶段。",
                "warning");
            return;
        }

        page.State.SnowSelectedMemoryName = candidate.OcrText;
        page.State.SnowCardSelectionWaitLogged = false;
        page.State.SnowSeasonPhase = precision
            ? SnowSeasonPhase.PrecisionEventSelected
            : SnowSeasonPhase.PlanCardSelected;
        MarkSnowInput(page.State);
    }

    private static async ValueTask<bool> HandleSnowMemberSelectionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsSnowMemberSelectionPage(page))
        {
            return false;
        }

        var state = page.State;
        var now = ResolveOperationTimestamp(page);
        var activeConfirm = FindActiveFooterConfirmBox(page);
        var candidatePending = state.SnowMemberCandidateClickedAt != default
                               && now - state.SnowMemberCandidateClickedAt
                               < OwnedFooterConfirmationRetryInterval;
        if (activeConfirm is not null && state.SnowMemberAttemptIndex > 0)
        {
            state.SnowMemberAttemptIndex = 0;
            state.SnowMemberCandidateClickedAt = default;
            state.SnowMemberConfirmClickedAt = now;
            state.SnowSeasonPhase = SnowSeasonPhase.None;
            MarkSnowInput(state);
            await ClickFooterConfirmAsync(
                    page,
                    activeConfirm,
                    "确认铭刻记忆主战员",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (candidatePending)
        {
            page.Context.LogDebug("铭刻记忆主战员选择已下发，等待确认按钮。");
            return true;
        }

        var clickPositions = PrioritizeTargetMemberClicks(page, out var targetMatched);
        if (targetMatched && clickPositions.Count > 1)
        {
            // The matched avatar is the only valid target; the remaining positions are the
            // fallback list for "no saved avatar". Clicking a fallback position on this page
            // landed on the card on the left, which the game read as a long press ("查看详情").
            clickPositions = [clickPositions[0]];
        }

        if (clickPositions.Count == 0)
        {
            page.Context.LogInfo("铭刻记忆主战员页面没有可点击候选，本帧不占用消费者。", "warning");
            return false;
        }

        var attemptIndex = state.SnowMemberAttemptIndex;

        if (attemptIndex < 0 || attemptIndex >= clickPositions.Count)
        {
            attemptIndex = 0;
            state.SnowMemberAttemptIndex = 0;
            state.SnowMemberCandidateClickedAt = default;
            page.Context.LogInfo(
                "铭刻记忆主战员候选均已尝试且页面未变化，重新从首个候选开始恢复。",
                "warning");
        }

        var position = clickPositions[attemptIndex];
        state.SnowMemberAttemptIndex = attemptIndex + 1;
        state.SnowMemberCandidateClickedAt = now;
        MarkSnowInput(state);
        await ClickPointAsync(
                page,
                position,
                "选择铭刻记忆主战员",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static async ValueTask<bool> HandleSnowPrecisionActionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsSnowPrecisionActionPage(page))
        {
            return false;
        }

        // Python handle_precision_memory_process (utils_chaos.py:1372)
        var state = page.State;
        // a4 (utils_chaos.py:1385)：认出页面就记 precision_memory_visited，事件对话之后选「离开」。
        state.PrecisionMemoryVisited = true;

        // a6-c4 (utils_chaos.py:1392-1424)：⚙「加工记忆」开启、本节点还没加工过、当前卡没命中词条，
        // 且「记忆加工」按钮可用（橙色）时先点它转换词条。按钮找不到或变灰就直接雕琢。
        // 按钮识别：C# 模板优先（标题横幅里也有同样的字），再用 Python 的左下区域 OCR。
        if (!state.MemoryProcessDone && DecideMemoryProcess(page))
        {
            var processButton = FindMemoryProcessButton(page);
            if (processButton is { Active: true })
            {
                state.MemoryProcessDone = true;
                state.ResetRecognitionMiss(MemoryProcessRetryKey);
                state.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardChoice;
                MarkSnowInput(state);
                page.Context.LogInfo(
                    $"当前卡牌未命中加工记忆词条，点击左侧「记忆加工」转换词条（{processButton.Source}）。",
                    "activity");
                await ClickPointAsync(page, processButton.Point, "点击加工记忆", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            page.Context.LogDebug(
                processButton is null
                    ? "记忆雕琢页面：未找到「记忆加工」按钮，直接雕琢。"
                    : "记忆雕琢页面：「记忆加工」按钮未激活，直接雕琢。");
        }

        // d1/d2 (utils_chaos.py:1431-1440)：雕琢按钮区域出现「完成」= 精密加工已完成，交给「离开」。
        if (FindPrecisionMemoryDoneLine(page) is { } doneLine)
        {
            LogSnowMemoryOnce(
                page,
                "precision-done",
                $"精密加工记忆已完成（按钮「{doneLine.Text}」），跳过点击并交由离开按钮退出。");
            return false;
        }

        // C# 防抖：刚点过精密加工记忆，3 秒内同一页面不重复点（等待确认弹窗或页面刷新）。
        if (state.SnowSeasonPhase == SnowSeasonPhase.PrecisionConfirmPending
            && HasRecentSnowInput(state))
        {
            page.Context.LogDebug("精密加工记忆已下发，等待确认或关闭页面。");
            return true;
        }

        // d3-d6 (utils_chaos.py:1442-1461)：找「精密加工记忆」按钮；变灰（材料用完）交给「离开」。
        var precisionButton = FindPrecisionMemoryButton(page);
        if (precisionButton is null)
        {
            return false;
        }

        if (!precisionButton.Active)
        {
            LogSnowMemoryOnce(page, "precision-grey", "精密加工记忆按钮已变灰（材料耗尽），跳过点击。");
            return false;
        }

        state.SnowSeasonPhase = SnowSeasonPhase.PrecisionConfirmPending;
        MarkSnowInput(state);
        page.Context.LogInfo($"检测到精密加工记忆按钮，点击精密加工（{precisionButton.Source}）。", "activity");
        await ClickPointAsync(page, precisionButton.Point, "点击精密加工记忆", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Python handle_go_to_memory_end (utils_chaos.py:1321)。</summary>
    private static async ValueTask<bool> HandleSnowMemoryEndAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        // a1-a3 (utils_chaos.py:1325-1339)：右下区域 (0.740, 0.850)-(0.995, 0.980) 含「记忆之末」的文字框。
        if (FindMemoryEndButtonLine(page) is { } box)
        {
            page.Context.LogInfo("检测到前往记忆之末按钮，点击进入。", "activity");
            await ClickTextAsync(page, box, "前往记忆之末", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // a4-a6 (utils_chaos.py:1341-1348)：OCR 把按钮文字拆成几个框时，区域文字拼起来匹配，点固定位置。
        if (HasMemoryEndRegionText(page))
        {
            page.Context.LogInfo("检测到前往记忆之末按钮（区域文本匹配），点击进入。", "activity");
            await ClickPointAsync(page, MemoryEndFallbackPoint, "前往记忆之末（固定位置）", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // C# 原有行为：按钮不在 Python 区域时，全屏找「前往记忆之末」。
        var line = FindSnowLine(page, "前往记忆之末");
        if (line is null)
        {
            return false;
        }

        page.Context.LogInfo("检测到前往记忆之末，点击进入。", "activity");
        await ClickTextAsync(page, line, "前往记忆之末", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static async ValueTask<bool> HandleSnowEventWithoutIconAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsSnowEventWithoutIconPage(page))
        {
            return false;
        }

        var fingerprint = page.Observation.Fingerprint.Value;
        if (string.Equals(
                page.State.SnowEventFallbackFingerprint,
                fingerprint,
                StringComparison.Ordinal))
        {
            if (page.FrameSequence - page.State.SnowEventFallbackFrameSequence
                < GetActionRecoveryWaitFrames(page))
            {
                page.Context.LogDebug("当前无图标事件已按过 F1，等待页面变化。");
                return true;
            }

            page.Context.LogInfo(
                "无图标事件按 F1 后页面长时间未变化，释放单页动作门闩并允许再次尝试。",
                "warning");
            page.State.SnowEventFallbackFingerprint = string.Empty;
            page.State.SnowEventFallbackFrameSequence = 0;
        }

        if (page.Context.UiProfile != UiProfile.WindowsPc)
        {
            page.Context.LogInfo("无图标事件仅支持 F1 处理，当前平台忽略。", "warning");
            return false;
        }

        page.State.SnowEventFallbackFingerprint = fingerprint;
        page.State.SnowEventFallbackFrameSequence = page.FrameSequence;
        page.Context.LogInfo("检测到无图标事件，按 F1 继续。", "activity");
        await PressKeyAsync(
                page,
                InputKey.F1,
                "无图标事件按 F1",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static IReadOnlyList<SnowMemoryCandidate> ReadSnowMemoryCandidates(
        ChaosModePage page,
        bool includeRefreshButtons)
    {
        var lines = page.Recognized.Lines;
        if (includeRefreshButtons)
        {
            var refreshLines = new List<OcrTextLine>();
            // Python _find_memory_refresh_actions (utils_chaos.py:189-205) 的刷新关键字还有「刷新」
            // （繁中「重新整理」），只在底部刷新区域内认，避免误认别处的「刷新」。
            foreach (var line in lines
                         .Where(line => ContainsSnowText(page, line.Text, "重新搜索")
                                        || (SnowMemoryRefreshRegion.Contains(line, page.Frame.Width, page.Frame.Height)
                                            && IsSnowMemoryRefreshText(page, line.Text)))
                         .OrderBy(line => line.Region.X + (line.Region.Width / 2d)))
            {
                var x = line.Region.X + (line.Region.Width / 2d);
                if (refreshLines.Any(existing =>
                        Math.Abs(
                            (existing.Region.X + (existing.Region.Width / 2d)) - x)
                        < page.Frame.Width * 0.10))
                {
                    continue;
                }

                refreshLines.Add(line);
                if (refreshLines.Count >= SnowMemorySlotLimit)
                {
                    break;
                }
            }

            if (refreshLines.Count > 0)
            {
                return CreateSnowMemoryCandidatesFromRefreshButtons(page, lines, refreshLines);
            }
        }

        var fallback = new List<SnowMemoryCandidate>(SnowMemorySlotLimit);
        for (var index = 0; index < SnowMemoryFallbackRegions.Length; index++)
        {
            var region = SnowMemoryFallbackRegions[index];
            var regionLines = lines
                .Where(line => region.Contains(line, page.Frame.Width, page.Frame.Height))
                .Where(line => ContainsCjk(line.Text))
                .OrderByDescending(line => line.Score)
                .ThenBy(line => (long)line.Region.Width * line.Region.Height)
                .ToArray();
            if (regionLines.Length == 0)
            {
                continue;
            }

            var clickLine = FindSnowMemoryCardClickAnchor(page, regionLines);
            if (clickLine is null)
            {
                continue;
            }

            var clickPoint = new RelativePoint(
                (clickLine.Region.X + (clickLine.Region.Width / 2d)) / page.Frame.Width,
                (clickLine.Region.Y + (clickLine.Region.Height / 2d)) / page.Frame.Height);
            fallback.Add(new SnowMemoryCandidate(
                index,
                SnowMemoryDisplayName(page, regionLines),
                clickPoint.Clamp(),
                null,
                null,
                null,
                region,
                SnowMemoryDescription(page, regionLines)));
        }

        return fallback;
    }

    /// <summary>
    /// Name used for priority matching: the card's "记忆：xxx" title line. Concatenating
    /// the whole card region produced blobs that mixed several cards' body text (and, when
    /// only some refresh rows were recognised, spanned the entire page), which can match a
    /// configured name that belongs to a different card.
    /// </summary>
    private static string SnowMemoryDisplayName(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> cardLines)
    {
        var title = FindSnowMemoryCardTitleAnchor(page, cardLines);
        return title is not null
            ? title.Text.Trim()
            : string.Concat(cardLines.Select(line => line.Text.Trim()));
    }

    /// <summary>
    /// The card body (everything in the column except the title, refresh row and counters), top to
    /// bottom. Python matches keywords against 卡名 +「：:」+ 描述 (utils_chaos.py:73, 259).
    /// </summary>
    private static string SnowMemoryDescription(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> cardLines)
    {
        var title = FindSnowMemoryCardTitleAnchor(page, cardLines);
        return string.Concat(cardLines
            .Where(line => !ReferenceEquals(line, title) && IsSnowMemoryCardBodyAnchorLine(page, line))
            .OrderBy(line => line.Region.Y)
            .ThenBy(line => line.Region.X)
            .Select(line => line.Text.Trim()));
    }

    private static OcrTextLine? FindSnowMemoryCardClickAnchor(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> lines)
        => FindSnowMemoryCardTitleAnchor(page, lines)
           ?? lines
               .Where(line => IsSnowMemoryCardBodyAnchorLine(page, line))
               .OrderBy(line => line.Region.Y)
               .ThenByDescending(line => (long)line.Region.Width * line.Region.Height)
               .FirstOrDefault();

    private static OcrTextLine? FindSnowMemoryCardTitleAnchor(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> lines)
        => lines
            .Where(line => IsSnowMemoryCardTitleLine(page, line))
            .OrderByDescending(line => line.Score)
            .ThenBy(line => line.Region.Y)
            .FirstOrDefault();

    private static bool IsSnowMemoryCardTitleLine(ChaosModePage page, OcrTextLine line)
    {
        if (page.Frame.Height <= 0)
        {
            return false;
        }

        var normalized = NormalizeSnowMatchText(line.Text);
        var hasMemoryTitle = normalized.StartsWith("记忆", StringComparison.Ordinal)
                             || normalized.StartsWith("記憶", StringComparison.Ordinal);
        var hasMemoryName = normalized.Length > 2;
        var centerY = (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
        return hasMemoryTitle && hasMemoryName && centerY >= 0.12 && centerY <= 0.45;
    }

    private static bool IsSnowMemoryCardBodyAnchorLine(ChaosModePage page, OcrTextLine line)
    {
        if (page.Frame.Height <= 0 || !ContainsCjk(line.Text))
        {
            return false;
        }

        var normalized = NormalizeSnowMatchText(line.Text);
        if (normalized is "记忆" or "記憶"
            || normalized.StartsWith("选择铭刻的记忆", StringComparison.Ordinal)
            || normalized.StartsWith("選擇銘刻的記憶", StringComparison.Ordinal)
            || normalized.Contains("重新搜索", StringComparison.Ordinal)
            || TryParseSnowRefreshCounter(line.Text, out _, out _))
        {
            return false;
        }

        var centerY = (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
        return centerY >= 0.12 && centerY <= 0.72;
    }

    private static IReadOnlyList<SnowMemoryCandidate> CreateSnowMemoryCandidatesFromRefreshButtons(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyList<OcrTextLine> refreshLines)
    {
        // Cards live in three fixed columns. Regions are taken from those columns rather
        // than from midpoints between refresh labels: when only one or two labels are
        // recognised the midpoint approach stretches the outer regions across the whole
        // page, which concatenates every card's text into a single unmatcheable blob.
        var centersPx = refreshLines
            .Select(line => line.Region.X + (line.Region.Width / 2d))
            .ToArray();
        var pairedCounters = PairSnowRefreshCounters(page, lines, centersPx);

        var assignedRefresh = new OcrTextLine?[SnowMemoryFallbackRegions.Length];
        var assignedCounter = new (int Remaining, int Limit)?[SnowMemoryFallbackRegions.Length];
        var usedSlots = new bool[SnowMemoryFallbackRegions.Length];
        for (var index = 0; index < refreshLines.Count; index++)
        {
            var relativeX = centersPx[index] / page.Frame.Width;
            var slot = NearestFreeSnowMemorySlot(relativeX, usedSlots);
            if (slot < 0)
            {
                break;
            }

            usedSlots[slot] = true;
            assignedRefresh[slot] = refreshLines[index];
            assignedCounter[slot] = pairedCounters[index];
        }

        var candidates = new List<SnowMemoryCandidate>(SnowMemoryFallbackRegions.Length);
        for (var slot = 0; slot < SnowMemoryFallbackRegions.Length; slot++)
        {
            var region = SnowMemoryFallbackRegions[slot];
            var refresh = assignedRefresh[slot];
            var cardLines = lines
                .Where(line => region.Contains(line, page.Frame.Width, page.Frame.Height))
                .Where(line => refresh is null
                               || !string.Equals(line.Text, refresh.Text, StringComparison.Ordinal))
                .Where(line => ContainsCjk(line.Text))
                .Where(line => !TryParseSnowRefreshCounter(line.Text, out _, out _))
                .OrderByDescending(line => line.Score)
                .ThenBy(line => line.Region.Y)
                .ToArray();
            if (cardLines.Length == 0)
            {
                continue;
            }

            var clickLine = FindSnowMemoryCardClickAnchor(page, cardLines);
            if (clickLine is null)
            {
                continue;
            }

            var clickPoint = new RelativePoint(
                (clickLine.Region.X + (clickLine.Region.Width / 2d)) / page.Frame.Width,
                (clickLine.Region.Y + (clickLine.Region.Height / 2d)) / page.Frame.Height);
            var inlineRemaining = 0;
            var inlineLimit = 0;
            var hasInlineCounter = refresh is not null
                                   && TryParseSnowRefreshCounter(
                                       refresh.Text,
                                       out inlineRemaining,
                                       out inlineLimit);
            var pairedCounter = assignedCounter[slot];
            candidates.Add(new SnowMemoryCandidate(
                slot,
                SnowMemoryDisplayName(page, cardLines),
                clickPoint.Clamp(),
                refresh,
                hasInlineCounter ? inlineRemaining : pairedCounter?.Remaining,
                hasInlineCounter ? inlineLimit : pairedCounter?.Limit,
                region,
                SnowMemoryDescription(page, cardLines)));
        }

        return candidates;
    }

    /// <summary>Column whose centre is closest to <paramref name="relativeX"/> and not taken yet.</summary>
    private static int NearestFreeSnowMemorySlot(double relativeX, IReadOnlyList<bool> usedSlots)
    {
        var best = -1;
        var bestDistance = double.MaxValue;
        for (var slot = 0; slot < SnowMemoryFallbackRegions.Length; slot++)
        {
            if (slot < usedSlots.Count && usedSlots[slot])
            {
                continue;
            }

            var region = SnowMemoryFallbackRegions[slot];
            var distance = Math.Abs(((region.Left + region.Right) / 2d) - relativeX);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = slot;
            }
        }

        return best;
    }

    private static (int Remaining, int Limit)?[] PairSnowRefreshCounters(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> lines,
        IReadOnlyList<double> refreshCenters)
    {
        var counters = new (int Remaining, int Limit)?[refreshCenters.Count];
        var distances = Enumerable.Repeat(double.MaxValue, refreshCenters.Count).ToArray();
        foreach (var line in lines)
        {
            if (!TryParseSnowRefreshCounter(line.Text, out var remaining, out var limit))
            {
                continue;
            }

            var counterCenter = line.Region.X + (line.Region.Width / 2d);
            var ownerIndex = refreshCenters.Count - 1;
            for (var index = 0; index < refreshCenters.Count; index++)
            {
                if (counterCenter < refreshCenters[index] - (page.Frame.Width * 0.02))
                {
                    ownerIndex = Math.Max(0, index - 1);
                    break;
                }
            }

            var distance = Math.Abs(counterCenter - refreshCenters[ownerIndex]);
            if (distance >= distances[ownerIndex])
            {
                continue;
            }

            distances[ownerIndex] = distance;
            counters[ownerIndex] = (remaining, limit);
        }

        return counters;
    }

    private static bool TryParseSnowRefreshCounter(
        string text,
        out int remaining,
        out int limit)
    {
        var match = Regex.Match(
            text,
            @"(\d+)\s*[/／]\s*(\d+)",
            RegexOptions.CultureInvariant);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out remaining)
            || !int.TryParse(match.Groups[2].Value, out limit))
        {
            remaining = 0;
            limit = 0;
            return false;
        }

        remaining = Math.Max(0, remaining);
        limit = Math.Max(0, limit);
        return true;
    }

    private const string SnowPrecisionCardConfirmMissKey = "snow-precision-card-confirm-miss";

    private static SnowMemoryCandidate? FindConfiguredSnowMemoryCandidate(
        ChaosModePage page,
        IReadOnlyList<SnowMemoryCandidate> candidates,
        IReadOnlyList<string> priorities)
    {
        foreach (var priority in priorities.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var normalizedPriority = NormalizeSnowMatchText(priority);
            if (normalizedPriority.Length == 0)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                var normalizedText = NormalizeSnowMatchText(candidate.OcrText);
                if (normalizedText.Contains(normalizedPriority, StringComparison.Ordinal)
                    || ChaosCardRecognition.IsSubsequence(priority, candidate.OcrText))
                {
                    return candidate;
                }
            }

            // Python is_subsequence(指定记忆卡牌, 卡名 +「：:」+ 描述) (utils_chaos.py:259)：卡名都没命中时
            // 再连描述一起比。C# 先比卡名，避免短关键字在别的卡描述里凑成子序列；比较前去掉空白（Python 不去）。
            var keyword = StripWhitespace(priority);
            foreach (var candidate in candidates)
            {
                if (ChaosCardRecognition.IsSubsequence(
                        keyword,
                        StripWhitespace($"{candidate.OcrText}：:{candidate.Description}")))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static void EnsureSnowMemoryAttempts(ChaosRunState state)
    {
        while (state.SnowMemoryRefreshAttempts.Count < SnowMemorySlotLimit)
        {
            state.SnowMemoryRefreshAttempts.Add(0);
        }
    }

    private static void LogSnowMemoryCandidates(
        ChaosModePage page,
        bool precision,
        IReadOnlyList<SnowMemoryCandidate> candidates)
    {
        page.Context.LogDebug(
            $"{(precision ? "精密加工记忆" : "铭刻记忆")}候选："
            + string.Join(" | ", candidates.Select(candidate =>
                $"#{candidate.Index + 1}「{candidate.OcrText}」剩余搜索={candidate.RefreshRemaining?.ToString() ?? "?"}/{candidate.RefreshLimit?.ToString() ?? "?"}")));
    }

    /// <summary>
    /// Same text, but only inside the bottom action band. The page repeats the button labels as
    /// title banners near the top (y~0.13); matching those clicked the title, nothing happened
    /// and the flow retried forever.
    /// </summary>
    private static OcrTextLine? FindSnowActionBandLine(ChaosModePage page, string simplified)
        => page.Recognized.Lines
            .Where(line => ContainsSnowText(page, line.Text, simplified))
            .Where(line =>
            {
                var centerX = (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width;
                var centerY = (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
                return centerY >= MemoryActionTextRegion.Top
                       && centerY <= MemoryActionTextRegion.Bottom
                       && centerX >= MemoryActionTextRegion.Left
                       && centerX <= MemoryActionTextRegion.Right;
            })
            .OrderByDescending(line => line.Score)
            .FirstOrDefault();

    private static OcrTextLine? FindSnowActionButtonLine(
        ChaosModePage page,
        string includedTerm,
        string excludedTerm)
        => page.Recognized.Lines
            .Where(line => ContainsSnowText(page, line.Text, includedTerm))
            .Where(line => !ContainsSnowText(page, line.Text, excludedTerm))
            .OrderByDescending(line => line.Score)
            .FirstOrDefault();

    private static OcrTextLine? FindSnowLine(ChaosModePage page, string simplified)
        => page.Recognized.Lines.FirstOrDefault(line =>
            ContainsSnowText(page, line.Text, simplified));

    private static bool ContainsSnowText(ChaosModePage page, string actual, string simplified)
        => GameText(page, simplified)
            .Any(expected => actual.Contains(expected, StringComparison.Ordinal));

    private static string NormalizeSnowMatchText(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }

        return builder.ToString();
    }

    private static bool HasRecentSnowInput(ChaosRunState state)
        => state.SnowSeasonLastInputAt != default
           && DateTimeOffset.Now - state.SnowSeasonLastInputAt < SnowActionResponseTimeout;

    private static void MarkSnowInput(ChaosRunState state)
    {
        state.SnowSeasonInputVersion++;
        state.SnowSeasonLastInputAt = DateTimeOffset.Now;
    }

    [ChaosFeatureRoutes("雪季")]
    private static FrameRoute<ChaosModePage>[] 雪季FeatureRoutes() =>
    [
        Route("snow-season", 4, IsSnowSeasonPage, HandleSnowSeasonAsync,
                actionRetryAfterFrames: GetActionRetryAfterFrames,
                featureId: ChaosFeatureFlags.SnowSeason)
    ];
}
