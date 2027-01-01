using System.Text.RegularExpressions;
using Automation.Core.Configuration;
using Automation.Core.DeveloperTools;
using Automation.Core.Dispatching;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    private static readonly string[] EventFeatureNames =
        ["event1", "event2", "event3", "event4", "event5", "event6", "event7", "event8"];

    private static readonly RelativeRegion EventOptionsRegion =
        new(0.198, 0.840, 0.803, 1.000);

    /// <summary>
    /// Python recognize_event_options (utils.py:687-691) 的特征与阈值：event1–event10，
    /// event9/event10 用 0.90。其余 Python 用 0.70，C# 保留原来的 0.80（有意差异）：
    /// C# 的事件路由排在第 40 位（Python 是倒数第三个处理器），阈值放低会让其他页面底部的误识别抢走专用页面。
    /// </summary>
    private static readonly (string Name, double Threshold)[] EventOptionFeatureThresholds =
    [
        ("event1", 0.80), ("event2", 0.80), ("event3", 0.80), ("event4", 0.80), ("event5", 0.80),
        ("event6", 0.80), ("event7", 0.80), ("event8", 0.80), ("event9", 0.90), ("event10", 0.90)
    ];

    // Python utils.py:4071-4079：任务奖励图标，没有时改找宝箱奖励图标。
    private static readonly string[] EventTaskRewardFeatureNames = ["taskreward", "task_reward2", "taskreward3"];
    private static readonly RelativeRegion EventTaskRewardRegion = new(0.434, 0.292, 0.979, 0.688);
    private static readonly string[] EventTreasureRewardFeatureNames = ["treasure2", "treasure3"];
    private static readonly RelativeRegion EventTreasureRewardRegion = new(0.350, 0.250, 0.950, 0.700);
    private const double EventTreasureRewardThreshold = 0.75;

    // Python utils.py:4208-4213：事件任务区域里的宝箱类图标。
    private static readonly string[] EventTreasureFeatureNames =
        ["treasure", "treasure2", "treasure3", "memoryshards", "data_of_light", "eyes"];
    private static readonly RelativeRegion EventTreasureRegion = new(0.084, 0.121, 0.991, 0.762);
    // 2027-01-01（用户要求）：0.7 → 0.8。实机 2026-12-31 19:20「诡异的锅」事件插画被 treasure3 以
    // 0.712~0.724 误命中（0.7 阈值），点了 72 次锅体；与事件选项特征阈值 0.80 对齐。
    private const double EventTreasureThreshold = 0.8;

    // Python utils.py:4152-4172：精密加工记忆 / 雕琢记忆事件。描述匹配是「连续包含」。
    private static readonly string[] PrecisionMemoryLeaveKeywords = ["就此离开", "离开", "事件结束"];
    private static readonly string[] PrecisionMemorySculptKeywords = ["雕琢记忆", "记忆雕琢", "精密加工"];

    // 「离开」「跳过」等已在 ChaosModeTask.cs 的中心 switch 里；
    // 「雕琢记忆」「记忆雕琢」「精密加工」由批次 E 登记（ChaosModeTask.SnowMemory.cs），这里不重复登记。
    [ChaosGameText]
    private static readonly GameTextEntry[] EventTaskGameTexts =
    [
        new("就此离开", ["就此离开", "就此離開"]),
        new("事件结束", ["事件结束", "事件結束"])
    ];

    // Python handle_event_task (utils.py:4065)：普通事件任务页面。
    private static async ValueTask<bool> HandleEventTaskAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (HasEventCounterAtBottom(page))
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

        // Python utils.py:4071-4088：任务奖励图标（没有时找宝箱奖励图标），中心在范围内就优先点击。
        if (await TryClickEventRewardIconAsync(page, cancellationToken).ConfigureAwait(false))
        {
            return true;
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

        // C# 增强（Python 没有）：宝库入口只点入口，内部交给 vault-interior-action（ERR-022）。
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

        var check = IsEventMagnifierSkipped(page) ? null : FindEventCheckFeature(page);
        if (check is not null && string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey))
        {
            page.Context.LogInfo(
                $"事件任务页面检测到check特征，相似度={check.Confidence:0.0000}，优先点击。",
                "activity");
            await ClickFeatureAsync(page, check, "点击事件任务check特征", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python utils.py:4145-4183：精密加工记忆 / 雕琢记忆事件。
        // 排在「已点过的选项」等待逻辑前面：从雕琢记忆页面回到事件页时，上次点的雕琢选项还在，
        // 不提前判断就会一直等待而选不到「离开」。选中的正是已点过的选项时仍交给等待逻辑，避免第三次激活。
        // 批次 W2：已试过（点过之后又回到同一页）的选项不再被这里选中，否则会和下面的换选项来回切换。
        var precisionOption = FindPrecisionMemoryEventOption(
            page,
            ExcludeTriedEventOptions(page, options, selectable, keepAllWhenEmpty: false),
            out var leavingPrecision);
        if (precisionOption is not null && !IsPendingEventOption(page, precisionOption))
        {
            page.Context.LogInfo(
                leavingPrecision
                    ? "已进入过精密加工记忆/雕琢记忆，选择「离开」结束事件。"
                    : $"尚未进入过精密加工记忆，优先选择「{precisionOption.Description}」。",
                "activity");
            ClearPendingEventOption(page.State);
            await ClickAndRememberEventOptionAsync(page, precisionOption, cancellationToken).ConfigureAwait(false);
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
                    // 批次 W2（实机 2026-12-29 00:07）：点过之后页面离开过、又回到选项文字完全相同的页面
                    // （「询问情况」类选项）时，记为已试过，改在没试过的选项里按原优先级规则选；
                    // 全部试过才按原逻辑等待。只是没离开过（页面还没切走）时照旧等待，不点第三次。
                    var untried = TrySwitchFromReturnedEventOption(page, options, pendingOption, selectable);
                    if (untried is null)
                    {
                        page.Context.LogInfo(
                            $"事件选项已点击 {page.State.PendingEventOptionAttempts} 次（选中+确认），不再重复点击，等待页面变化。",
                            "warning");
                        return true;
                    }

                    selectable = untried;
                }
                else
                {
                    page.State.PendingEventOptionAttempts++;
                    page.Context.LogInfo(
                        page.State.PendingEventOptionAttempts == 1
                            ? $"选择事件选项：{pendingOption.Description}"
                            : $"确认事件选项（第二次点击）：{pendingOption.Description}",
                        "activity");
                    await ClickEventOptionAsync(page, pendingOption, cancellationToken).ConfigureAwait(false);
                    return true;
                }
            }
            else
            {
                ClearPendingEventOption(page.State);
            }
        }

        // 批次 W2：同一选项页会话里已试过的选项（点过之后又回到同一页）不再参与后面的选择。
        selectable = ExcludeTriedEventOptions(page, options, selectable, keepAllWhenEmpty: true);

        // Python utils.py:4208-4224：事件任务区域里有宝箱类图标就优先点第 1 个（最上、最左）。
        var treasure = FindEventTreasureFeature(page);
        if (treasure is not null)
        {
            page.Context.LogInfo(
                $"检测到事件任务区域中有{treasure.FeatureName}特征，相似度={treasure.Confidence:0.0000}，优先点击。",
                "activity");
            await ClickFeatureAsync(page, treasure, $"点击事件{treasure.FeatureName}图标", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // 批次 R（用户规则，Python 没有）：「移除卡牌列表」合计次数都删够后，含「删除 / 移除」的选项
        // 本局下调到最后：还有别的可选项时不选它（偏上的选项、优先级、随机兜底都一样），只有没有别的才选。
        // 只影响本局决策，不改「任务优先级」设定；「必选任务优先级」是用户明确填写的，不受影响。
        var demoteRemovalOptions = IsRemovalQuotaExhausted(page)
                                   && selectable.Any(option => IsRemovalEventOption(option.Description))
                                   && selectable.Any(option => !IsRemovalEventOption(option.Description));

        // Python utils.py:4226-4235：排在拉黑和优先级前面。
        var upperOption = selectable
            .Where(option => !demoteRemovalOptions || !IsRemovalEventOption(option.Description))
            .FirstOrDefault(option => option.CenterY < 0.925);
        if (upperOption is not null)
        {
            page.Context.LogInfo(
                $"检测到Y坐标小于0.925的任务，立即选择: {upperOption.Description}",
                "activity");
            await ClickAndRememberEventOptionAsync(page, upperOption, cancellationToken).ConfigureAwait(false);
            return true;
        }

        // 有意差异（用户决定）：Python utils.py:4237-4258 的开局规则（第一个节点之前，⚙「刷初始卡牌」找
        // 「传说卡牌」、⚙「刷空档」找「移除2张」，找不到就开菜单重开）随这两个设置一起删除，
        // 行为等于 Python 两个设置都取默认值时。

        // C# 专有配置（Python 已删除）：命中即选，排在拉黑和装备/任务优先级之前。默认留空，留空时与 Python 一致。
        var chosen = FindByPriority(
            selectable,
            page.Context.Config.GetStringList("必选任务优先级"),
            out var mustPickKeyword);
        if (chosen is not null)
        {
            page.Context.LogInfo(
                $"命中必选任务优先级「{mustPickKeyword}」-> 描述: {chosen.Description}（忽略拉黑过滤）",
                "activity");
        }

        if (chosen is null)
        {
            // Python utils.py:4280-4296 的装备优先级用实际生效的那份（_equipment_priority：已装独特装备时
            // 去掉其他号位的独特装备）。拉黑过滤也用它判断「获得的装备是不是刷取需要的」。
            var equipmentPriority = Enumerable.Range(0, 3)
                .SelectMany(slot => EffectiveEquipmentPriority(page, slot))
                .ToArray();

            // Python utils.py:4261-4278：拉黑任务（子序列匹配），全部被拉黑时兜底用原列表。
            selectable = FilterBlacklistedEventOptions(page, selectable, equipmentPriority, out var exemptedOptions);

            // 批次 R：删卡选项下调到最后（见上面 demoteRemovalOptions）。排在拉黑之后：
            // 拉黑是用户明确不要的选项，没被拉黑的删卡选项排在被拉黑的选项前面。
            if (demoteRemovalOptions)
            {
                var withoutRemoval = selectable
                    .Where(option => !IsRemovalEventOption(option.Description))
                    .ToList();
                if (withoutRemoval.Count > 0 && withoutRemoval.Count < selectable.Count)
                {
                    page.Context.LogInfo(
                        $"「移除卡牌列表」本局已删够，含删除/移除的事件选项排到最后，本次不选（{selectable.Count - withoutRemoval.Count} 个）。",
                        "activity");
                    selectable = withoutRemoval;
                }
            }

            // Python utils.py:4280-4296：1、2、3 号位装备优先级 + 任务优先级，逐个关键词从左到右找选项。
            // 批次 W5：拆成「装备优先级」「任务优先级」两步（按关键词顺序找，拆开结果不变），中间插一步：
            // 无视拉黑留下来的卡牌 / 闪光选项按奖励页卡牌列表 / 闪光优先级的顺序选（装备类的豁免选项
            // 本来就会被装备优先级这一步选上）。
            chosen = FindByPriority(selectable, equipmentPriority, out var priorityKeyword);
            if (chosen is null)
            {
                chosen = FindNeededExemptedEventOption(page, selectable, exemptedOptions);
            }

            if (chosen is null)
            {
                chosen = FindByPriority(selectable, page.Context.Config.GetStringList("任务优先级"), out priorityKeyword);
            }

            if (chosen is not null && priorityKeyword.Length > 0)
            {
                page.Context.LogInfo($"优先选择「{priorityKeyword}」-> 描述: {chosen.Description}", "activity");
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
            // Python utils.py:4316-4321：random.choice。
            chosen = selectable.Count == 1
                ? selectable[0]
                : selectable[page.State.EventRandom.Next(selectable.Count)];
            page.Context.LogInfo(
                $"未命中优先级描述，从{selectable.Count}个可选任务中随机选择: {chosen.Description}。",
                "activity");
        }

        await ClickAndRememberEventOptionAsync(page, chosen, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 只有奖励图标、没有事件选项的页面（Python 在倒数第三个处理器才会走到这里，所以排在 skip 之后）。
    /// 只做 handle_event_task 的第一步（utils.py:4067-4088）：底部计数文字 → 奖励图标。
    /// </summary>
    private static async ValueTask<bool> HandleEventRewardIconOnlyAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (HasEventCounterAtBottom(page) || page.State.BattleEvent.IsTransitioning)
        {
            return false;
        }

        return await TryClickEventRewardIconAsync(page, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 有意差异（性能）：路由谓词每帧都要算，5 个奖励图标模板整帧约多 150 ms。只在刚选过事件选项、
    /// 还没离开这个事件时（<see cref="ChaosRunState.PendingEventOptionKey"/> 非空）才找；
    /// 「选项选完后场景里出现奖励图标」正是这种页面出现的时机。
    /// </summary>
    private static bool IsEventRewardIconOnlyPage(ChaosModePage page)
        => !string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey)
           && !HasEventCounterAtBottom(page)
           && FindEventRewardIcon(page) is not null;

    /// <summary>Python utils.py:4067-4069：(0.516, 0.971) 处是「数字/数字」时不是事件页面。</summary>
    private static bool HasEventCounterAtBottom(ChaosModePage page)
        => FindBoxAtPoint(page, 0.516, 0.971) is { } bottom
           && Regex.IsMatch(bottom.Text, @"\d+/\d+");

    /// <summary>
    /// Python utils.py:4071-4080：先在 (0.434, 0.292)-(0.979, 0.688) 找 taskreward / task_reward2 / taskreward3，
    /// 一个都没有再在 (0.350, 0.250)-(0.950, 0.700) 找 treasure2 / treasure3（阈值 0.75）。返回第 1 个（最上、最左）。
    /// </summary>
    private static FeatureBox? FindEventRewardIcon(ChaosModePage page)
    {
        var rewards = FindEventTaskRewardIcons(page);
        if (rewards.Count == 0)
        {
            rewards = SortTopLeft(EventTreasureRewardFeatureNames.SelectMany(name =>
                FindFeatures(page, name, EventTreasureRewardRegion, EventTreasureRewardThreshold)));
        }

        return rewards.FirstOrDefault();
    }

    private static IReadOnlyList<FeatureBox> FindEventTaskRewardIcons(ChaosModePage page)
        => SortTopLeft(EventTaskRewardFeatureNames.SelectMany(name =>
            FindFeatures(page, name, EventTaskRewardRegion)));

    /// <summary>Python utils.py:4081-4088：图标中心在 x 0.350–0.950、y 0.250–0.700 内才点击。</summary>
    private static FeatureBox? FindClickableEventRewardIcon(ChaosModePage page)
    {
        var reward = FindEventRewardIcon(page);
        if (reward is null)
        {
            return null;
        }

        var x = reward.CenterX(page.Frame.Width);
        var y = reward.CenterY(page.Frame.Height);
        return x is >= 0.350 and <= 0.950 && y is >= 0.250 and <= 0.700 ? reward : null;
    }

    private static async ValueTask<bool> TryClickEventRewardIconAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var reward = FindClickableEventRewardIcon(page);
        if (reward is null)
        {
            return false;
        }

        page.Context.LogInfo(
            $"检测到任务奖励图标「{reward.FeatureName}」，相似度={reward.Confidence:0.0000}，优先点击。",
            "activity");
        await ClickFeatureAsync(page, reward, "点击任务奖励图标", cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Python utils.py:4209-4215：宝箱类图标，阈值 0.7，返回第 1 个（最上、最左）。</summary>
    private static FeatureBox? FindEventTreasureFeature(ChaosModePage page)
        => SortTopLeft(EventTreasureFeatureNames.SelectMany(name =>
                FindFeatures(page, name, EventTreasureRegion, EventTreasureThreshold)))
            .FirstOrDefault();

    /// <summary>ok-script find_feature 的结果顺序：先按上边，再按左边。</summary>
    private static IReadOnlyList<FeatureBox> SortTopLeft(IEnumerable<FeatureBox> boxes)
        => boxes.OrderBy(box => box.Y).ThenBy(box => box.X).ToArray();

    /// <summary>
    /// Python utils.py:4145-4183。已进入过（<see cref="ChaosRunState.PrecisionMemoryVisited"/>）时找第一个
    /// 「就此离开 / 离开 / 事件结束」选项；没进入过时找第一个「雕琢记忆 / 记忆雕琢 / 精密加工」选项。
    /// </summary>
    private static EventOption? FindPrecisionMemoryEventOption(
        ChaosModePage page,
        IReadOnlyList<EventOption> options,
        out bool leaving)
    {
        // PrecisionMemoryVisited 由雪季记忆加工页面（Python #21 / #34）写入。
        leaving = page.State.PrecisionMemoryVisited;
        var keywords = (leaving ? PrecisionMemoryLeaveKeywords : PrecisionMemorySculptKeywords)
            .SelectMany(keyword => GameText(page, keyword))
            .ToArray();
        return options.FirstOrDefault(option =>
            keywords.Any(keyword => option.Description.Contains(keyword, StringComparison.Ordinal)));
    }

    private static bool IsPendingEventOption(ChaosModePage page, EventOption option)
        => !string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey)
           && string.Equals(
               BuildEventOptionKey(option.Description),
               page.State.PendingEventOptionKey,
               StringComparison.Ordinal);

    /// <summary>
    /// Python utils.py:4261-4278：去掉描述以任一拉黑词为子序列的选项，逐个记日志；全部被拉黑时兜底用原列表。
    /// 空白拉黑项被忽略（有意差异：Python 的空字符串是任何描述的子序列，会让所有选项都算被拉黑而走兜底）。
    /// 有意差异（实机 2026-12-28 23:28，用户 2026-12-29 更正）：被拉黑词命中的选项，只有它获得的东西是刷取需要的
    /// （装备在生效的装备优先级里、卡牌在奖励页卡牌列表里、闪光命中闪光优先级，规则见
    /// <see cref="ChaosEventOptionRules.FindFarmingNeed"/>）才不过滤，放进 <paramref name="exemptedOptions"/>，
    /// 由调用方优先选它；不需要的照常拉黑。
    /// </summary>
    private static List<EventOption> FilterBlacklistedEventOptions(
        ChaosModePage page,
        List<EventOption> options,
        IReadOnlyList<string> equipmentPriority,
        out IReadOnlyList<EventOption> exemptedOptions)
    {
        exemptedOptions = [];
        var blacklist = page.Context.Config.GetStringList("拉黑任务");
        if (blacklist.Count == 0)
        {
            return options;
        }

        var rewardCardList = GetCardRewardPriority(page);
        var flashPriority = page.Context.Config.GetStringList("闪光优先级");
        var filtered = new List<EventOption>(options.Count);
        var exempted = new List<(EventOption Option, EventOptionFarmingNeed Need)>();
        foreach (var option in options)
        {
            var blacklisted = blacklist.Any(keyword =>
                !string.IsNullOrWhiteSpace(keyword)
                && ChaosCardRecognition.IsSubsequence(keyword, option.Description));
            if (!blacklisted)
            {
                filtered.Add(option);
                continue;
            }

            var need = ChaosEventOptionRules.FindFarmingNeed(
                option.Description,
                equipmentPriority,
                rewardCardList,
                flashPriority);
            if (need is not null)
            {
                filtered.Add(option);
                exempted.Add((option, need));
            }
        }

        if (filtered.Count < options.Count || exempted.Count > 0)
        {
            var exemptedNote = exempted.Count > 0
                ? $"（其中{exempted.Count}个获得的东西是刷取需要的，无视拉黑）"
                : string.Empty;
            page.Context.LogInfo(
                $"拉黑任务关键词: {string.Join('、', blacklist)}，过滤前{options.Count}个，过滤后{filtered.Count}个。{exemptedNote}");
            foreach (var option in options.Where(option => !filtered.Contains(option)))
            {
                page.Context.LogInfo($"  已拉黑: 描述: {option.Description}");
            }

            foreach (var (option, need) in exempted)
            {
                page.Context.LogInfo($"  无视拉黑（刷取需要：{need.Describe()}）: 描述: {option.Description}");
            }
        }

        if (filtered.Count == 0)
        {
            page.Context.LogInfo("所有任务均被拉黑，兜底使用原列表。", "warning");
            return options;
        }

        exemptedOptions = exempted.Select(item => item.Option).ToArray();
        return filtered;
    }

    /// <summary>
    /// 批次 W5：无视拉黑留下来、还在候选里的选项，按奖励页卡牌列表 / 闪光优先级的顺序选
    /// （<see cref="ChaosEventOptionRules.FindNeededCardOrFlashOption"/>）。排在装备优先级之后、任务优先级之前。
    /// </summary>
    private static EventOption? FindNeededExemptedEventOption(
        ChaosModePage page,
        IReadOnlyList<EventOption> selectable,
        IReadOnlyList<EventOption> exemptedOptions)
    {
        var candidates = exemptedOptions.Where(selectable.Contains).ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        var index = ChaosEventOptionRules.FindNeededCardOrFlashOption(
            candidates.Select(option => option.Description).ToArray(),
            GetCardRewardPriority(page),
            page.Context.Config.GetStringList("闪光优先级"),
            out var need);
        if (index < 0 || need is null)
        {
            return null;
        }

        var chosen = candidates[index];
        var source = need.Kind == EventOptionNeedKind.Card ? "奖励页卡牌列表" : "闪光优先级";
        page.Context.LogInfo(
            $"无视拉黑（刷取需要：{need.Describe()}），按{source}「{need.MatchedPriority}」选择 -> 描述: {chosen.Description}",
            "activity");
        return chosen;
    }

    [ChaosFeatureRoutes("事件奖励图标")]
    private static FrameRoute<ChaosModePage>[] 事件奖励图标FeatureRoutes() =>
    [
        // Python #83 handle_event_task 的第一步：只有奖励图标（treasure2 / treasure3）、没有事件选项的页面。
        // 排在 skip（490，Python #82）之后、held-cards（500，Python #84）之前。
        Route("event-task-reward-icon", 495, IsEventRewardIconOnlyPage, HandleEventRewardIconOnlyAsync)
    ];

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

    /// <summary>⚙「事件不点放大镜」（用户 2026-12-31）：事件页的放大镜（check / check2）不点。</summary>
    internal const string EventSkipMagnifierKey = "事件不点放大镜";

    /// <summary>
    /// 开关打开时事件页遇到放大镜不再点击，直接按选项规则选（实机 12-31 11:54：不点放大镜时 3 个选项照样认得出）；
    /// 特殊标记（special-marker-event 路由）不受影响。
    /// </summary>
    private static bool IsEventMagnifierSkipped(ChaosModePage page)
        => page.Context.GetTaskConfig(EventSkipMagnifierKey, false);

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
        if (FindClickableEventRewardIcon(page) is not null)
        {
            return "event-task-reward";
        }

        if (string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey)
            && !IsEventMagnifierSkipped(page)
            && FindEventCheckFeature(page) is not null)
        {
            return "event-task-check";
        }

        // 同一事件页上相继点击的不同宝箱类图标各算一个动作，前一个不拦后一个。
        if (FindEventTreasureFeature(page) is { } treasure)
        {
            return $"event-task-treasure:{treasure.FeatureName}@{treasure.CenterX(page.Frame.Width):0.00},{treasure.CenterY(page.Frame.Height):0.00}";
        }

        return ResolveEventOptionActionKey(page);
    }

    private static DateTimeOffset ResolveOperationTimestamp(ChaosModePage page)
        => page.Observation.CapturedAt == default
            ? DateTimeOffset.UtcNow
            : page.Observation.CapturedAt;

    private static IReadOnlyList<EventOption> RecognizeEventOptions(ChaosModePage page)
        => page.Classification.EventOptions;

    private static bool ContainsCjk(string value)
        => value.Any(character => character is >= '\u4e00' and <= '\u9fff');
    /// <summary>
    /// Python utils.py:4289-4296：逐个关键词（从前往后），每个关键词从左到右找描述以它为子序列的选项
    /// （规则见 <see cref="ChaosEventOptionRules.FindByPriority"/>）。
    /// </summary>
    private static EventOption? FindByPriority(
        IReadOnlyList<EventOption> options,
        IEnumerable<string> priorities,
        out string matchedKeyword)
    {
        var index = ChaosEventOptionRules.FindByPriority(
            options.Select(option => option.Description).ToArray(),
            priorities,
            out matchedKeyword);
        return index < 0 ? null : options[index];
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
        // 批次 W2：记下点选时整页的选项文字，之后用来判断「又回到了同一页」。点击之前写，
        // 帧总线异步运行时点击期间处理的帧也能看到。
        page.State.PendingEventOptionPageSignature = BuildEventOptionPageSignature(RecognizeEventOptions(page));
        page.State.PendingEventOptionFrameSequence = page.FrameSequence;
        page.State.PendingEventOptionLeftPage = false;
        await ClickEventOptionTwiceAsync(page, option, cancellationToken).ConfigureAwait(false);
    }

    // 临时容错（TODO：有更稳的选项页识别后删除或替换）：
    // 2027-01-02 01:32 实机：点「询问研究员确认信息[补给员的餐食]」后回到同一选项页，
    // OCR 第二次读成「询问研究员确认信息[补给员的餐]」（漏了「食」）；按整页 OCR 全文比较
    // 会认为不是同一页而永久等待。改用每个选项的稳定 key（前 10 个字母/数字）作为整页签名，
    // 与 TriedEventOptionKeys 使用的 key 一致，允许 OCR 在 key 之后漏字/多字。
    /// <summary>
    /// 批次 W2：整页选项文字的签名（临时改为按选项 key 拼接；同 TriedEventOptionKeys）。
    /// </summary>
    private static string BuildEventOptionPageSignature(IReadOnlyList<EventOption> options)
        => string.Join(
            '|',
            options
                .OrderBy(option => option.CenterX)
                .ThenBy(option => option.CenterY)
                .Select(option => BuildEventOptionKey(option.Description)));

    /// <summary>
    /// 批次 W2：点选（选中+确认）之后，本帧路由里没有 event-task（不是事件选项页）就记下「已离开选项页」。
    /// 每帧在路由之后调用（帧总线和逐帧两条路径都调用），不点击、不改其他状态。
    /// </summary>
    private static void ObserveEventOptionPageLifecycle(ChaosModePage page)
    {
        var state = page.State;
        if (state.PendingEventOptionLeftPage
            || state.PendingEventOptionAttempts < EventOptionConfirmAttempts
            || string.IsNullOrWhiteSpace(state.PendingEventOptionKey)
            || string.IsNullOrEmpty(state.PendingEventOptionPageSignature)
            || page.FrameSequence <= state.PendingEventOptionFrameSequence
            || page.Observation.RouteIds.Contains("event-task", StringComparer.Ordinal))
        {
            return;
        }

        state.PendingEventOptionLeftPage = true;
        page.Context.LogDebug(
            $"[event-option] 帧 #{page.FrameSequence} 不是事件选项页（路由={(page.Observation.RouteIds.Count == 0 ? "无" : string.Join("、", page.Observation.RouteIds))}），"
            + $"已点选的选项「{state.PendingEventOptionKey}」之后页面离开过选项页。");
    }

    /// <summary>
    /// 批次 W2：点过之后离开过、又回到选项文字完全相同的选项页时为 true（本帧会把待确认选项记为已试过）。
    /// </summary>
    private static bool IsReturnedToSameEventOptionPage(ChaosModePage page, IReadOnlyList<EventOption> options)
        => page.State.PendingEventOptionLeftPage
           && page.State.PendingEventOptionAttempts >= EventOptionConfirmAttempts
           && !string.IsNullOrWhiteSpace(page.State.PendingEventOptionKey)
           && options.Count > 0
           && string.Equals(
               page.State.PendingEventOptionPageSignature,
               BuildEventOptionPageSignature(options),
               StringComparison.Ordinal);

    /// <summary>
    /// 批次 W2：回到同一选项页时，把待确认选项记为已试过并返回没试过的选项（按原顺序），调用方在其中
    /// 按原优先级规则重新选择；没有回到同一页（页面还没切走）或全部试过时返回 null，调用方按原逻辑等待。
    /// </summary>
    private static List<EventOption>? TrySwitchFromReturnedEventOption(
        ChaosModePage page,
        IReadOnlyList<EventOption> options,
        EventOption pendingOption,
        List<EventOption> selectable)
    {
        if (!IsReturnedToSameEventOptionPage(page, options))
        {
            return null;
        }

        var state = page.State;
        var signature = BuildEventOptionPageSignature(options);
        if (!string.Equals(state.TriedEventOptionPageSignature, signature, StringComparison.Ordinal))
        {
            state.TriedEventOptionKeys.Clear();
            state.TriedEventOptionPageSignature = signature;
        }

        state.TriedEventOptionKeys.Add(state.PendingEventOptionKey);
        // 下次再离开、再回来才算新的一次「回到同一页」。
        state.PendingEventOptionLeftPage = false;
        var untried = ExcludeTriedEventOptions(page, options, selectable, keepAllWhenEmpty: false);
        if (untried.Count == 0)
        {
            page.Context.LogInfo(
                $"事件选项「{pendingOption.Description}」点过之后又回到了同一页，本页 {state.TriedEventOptionKeys.Count} 个选项都已试过，不再换选项，按原逻辑等待页面变化。",
                "warning");
            return null;
        }

        page.Context.LogInfo(
            $"事件选项「{pendingOption.Description}」点过（选中+确认）之后又回到了选项文字完全相同的页面，记为已试过（临时：按选项 key 认页，容忍 OCR 漏字）；"
            + $"改在没试过的 {untried.Count} 个选项里按原优先级规则选择。",
            "activity");
        state.PendingEventOptionKey = string.Empty;
        state.PendingEventOptionAttempts = 0;
        state.PendingEventOptionPageSignature = string.Empty;
        state.PendingEventOptionFrameSequence = 0;
        return untried;
    }

    /// <summary>
    /// 批次 W2：去掉本选项页会话里已试过的选项。当前页的选项签名和已试过记录所属的页不同时不过滤。
    /// <paramref name="keepAllWhenEmpty"/> 为 true 时全部都试过就原样返回（兜底，正常流程不会走到）。
    /// </summary>
    private static List<EventOption> ExcludeTriedEventOptions(
        ChaosModePage page,
        IReadOnlyList<EventOption> options,
        List<EventOption> selectable,
        bool keepAllWhenEmpty)
    {
        var state = page.State;
        if (state.TriedEventOptionKeys.Count == 0
            || !string.Equals(
                state.TriedEventOptionPageSignature,
                BuildEventOptionPageSignature(options),
                StringComparison.Ordinal))
        {
            return selectable;
        }

        var untried = selectable
            .Where(option => !state.TriedEventOptionKeys.Contains(BuildEventOptionKey(option.Description)))
            .ToList();
        return untried.Count == 0 && keepAllWhenEmpty ? selectable : untried;
    }

    /// <summary>
    /// 批次 W2：事件选项动作键。回到同一选项页、要换选项的那一帧用新的键（-altN），不被上一次点选的
    /// 「等页面变化」抑制；换选之后的帧继续用同一个键，照常等待页面变化。
    /// </summary>
    private static string ResolveEventOptionActionKey(ChaosModePage page)
    {
        var options = RecognizeEventOptions(page);
        var state = page.State;
        var sameTriedPage = state.TriedEventOptionKeys.Count > 0
                            && string.Equals(
                                state.TriedEventOptionPageSignature,
                                BuildEventOptionPageSignature(options),
                                StringComparison.Ordinal);
        var tried = sameTriedPage ? state.TriedEventOptionKeys.Count : 0;
        // 本帧会把待确认选项记为已试过（见 TrySwitchFromReturnedEventOption），键提前算成记完之后的值。
        if (IsReturnedToSameEventOptionPage(page, options)
            && !(sameTriedPage && state.TriedEventOptionKeys.Contains(state.PendingEventOptionKey)))
        {
            tried++;
        }

        return tried == 0 ? "event-task-option" : $"event-task-option-alt{tried}";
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
        // 批次 W2：选项页会话结束（换了页面 / 新节点 / 自动恢复），已试过的记录一起清掉。
        state.ResetEventOptionReturnTracking();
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
