using System.Text.RegularExpressions;
using Automation.Core.Configuration;
using Automation.Core.DeveloperTools;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    private static readonly string[] EventFeatureNames =
        ["event1", "event2", "event3", "event4", "event5", "event6", "event7", "event8"];

    private static readonly RelativeRegion EventOptionsRegion =
        new(0.198, 0.840, 0.803, 1.000);

    // Python handle_event_task (utils.py:3610)：普通事件任务页面。
    private static async ValueTask<bool> HandleEventTaskAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var bottom = FindBoxAtPoint(page, 0.516, 0.971);
        if (bottom is not null && Regex.IsMatch(bottom.Text, @"\d+/\d+"))
        {
            return false;
        }

        var now = ResolveOperationTimestamp(page);
        var battleEventDecision = page.State.BattleEvent.ObserveEventPage(now);
        if (battleEventDecision == BattleEventPageDecision.WaitForTransition)
        {
            page.Context.LogDebug(
                $"战斗事件流程处于 {page.State.BattleEvent.Phase}，忽略事件页残留帧，等待战斗页面。");
            return true;
        }

        if (battleEventDecision == BattleEventPageDecision.RetryEventSelection)
        {
            page.Context.LogInfo("战斗事件切换超时，受控重试一次战斗事件选择。", "warning");
            var retryAttackEvent = FindAttackEvent(page);
            if (retryAttackEvent is not null)
            {
                await ClickFeatureAsync(page, retryAttackEvent, "重试点击战斗事件", cancellationToken)
                    .ConfigureAwait(false);
                page.State.BattleEvent.MarkEventSelected(now);
                return true;
            }
        }

        var reward = FindFeatureOne(page, "taskreward");
        if (reward is not null)
        {
            var rewardX = reward.CenterX(page.Frame.Width);
            var rewardY = reward.CenterY(page.Frame.Height);
            if (rewardX is >= 0.437 and <= 0.902
                && rewardY is >= 0.350 and <= 0.614)
            {
                await ClickPointAsync(
                        page,
                        new RelativePoint(rewardX, rewardY),
                        "检测到任务奖励图标，优先点击",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        var options = RecognizeEventOptions(page);
        if (options.Count == 0)
        {
            return false;
        }
        var maxEventOptionClickAttempts = GetActionMaxAttempts(page);
        page.State.PendingEventLanding = false;
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.EventOptionsReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var snowEvent = FindSnowSeasonPriorityEventOption(page, out var snowPhase);
        if (snowEvent is not null)
        {
            page.State.SnowSeasonPhase = snowPhase;
            page.State.SnowEventFallbackFingerprint = string.Empty;
            page.State.SnowEventFallbackFrameSequence = 0;
            ResetSnowMemoryAttempts(page.State);
            var eventKey = ResolveSnowSeasonEventSelectionKey(snowEvent) ?? snowEvent.Description;
            page.Context.LogInfo(
                $"凝结于雪上的约定：优先选择赛季事件「{eventKey}」。",
                "activity");
            await ClickEventOptionTwiceAsync(page, snowEvent, cancellationToken).ConfigureAwait(false);
            MarkSnowInput(page.State);
            return true;
        }

        var selectable = new List<EventOption>(options.Count);
        foreach (var option in options)
        {
            var forbiddenRegion = new RelativeRegion(
                Math.Clamp(option.CenterX - 0.131, 0, 1),
                Math.Clamp(option.CenterY - 0.257, 0, 1),
                Math.Clamp(option.CenterX - 0.090, 0, 1),
                Math.Clamp(option.CenterY - 0.189, 0, 1));
            var forbidden = FindFeatureOne(page, "forbidden_event", forbiddenRegion);
            if (forbidden is not null)
            {
                page.Context.LogInfo(
                    $"事件选项已被禁止，过滤描述「{option.Description}」，forbidden_event相似度={forbidden.Confidence:0.0000}。");
                continue;
            }

            selectable.Add(option);
        }

        if (selectable.Count == 0)
        {
            page.Context.LogInfo("事件任务页面的所有选项均被禁止，跳过本次选择。", "warning");
            return false;
        }

        var vaultEntry = selectable.FirstOrDefault(IsVaultEntryEventOption);
        if (vaultEntry is not null)
        {
            MarkVaultEntryPending(page);
            page.Context.LogInfo(
                $"检测到宝库入口「{vaultEntry.Description}」，先点击入口；进入宝库内部后优先处理小图标，未找到时再按 F1。",
                "activity");
            await ClickEventOptionTwiceAsync(page, vaultEntry, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var check = FindEventCheckFeature(page);
        if (check is not null && string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey))
        {
            page.Context.LogInfo(
                $"事件任务页面检测到check特征，相似度={check.Confidence:0.0000}，优先点击。",
                "activity");
            await ClickFeatureAsync(page, check, "点击事件任务check特征", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey))
        {
            var pendingOption = selectable.FirstOrDefault(option =>
                string.Equals(
                    BuildEventOptionKey(option.Description),
                    page.State.PendingEventOptionKey,
                    StringComparison.Ordinal));
            if (pendingOption is not null)
            {
                // This screen needs TWO activations per option: the first selects it, the
                // second confirms. So the second click is part of the normal flow, not a
                // retry — and a third activation is what queued a second card removal on the
                // "放过士兵移除1张所选卡牌" event earlier. Treat it as select+confirm and stop.
                if (page.State.PendingEventOptionAttempts >= EventOptionConfirmAttempts)
                {
                    page.Context.LogInfo(
                        $"事件选项已点击 {page.State.PendingEventOptionAttempts} 次（选中+确认），不再重复点击，等待页面变化。",
                        "warning");
                    return true;
                }

                page.State.PendingEventOptionAttempts++;
                page.Context.LogInfo(
                    page.State.PendingEventOptionAttempts == 1
                        ? $"选择事件选项：{pendingOption.Description}"
                        : $"确认事件选项（第二次点击）：{pendingOption.Description}",
                    "activity");
                await ClickEventOptionAsync(page, pendingOption, cancellationToken).ConfigureAwait(false);
                return true;
            }

            ClearPendingEventOption(page.State);
        }

        var upperOption = selectable.FirstOrDefault(option => option.CenterY < 0.925);
        if (upperOption is not null)
        {
            page.Context.LogInfo(
                $"检测到Y坐标小于0.925的任务，立即选择: {upperOption.Description}",
                "activity");
            await ClickAndRememberEventOptionAsync(page, upperOption, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var chosen = FindByPriority(
            selectable,
            page.Context.Config.GetStringList("必选任务优先级"));
        if (chosen is not null)
        {
            page.Context.LogInfo(
                $"命中必选任务优先级 -> 描述: {chosen.Description}（忽略拉黑过滤）",
                "activity");
        }

        if (chosen is null)
        {
            // The configured deletion quota is a hard cap: once it is used up, an event that
            // offers to delete a card must not be preferred any more.
            var removalQuotaUsed = GetRemovalQuotaExhausted(page);
            if (removalQuotaUsed)
            {
                var withoutRemoval = selectable
                    .Where(option => !IsRemovalEventOption(option.Description))
                    .ToList();
                if (withoutRemoval.Count > 0 && withoutRemoval.Count < selectable.Count)
                {
                    page.Context.LogInfo(
                        $"删牌配额已用完，跳过含删除/移除的事件选项（{selectable.Count - withoutRemoval.Count} 个）。",
                        "activity");
                    selectable = withoutRemoval;
                }
            }

            var blacklist = page.Context.Config.GetStringList("拉黑任务");
            if (blacklist.Count > 0)
            {
                var filtered = selectable
                    .Where(option => !blacklist.Any(keyword =>
                        !string.IsNullOrWhiteSpace(keyword)
                        && ChaosCardRecognition.IsSubsequence(keyword, option.Description)))
                    .ToList();
                if (filtered.Count < selectable.Count)
                {
                    page.Context.LogInfo(
                        $"拉黑任务关键词: {string.Join('、', blacklist)}，过滤前{selectable.Count}个，过滤后{filtered.Count}个。");
                }

                if (filtered.Count == 0)
                {
                    page.Context.LogInfo("所有任务均被拉黑，兜底使用原列表。", "warning");
                }
                else
                {
                    selectable = filtered;
                }
            }

            var equipmentPriority = new[]
                {
                    page.Context.Config.GetStringList("装备1号位优先级"),
                    page.Context.Config.GetStringList("装备2号位优先级"),
                    page.Context.Config.GetStringList("装备3号位优先级")
                }
                .SelectMany(values => values)
                .Concat(page.Context.Config.GetStringList("任务优先级"));
            chosen = FindByPriority(selectable, equipmentPriority);
            if (chosen is not null)
            {
                page.Context.LogInfo($"优先选择 -> 描述: {chosen.Description}", "activity");
            }
        }

        var glyphIcon = IsFeatureEnabled(page, ChaosFeatureFlags.EventGlyphIcon)
            ? FindEventGlyphIcon(page)
            : null;
        if (glyphIcon is not null)
        {
            var glyphX = glyphIcon.CenterX(page.Frame.Width);
            var glyphY = glyphIcon.CenterY(page.Frame.Height);
            var glyphKey =
                $"{page.Observation.Fingerprint.Value}:{glyphX:0.000},{glyphY:0.000}";
            if (!string.Equals(
                    page.State.EventGlyphIconClickedKey,
                    glyphKey,
                    StringComparison.Ordinal))
            {
                page.State.EventGlyphIconClickedKey = glyphKey;
                page.Context.LogInfo(
                    $"检测到事件图标（记忆碎片），相似度={glyphIcon.Confidence:0.0000}，点击查看。",
                    "activity");
                await ClickFeatureAsync(page, glyphIcon, "点击事件图标", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        if (chosen is null)
        {
            var attackEvent = FindAttackEvent(page);
            if (attackEvent is not null)
            {
                page.Context.LogInfo(
                    $"未命中任务优先级，检测到attack_event特征，相似度={attackEvent.Confidence:0.0000}，点击进入战斗任务。",
                    "activity");
                await ClickFeatureAsync(page, attackEvent, "点击战斗事件", cancellationToken)
                    .ConfigureAwait(false);
                page.State.BattleEvent.MarkEventSelected(now);
                return true;
            }
        }

        if (chosen is null)
        {
            chosen = selectable.Count == 1
                ? selectable[0]
                : selectable[Random.Shared.Next(selectable.Count)];
            page.Context.LogInfo(
                $"未命中优先级描述，从{selectable.Count}个可选任务中选择: {chosen.Description}。",
                "activity");
        }

        await ClickAndRememberEventOptionAsync(page, chosen, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static FeatureBox? FindAttackEvent(ChaosModePage page)
        => FindFeatures(page, "attack_event", threshold: 0.95)
            .OrderByDescending(feature => feature.Confidence)
            .FirstOrDefault();

    /// <summary>White glyph of the memory-fragment event icon (background varies per event).</summary>
    private const string EventGlyphIconFeatureName = "memory_fragment_icon";

    private static readonly RelativeRegion EventGlyphIconRegion = new(0.05, 0.10, 0.95, 0.85);

    private static FeatureBox? FindEventGlyphIcon(ChaosModePage page)
        => FindFeatures(page, EventGlyphIconFeatureName, EventGlyphIconRegion, 0.80)
            .OrderByDescending(feature => feature.Confidence)
            .FirstOrDefault();

    private static FeatureBox? FindEventCheckFeature(ChaosModePage page)
    {
        var checkRegion = new RelativeRegion(0.396, 0.286, 0.960, 0.718);
        return new[] { "check", "check2" }
            .Select(name => FindFeatureOne(page, name, checkRegion))
            .Where(feature => feature is not null)
            .OrderByDescending(feature => feature!.Confidence)
            .FirstOrDefault();
    }

    private static string ResolveEventTaskActionKey(ChaosModePage page)
    {
        // Action identity must follow the business action, not OCR layout. A full-page
        // fingerprint changes when unrelated text jitters and would bypass every gate.
        if (string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey)
            && FindEventCheckFeature(page) is not null)
        {
            return "event-task-check";
        }

        return "event-task-option";
    }

    private static DateTimeOffset ResolveOperationTimestamp(ChaosModePage page)
        => page.Observation.CapturedAt == default
            ? DateTimeOffset.UtcNow
            : page.Observation.CapturedAt;

    private static IReadOnlyList<EventOption> RecognizeEventOptions(ChaosModePage page)
        => page.Classification.EventOptions;

    private static bool ContainsCjk(string value)
        => value.Any(character => character is >= '\u4e00' and <= '\u9fff');
    private static EventOption? FindByPriority(
        IReadOnlyList<EventOption> options,
        IEnumerable<string> priorities)
    {
        foreach (var keyword in priorities.Where(keyword => !string.IsNullOrWhiteSpace(keyword)))
        {
            var matched = options.FirstOrDefault(option =>
                ChaosCardRecognition.IsSubsequence(keyword, option.Description));
            if (matched is not null)
            {
                return matched;
            }
        }

        return null;
    }

    private static ValueTask ClickEventOptionAsync(
        ChaosModePage page,
        EventOption option,
        CancellationToken cancellationToken,
        bool confirmTap = false)
    {
        page.State.MainMemberFlashAttemptIndex = 0;
        page.State.MainMemberFlashCandidateClickedAt = default;
        page.State.MainMemberFlashConfirmClickedAt = default;
        // The confirm tap is deliberate: the first tap highlights the option, which changes
        // the label region by ~36 while the page stays the same. Applying the local freshness
        // check to it blocked every confirmation and forced a retry on the next frame.
        return ClickPointAsync(
            page,
            option.ClickPoint,
            $"事件任务页面选择「{option.Description}」",
            cancellationToken,
            ignoreRegionChange: confirmTap);
    }

    /// <summary>
    /// Event options need two taps: the first selects, the second confirms. Doing them back to
    /// back is deterministic, unlike waiting for the page to change and only then confirming.
    /// </summary>
    private static readonly TimeSpan EventOptionDoubleClickDelay = TimeSpan.FromMilliseconds(120);

    private static async ValueTask ClickEventOptionTwiceAsync(
        ChaosModePage page,
        EventOption option,
        CancellationToken cancellationToken)
    {
        await ClickEventOptionAsync(page, option, cancellationToken).ConfigureAwait(false);
        await Task.Delay(EventOptionDoubleClickDelay, cancellationToken).ConfigureAwait(false);
        page.Context.LogInfo(
            $"事件选项「{option.Description}」已选中，补第二次点击确认。",
            "activity");
        await ClickEventOptionAsync(page, option, cancellationToken, confirmTap: true).ConfigureAwait(false);
    }

    private static async ValueTask ClickAndRememberEventOptionAsync(
        ChaosModePage page,
        EventOption option,
        CancellationToken cancellationToken)
    {
        page.State.PendingEventOptionKey = BuildEventOptionKey(option.Description);
        // 选中即完成两次点击（选中 + 确认），后续不再补点。
        page.State.PendingEventOptionAttempts = EventOptionConfirmAttempts;
        await ClickEventOptionTwiceAsync(page, option, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>True when the configured deletion quota has already been spent.</summary>
    private static bool GetRemovalQuotaExhausted(ChaosModePage page)
    {
        var quota = page.Context.Config
            .GetStringList("移除卡牌列表")
            .Count(name => !string.IsNullOrWhiteSpace(name));
        return quota > 0 && page.State.ShopRemovedCardCount >= quota;
    }

    private static bool IsRemovalEventOption(string description)
        => description.Contains("删除", StringComparison.Ordinal)
           || description.Contains("刪除", StringComparison.Ordinal)
           || description.Contains("移除", StringComparison.Ordinal)
           || description.Contains("删卡", StringComparison.Ordinal)
           || description.Contains("刪卡", StringComparison.Ordinal);

    private static string BuildEventOptionKey(string description)
    {
        var normalized = new string(description.Where(char.IsLetterOrDigit).ToArray());
        return normalized.Length <= 10 ? normalized : normalized[..10];
    }

    private static void ClearPendingEventOption(ChaosRunState state)
    {
        state.PendingEventOptionKey = string.Empty;
        state.PendingEventOptionAttempts = 0;
    }

    private static ValueTask ClickFeatureAsync(
        ChaosModePage page,
        FeatureBox feature,
        string message,
        CancellationToken cancellationToken)
        => ClickPointAsync(
            page,
            new RelativePoint(
                feature.CenterX(page.Frame.Width),
                feature.CenterY(page.Frame.Height)),
            message,
            cancellationToken);

    // Python handle_main_member_flash (utils.py:2156)：主战员闪光选择页依次尝试主战员。
    private static async ValueTask<bool> HandleMainMemberFlashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var prompt = FindBoxAtPoint(page, 0.495, 0.936);
        if (prompt is null || !ContainsAny(page, prompt, "请选择获得"))
        {
            return false;
        }

        page.Context.LogInfo("检测主战员闪光选择，进行相应操作", "activity");
        var clickPositions = PrioritizeTargetMemberClicks(page, out var targetMatched);
        var now = page.Observation.CapturedAt == default
            ? DateTimeOffset.UtcNow
            : page.Observation.CapturedAt;
        var activeConfirm = FindActiveFooterConfirmBox(page);
        if (activeConfirm is not null)
        {
            if (page.State.MainMemberFlashConfirmClickedAt != default
                && now - page.State.MainMemberFlashConfirmClickedAt < OwnedFooterConfirmationRetryInterval)
            {
                page.Context.LogDebug("主战员闪光确认已下发，等待页面变化后再决定是否重试。");
                return true;
            }

            page.State.MainMemberFlashAttemptIndex = 0;
            page.State.MainMemberFlashCandidateClickedAt = default;
            page.State.MainMemberFlashConfirmClickedAt = now;
            await ClickFooterConfirmAsync(
                    page,
                    activeConfirm,
                    "主战员闪光确认",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var confirmRegion = new RelativeRegion(0.145, 0.044, 0.856, 0.214);
        if (page.State.MainMemberFlashAttemptIndex > 0
            && FindFeatureOne(page, "flashmemberconfirm", confirmRegion) is not null)
        {
            if (page.State.MainMemberFlashCandidateClickedAt != default
                && now - page.State.MainMemberFlashCandidateClickedAt < OwnedFooterConfirmationRetryInterval)
            {
                page.Context.LogInfo("已出现 flashmemberconfirm，等待后续确认处理。", "activity");
                return true;
            }

            page.State.MainMemberFlashAttemptIndex = 0;
            page.State.MainMemberFlashCandidateClickedAt = default;
            page.Context.LogInfo(
                "flashmemberconfirm 长时间未推进，释放主战员闪光等待状态并重新识别。",
                "warning");
            return false;
        }

        if (clickPositions.Count == 0)
        {
            page.State.MainMemberFlashAttemptIndex = 0;
            page.State.MainMemberFlashCandidateClickedAt = default;
            page.Context.LogInfo("主战员闪光页没有可用候选人位置，本帧不占用消费者。", "warning");
            return false;
        }

        var attemptIndex = page.State.MainMemberFlashAttemptIndex;
        if (attemptIndex > 0
            && page.State.MainMemberFlashCandidateClickedAt != default
            && now - page.State.MainMemberFlashCandidateClickedAt < OwnedFooterConfirmationRetryInterval)
        {
            page.Context.LogDebug("Main member flash selection dispatched; waiting for confirmation before trying another member.");
            return true;
        }

        if (targetMatched && attemptIndex > 0)
        {
            attemptIndex = 0;
            page.State.MainMemberFlashAttemptIndex = 0;
        }

        if (attemptIndex < 0 || attemptIndex >= clickPositions.Count)
        {
            attemptIndex = 0;
            page.State.MainMemberFlashAttemptIndex = 0;
            page.State.MainMemberFlashCandidateClickedAt = default;
            page.Context.LogInfo(
                "所有主战员闪光位置均已尝试且页面未变化，重新从目标候选人开始恢复。",
                "warning");
        }

        var position = clickPositions[attemptIndex];
        page.State.MainMemberFlashAttemptIndex = attemptIndex + 1;
        page.State.MainMemberFlashCandidateClickedAt = now;
        page.Context.LogInfo(
            $"点击位置 ({position.X:0.000}, {position.Y:0.000})",
            "activity");
        await ClickPointAsync(
                page,
                position,
                "选择获得闪光的主战员",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The event screen activates an option on the first click and confirms it on the second,
    /// so two clicks are the normal flow. A third activation repeats the effect (it queued a
    /// second card removal on the "移除1张所选卡牌" event), hence the hard cap.
    /// </summary>
    private const int EventOptionConfirmAttempts = 2;

    /// <summary>Total activations allowed for an irreversible event option (initial + retry).</summary>
    private const int IrreversibleEventOptionMaxAttempts = 2;

    /// <summary>
    /// Options whose activation has a side effect that cannot be undone, so a retry click is not
    /// harmless: the "放过士兵移除1张所选卡牌" event queues one card removal per activation, and
    /// re-clicking it while the page merely looked unchanged destroyed a second card.
    /// </summary>
    internal static bool IsIrreversibleEventOption(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        foreach (var keyword in IrreversibleEventOptionKeywords)
        {
            if (description.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string[] IrreversibleEventOptionKeywords =
    [
        "移除",
        "删除",
        "咒术卡牌",
        "生命值减少",
        "压力增加",
        "信用点减少"
    ];

    private readonly record struct EventFeature(
        string FeatureName,
        double CenterX,
        double CenterY,
        double Confidence);

    private sealed record EventOption(
        string FeatureName,
        string Description,
        double CenterX,
        double CenterY,
        RelativePoint ClickPoint,
        double Confidence);
}
