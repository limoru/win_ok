using System.Text.RegularExpressions;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 装备页与装备规则的共用部分：配置读取、目标主战员装备位刷新、独特装备 / 混沌装备规则的页面侧接口，
/// 以及 Python #81 handle_pending_chaos_equipment_escape。装备页处理器本体在 ChaosModeTask.cs
/// （HandleEquipmentAsync / HandleEquipmentInstallAsync / HandleEquipmentChoiceAsync）。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>右上角菜单按钮（Python _move_and_click(task, 0.959, 0.053)）。</summary>
    private static readonly RelativePoint ChaosMenuButtonPoint = new(0.959, 0.053);

    [ChaosGameText]
    private static readonly GameTextEntry[] EquipmentGameTexts =
    [
        // 装备页标题（Python 先把 OCR 转成简体再比较；C# 直接接受繁体字形）。
        new("装备", ["装备", "裝備"]),
        // Python _get_game_text：繁中服的安装装备界面写「请选择战斗员」（zh_tw.py）。
        new("请选择主战员", ["请选择主战员", "請選擇主戰員"], TraditionalOnly: ["请选择战斗员", "請選擇戰鬥員"]),
        new("攻击力", ["攻击力", "攻擊力"]),
        new("防御力", ["防御力", "防禦力"]),
        // 繁中服装备类型写「HP」（zh_tw.py）。
        new("生命值", ["生命值"], TraditionalOnly: ["HP"]),
        new("提炼", ["提炼", "提煉"]),
    ];

    /// <summary>三个装备位的优先级配置原文（Python _raw_equipment_priority）。</summary>
    private static IReadOnlyList<IReadOnlyList<string>> RawEquipmentPriorities(ChaosModePage page)
        =>
        [
            page.Context.Config.GetStringList("装备1号位优先级"),
            page.Context.Config.GetStringList("装备2号位优先级"),
            page.Context.Config.GetStringList("装备3号位优先级")
        ];

    /// <summary>Python _equipment_priority：按目标主战员当前记录算出的生效优先级。</summary>
    private static IReadOnlyList<string> EffectiveEquipmentPriority(ChaosModePage page, int slot)
        => ChaosEquipmentLogic.EffectivePriority(
            RawEquipmentPriorities(page),
            slot,
            page.State.EquipmentNames,
            page.State.EquipmentQualities,
            ChaosEquipmentCatalog.Default);

    /// <summary>Python _current_equipment_for_slot。</summary>
    private static (string Name, int Rank) CurrentEquipmentForSlot(ChaosModePage page, int slot)
        => ChaosEquipmentLogic.CurrentEquipmentForSlot(
            page.State.EquipmentNames,
            page.State.EquipmentQualities,
            slot,
            RawEquipmentPriorities(page),
            ChaosEquipmentCatalog.Default);

    /// <summary>Python _unique_equipment_block_reason（按目标主战员的装备位记录判断）。</summary>
    private static string UniqueEquipmentBlockReason(
        ChaosModePage page,
        ChaosEquipmentCandidate candidate,
        bool isUnique)
        => ChaosEquipmentLogic.UniqueBlockReason(
            page.State.EquipmentNames,
            page.State.EquipmentQualities,
            candidate.Slot,
            isUnique,
            candidate.Rank,
            candidate.Name,
            RawEquipmentPriorities(page),
            ChaosEquipmentCatalog.Default);

    /// <summary>
    /// Python _shop_unique_block_reason (utils.py:2690)：德朗商店货架上的独特装备注定装不上目标主战员时返回原因，否则空串。
    /// 供商店处理器（Python handle_shop，utils.py:5722）调用；B1 不改商店处理器。
    /// </summary>
    private static string ShopUniqueBlockReason(ChaosModePage page, string itemName)
        => ChaosEquipmentLogic.ShopUniqueBlockReason(
            page.State.EquipmentNames,
            page.State.EquipmentQualities,
            itemName,
            RawEquipmentPriorities(page),
            ChaosEquipmentCatalog.Default);

    /// <summary>
    /// 是否跟踪刷存档主战员（Python tracks_target_member = "刷存档主战员" in default_config）。
    /// 与 Python 卡厄思模式一致恒为真：⚙「刷存档主战员」留空时认不出头像，目标为空，
    /// 不会把第 1 号主战员当成刷存档目标。
    /// </summary>
    private static bool TracksTargetMember(ChaosModePage page) => true;

    private static (double X, double Y) LevelTagCenter(ChaosModePage page, OcrTextLine tag)
        => ((tag.Region.X + (tag.Region.Width / 2d)) / page.Frame.Width,
            (tag.Region.Y + (tag.Region.Height / 2d)) / page.Frame.Height);

    /// <summary>Python _member_equipment_qualities：读某个主战员 3 个装备位的实时品质（调试日志记两个检测点的 RGB）。</summary>
    private static IReadOnlyList<string?> ReadMemberEquipmentQualities(ChaosModePage page, OcrTextLine tag)
    {
        var (centerX, centerY) = LevelTagCenter(page, tag);
        var readings = ChaosEquipmentLogic.MemberEquipmentQualities(page.Frame, centerX, centerY);
        for (var slot = 0; slot < readings.Count; slot++)
        {
            var reading = readings[slot];
            page.Context.LogDebug(
                $"第{slot + 1}号装备位空槽检测RGB={reading.EmptyProbeRgb}，品质检测RGB={reading.QualityProbeRgb}，"
                + $"识别品质={(string.IsNullOrEmpty(reading.Quality) ? "未安装" : reading.Quality)}");
        }

        return readings.Select(reading => reading.Quality).ToArray();
    }

    /// <summary>
    /// Python handle_equipment (utils.py:3346-3358)：按目标主战员那一行的实时颜色刷新装备位记录，
    /// 空槽就清掉记录的装备名和描述；读不到品质（截图为空）的位跳过。
    /// </summary>
    private static void RefreshTargetEquipmentSlots(ChaosModePage page, OcrTextLine targetTag)
    {
        var liveQualities = ReadMemberEquipmentQualities(page, targetTag);
        for (var slot = 0; slot < liveQualities.Count && slot < 3; slot++)
        {
            var liveQuality = liveQualities[slot];
            if (liveQuality is null)
            {
                continue;
            }

            page.State.EquipmentQualities[slot] = liveQuality;
            if (liveQuality.Length > 0)
            {
                continue;
            }

            if (page.State.EquipmentNames[slot].Length > 0)
            {
                page.Context.LogInfo(
                    $"第{slot + 1}号装备位实际为空，清除记录装备「{page.State.EquipmentNames[slot]}」",
                    "activity");
            }

            page.State.EquipmentNames[slot] = string.Empty;
            page.State.EquipmentDescriptions[slot] = string.Empty;
        }
    }

    /// <summary>Python _check_chaos_equipment_drop：只在获得装备页面（非购买）调用。</summary>
    private static void CheckChaosEquipmentDrop(ChaosModePage page, string ocrName)
        => ChaosEquipmentLogic.CheckChaosEquipmentDrop(
            page.State,
            page.Context.GetTaskConfig(ChaosEquipmentLogic.ChaosEquipmentRestartKey, false),
            ocrName,
            RawEquipmentPriorities(page),
            ChaosEquipmentCatalog.Default,
            message => page.Context.LogInfo(message, "activity"));

    private static T RandomChoice<T>(ChaosModePage page, IReadOnlyList<T> items)
        => items[page.State.EquipmentRandom.Next(items.Count)];

    /// <summary>认不全 3 行主战员时多等几帧再分配（安装页动画还没停，等级标签可能没全匹配上）。</summary>
    private const string TeammateRowsMissKey = "equipment-teammate-rows";

    /// <summary>⚙「不需要的装备分给队友」（C# 新增，默认开）。</summary>
    private static bool IsUnneededEquipmentToTeammateEnabled(ChaosModePage page)
        => page.Context.GetTaskConfig(ChaosEquipmentLogic.UnneededEquipmentToTeammateKey, true);

    /// <summary>
    /// 有意差异（实机 2026-12-28 23:38:17「刷存档主战员不需要的装备直接点击「提炼」」，用户 2026-12-29 要求）：
    /// 获得装备页面（非购买页）上刷存档主战员不需要的装备，分给其他主战员而不是提炼。选人规则见
    /// <see cref="ChaosEquipmentLogic.ChooseTeammate"/>；点的位置与其他主战员分支相同 (0.756, 该行等级标签中心 y)，
    /// 点完后走已有的确认等待（<see cref="BeginEquipmentInstallConfirmation"/>），不改刷存档主战员的装备位记录。
    /// </summary>
    /// <returns>
    /// <c>Handled = true</c>：本帧已处理（点了队友，或点击被画面校验拦下 / 等主战员行认全），处理器返回 true；
    /// <c>Handled = false</c>：没人能接收，<c>FallbackReason</c> 写原因，调用方退回「提炼」。
    /// </returns>
    private static async ValueTask<(bool Handled, string FallbackReason)> TryGiveUnneededEquipmentToTeammateAsync(
        ChaosModePage page,
        IReadOnlyList<OcrTextLine> memberTags,
        int targetIndex,
        ChaosEquipmentCandidate candidate,
        bool candidateUnique,
        string currentName,
        string installReason,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        var candidateKey = $"{candidate.Slot}|{candidate.OcrName}";
        if (!string.Equals(state.TeammateEquipmentCandidateKey, candidateKey, StringComparison.Ordinal))
        {
            state.ResetTeammateEquipment();
            state.ResetRecognitionMiss(TeammateRowsMissKey);
            state.TeammateEquipmentCandidateKey = candidateKey;
        }

        if (memberTags.Count < 3)
        {
            var waitRounds = Math.Clamp(
                page.Context.GetTaskConfig(ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey, 2),
                1,
                10);
            var missCount = state.IncrementRecognitionMiss(TeammateRowsMissKey);
            if (missCount <= waitRounds)
            {
                page.Context.LogInfo(
                    $"安装装备界面只认出{memberTags.Count}名主战员，等待下一帧再分配不需要的装备（{missCount}/{waitRounds}）。",
                    "warning");
                return (true, string.Empty);
            }
        }

        state.ResetRecognitionMiss(TeammateRowsMissKey);
        var memberQualities = new IReadOnlyList<string?>[memberTags.Count];
        for (var index = 0; index < memberTags.Count; index++)
        {
            if (index == targetIndex)
            {
                memberQualities[index] = [];
                continue;
            }

            var (centerX, centerY) = LevelTagCenter(page, memberTags[index]);
            var qualities = ChaosEquipmentLogic.MemberEquipmentQualities(page.Frame, centerX, centerY)
                .Select(reading => reading.Quality)
                .ToArray();
            memberQualities[index] = qualities;
            page.Context.LogDebug(
                $"第{index + 1}号主战员装备位取色: "
                + string.Join(
                    "，",
                    qualities.Select((quality, slot) =>
                        $"{slot + 1}号位={(quality is null ? "未知" : quality.Length == 0 ? "未安装" : quality)}")));
        }

        var choice = ChaosEquipmentLogic.ChooseTeammate(
            memberQualities,
            targetIndex,
            candidate.Slot,
            candidateUnique,
            state.TeammateEquipmentRejectedMembers);
        if (choice.MemberIndex is not int memberIndex)
        {
            return (false, choice.Reason);
        }

        var clickY = LevelTagCenter(page, memberTags[memberIndex]).Y;
        page.Context.LogInfo(
            $"{candidate.Slot + 1}号位装备「{candidate.Name}」刷存档主战员不需要（当前装备「{currentName}」，{installReason}），"
            + $"分给第{memberIndex + 1}号主战员（{choice.Reason}）",
            "activity");
        await ClickPointAsync(
                page,
                new RelativePoint(0.756, clickY),
                $"不需要的装备分给第{memberIndex + 1}号主战员",
                cancellationToken)
            .ConfigureAwait(false);
        if (state.LastClickBlocked)
        {
            page.Context.LogInfo(
                "主战员选择点击被画面校验拦下，本帧不记录选人、不进入确认阶段，等待下一帧重新选择主战员。",
                "warning");
            return (true, string.Empty);
        }

        state.PendingTeammateEquipmentMember = memberIndex;
        state.TeammateEquipmentGreyConfirmFrames = 0;
        BeginEquipmentInstallConfirmation(page);
        return (true, string.Empty);
    }

    /// <summary>
    /// 点了队友那一行后确认按钮为灰色：第 1 帧先不下结论，再等一帧。实机 2026-12-29 00:11:20–00:11:24（帧 #33→#36→#37）：
    /// 点主战员后 1 秒截的第一帧画面还没显示选中（OCR 与点击前相同），灰色确认被当成「没选中」，下一帧才显示选中。
    /// 只用于「不需要的装备分给队友」；刷存档主战员接收装备的确认流程不变。
    /// </summary>
    /// <returns>true：本帧等待（处理器返回 true）；false：按已有逻辑判定没选中。</returns>
    private static bool ShouldWaitForTeammateConfirm(ChaosModePage page)
    {
        var state = page.State;
        if (state.PendingTeammateEquipmentMember is not int member)
        {
            return false;
        }

        state.TeammateEquipmentGreyConfirmFrames++;
        if (state.TeammateEquipmentGreyConfirmFrames >= 2)
        {
            return false;
        }

        page.Context.LogInfo(
            $"选中第{member + 1}号主战员后确认按钮仍为灰色，可能画面还没刷新，再等一帧。",
            "activity");
        return true;
    }

    /// <summary>
    /// 安装确认结束时调用（<see cref="CompleteEquipmentInstallAttempt"/>）：装上了就清空记录；
    /// 没装上、且这次是「不需要的装备分给队友」点的那一行，就把这一行记为本件装备不能接收，下次选别人或退回「提炼」。
    /// </summary>
    private static void EndTeammateEquipmentAttempt(ChaosModePage page, bool installed)
    {
        var state = page.State;
        if (installed)
        {
            state.ResetTeammateEquipment();
            return;
        }

        if (state.PendingTeammateEquipmentMember is int member)
        {
            state.PendingTeammateEquipmentMember = null;
            state.TeammateEquipmentGreyConfirmFrames = 0;
            state.TeammateEquipmentRejectedMembers.Add(member);
            page.Context.LogInfo(
                $"第{member + 1}号主战员没能接收这件装备，本件不再分给他。",
                "warning");
        }
    }

    /// <summary>
    /// 不在等确认时，画面已经离开装备页（路由不是 equipment）就清掉「分给队友」的失败记录，
    /// 避免下一件同名装备沿用这一件的结论。只有记录非空时才解析路由。
    /// </summary>
    private void ForgetTeammateEquipmentAfterLeavingInstallPage(ChaosModePage page)
    {
        if (page.State.TeammateEquipmentCandidateKey.Length == 0)
        {
            return;
        }

        var route = _frameRouter.Resolve(page);
        if (route is null || string.Equals(route.Id, "equipment", StringComparison.Ordinal))
        {
            return;
        }

        page.State.ResetTeammateEquipment();
    }

    // ------------------------------------------------------------------
    // 批次 W5（实机 2026-12-29 00:11:20–24，W4 报告 1.1 节末）：点刷存档主战员那一行后第一帧画面滞后。
    // 00:11:20 点第 3 号那一行 → 1 秒后的帧 #36 和点击前完全一样，确认按钮判为灰色 →「回到选人重新选择」并回退装备记录
    // → 帧 #37 第 3 行已选中（出现「+30」），选中高亮让该行 1 号位取色变成「传说」→「品质史诗不高于传说」→ 需要的装备被提炼。
    // 改法：① 点人后第一帧灰色先再等一帧（同队友分支 ShouldWaitForTeammateConfirm）；② 确认没成功、回到选人时
    // 沿用点击前的决定，不按选中高亮改变后的取色重新判定品质（同一件装备最多再点 MaxTargetInstallDecisionReuses 次）。
    // 有意差异（实机 2026-12-28）：Python 每帧都按实时颜色重新判定。
    // ------------------------------------------------------------------

    /// <summary>同一件装备沿用点击前的决定最多再点几次刷存档主战员那一行（之后按当前画面重新判定）。</summary>
    private const int MaxTargetInstallDecisionReuses = 2;

    private static string TargetInstallCandidateKey(ChaosEquipmentCandidate candidate)
        => $"{candidate.Slot}|{candidate.OcrName}";

    /// <summary>点了要装给的那一行（点击没被拦）之后记下决定，并重置灰色确认计数。</summary>
    private static void RememberTargetInstallDecision(
        ChaosModePage page,
        ChaosEquipmentCandidate candidate,
        int memberIndex,
        string targetLabel,
        string currentName,
        string currentQuality,
        string reason)
    {
        var key = TargetInstallCandidateKey(candidate);
        var previous = page.State.TargetInstallDecision;
        var reuses = previous is not null
                     && string.Equals(previous.CandidateKey, key, StringComparison.Ordinal)
                     && previous.MemberIndex == memberIndex
            ? previous.Reuses + 1
            : 0;
        page.State.TargetInstallDecision = new EquipmentTargetInstallDecision(
            key,
            memberIndex,
            targetLabel,
            candidate.Name,
            candidate.Priority,
            candidate.Rank,
            currentName,
            currentQuality,
            reason,
            reuses);
        page.State.TargetInstallGreyConfirmFrames = 0;
    }

    /// <summary>
    /// 回到选人（不在等确认）时：同一件装备、要装给的还是同一行，就返回点击前的决定，调用方不再按实时颜色刷新装备位、
    /// 不重新判定品质；别的情况清掉记录返回 null，按原逻辑判定。
    /// </summary>
    private static EquipmentTargetInstallDecision? TryReuseTargetInstallDecision(
        ChaosModePage page,
        ChaosEquipmentCandidate candidate,
        int? preferredMemberIndex,
        bool isPurchasePage)
    {
        var decision = page.State.TargetInstallDecision;
        if (decision is null)
        {
            return null;
        }

        if (isPurchasePage
            || preferredMemberIndex != decision.MemberIndex
            || !string.Equals(decision.CandidateKey, TargetInstallCandidateKey(candidate), StringComparison.Ordinal))
        {
            page.State.ResetTargetInstallDecision();
            return null;
        }

        if (decision.Reuses >= MaxTargetInstallDecisionReuses)
        {
            page.Context.LogInfo(
                $"{candidate.Slot + 1}号位装备「{decision.CandidateName}」已按点击前的决定点了{decision.Reuses + 1}次{decision.TargetLabel}仍没装上，这次按当前画面重新判定。",
                "warning");
            page.State.ResetTargetInstallDecision();
            return null;
        }

        page.Context.LogInfo(
            $"{candidate.Slot + 1}号位装备「{decision.CandidateName}」刚才已决定装给{decision.TargetLabel}、点了那一行但没确认成功：沿用点击前的决定（原因={decision.Reason}），"
            + "不按选中高亮后的装备位取色重新判定品质。",
            "activity");
        return decision;
    }

    /// <summary>
    /// 点了刷存档主战员那一行后确认按钮为灰色：第 1 帧先不下结论，再等一帧（点击后第一帧画面可能还没刷新）。
    /// </summary>
    /// <returns>true：本帧等待（处理器返回 true）；false：按已有逻辑判定没选中。</returns>
    private static bool ShouldWaitForTargetMemberConfirm(ChaosModePage page)
    {
        var state = page.State;
        if (state.PendingTeammateEquipmentMember is not null || state.TargetInstallDecision is not { } decision)
        {
            return false;
        }

        state.TargetInstallGreyConfirmFrames++;
        if (state.TargetInstallGreyConfirmFrames >= 2)
        {
            return false;
        }

        page.Context.LogInfo(
            $"选中{decision.TargetLabel}后确认按钮仍为灰色，可能画面还没刷新，再等一帧。",
            "activity");
        return true;
    }

    /// <summary>安装确认结束时调用（<see cref="CompleteEquipmentInstallAttempt"/>）：装上了就清空决定；没装上只重置灰色计数。</summary>
    private static void EndTargetInstallAttempt(ChaosModePage page, bool installed)
    {
        if (installed)
        {
            page.State.ResetTargetInstallDecision();
            return;
        }

        page.State.TargetInstallGreyConfirmFrames = 0;
    }

    /// <summary>不在等确认时，画面已经离开装备页（路由不是 equipment）就清掉点击前的决定。只有记录非空时才解析路由。</summary>
    private void ForgetTargetInstallDecisionAfterLeavingInstallPage(ChaosModePage page)
    {
        if (page.State.TargetInstallDecision is null)
        {
            return;
        }

        var route = _frameRouter.Resolve(page);
        if (route is null || string.Equals(route.Id, "equipment", StringComparison.Ordinal))
        {
            return;
        }

        page.State.ResetTargetInstallDecision();
    }

    /// <summary>
    /// 商店批次（Python handle_shop）实现：购买装备页面出现时，把 task._shop_pending_item 移入
    /// task._shop_inspected_items 并清空（utils.py:3227-3232，#19 商店之后不再点开这件）。
    /// 没有实现时调用会被编译器去掉。
    /// </summary>
    static partial void OnEquipmentPurchasePageOpened(ChaosModePage page);

    // IsEquipmentEngravingEnabled（⚙「刷装备刻印」）和 FirstLayerEngravingCheckFailed
    // （Python _first_layer_engraving_check_failed, utils.py:2653）在 ChaosModeTask.Engraving.cs。

    /// <summary>
    /// Python #81 的路由条件：有退出时机，且顶部生命值可读（不写日志）。第一层Boss后刻印数量用不写状态的
    /// FirstLayerEngravingCheckWouldFail，真正的判定（缓存结论、记日志）在处理器里做。
    /// </summary>
    private static bool ShouldHandlePendingChaosEquipmentEscape(ChaosModePage page)
        => (ChaosEquipmentLogic.ChaosEquipmentEscapeDue(page.State) || FirstLayerEngravingCheckWouldFail(page))
           && FindBoxAtPoint(page, 0.209, 0.040) is { } hpBox
           && Regex.Match(hpBox.Text, @"(\d+)/(\d+)") is { Success: true } match
           && int.TryParse(match.Groups[2].Value, out var maxHp)
           && maxHp > 0;

    // Python handle_pending_chaos_equipment_escape (utils_chaos.py:315)：混沌装备不符重开 / 第一层Boss后刻印数量不达标，
    // 退出时机到了、画面回到顶部生命值可读的常规界面时点右上角菜单。菜单里的「逃脱」由 escape 路由（Python #79）点击。
    private static async ValueTask<bool> HandlePendingChaosEquipmentEscapeAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var chaosDue = ChaosEquipmentLogic.ChaosEquipmentEscapeDue(page.State);
        var engravingDue = FirstLayerEngravingCheckFailed(page);
        if (!chaosDue && !engravingDue)
        {
            return false;
        }

        if (GetCurrentHpPercent(page) is null)
        {
            return false;
        }

        page.Context.LogInfo(
            chaosDue
                ? "刷到的混沌系列装备不是想要的，触发退出重开：点击右上角菜单按钮"
                : "第一层Boss后刻印数量不达标，触发退出重开：点击右上角菜单按钮",
            "activity");
        await RequestMenuEscapeAsync(
                page,
                chaosDue ? "混沌装备不符重开" : "第一层Boss后刻印数量不达标",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 点右上角菜单 (0.959, 0.053)，并下发逃脱指令，让 escape 路由在菜单里点「逃脱」（它写 IsEscaped = true）。
    /// C# 的 escape 路由没有指令时会点「取消」，所以这里必须带指令。
    /// 路线选择页面（Python #4 handle_route_selection，utils.py:4579）到退出时机时也应调用这里。
    /// </summary>
    private static async ValueTask RequestMenuEscapeAsync(
        ChaosModePage page,
        string reason,
        CancellationToken cancellationToken)
    {
        await ClickPointAsync(
                page,
                ChaosMenuButtonPoint,
                $"{reason}：点击右上角菜单",
                cancellationToken)
            .ConfigureAwait(false);
        if (!page.State.LastClickBlocked && !page.Commands.HasPendingEscape)
        {
            page.Commands.Dispatch(new EscapeCommand(reason, DateTimeOffset.UtcNow));
        }
    }
}
