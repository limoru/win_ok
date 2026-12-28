using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 赛季「回荡在银河中的歌声」的两个面具页面（批次 B2a）：
/// Python #18 handle_chaos_mask_engraving（utils_chaos.py:877，面具卡牌刻印获取页面）和
/// #23 handle_mask_card + _click_mask_card_skip（utils_chaos.py:1016–1145，面具卡牌获得页面）。
/// <para>
/// 与 Python 一样不按「赛季内容」开关屏蔽：这两个页面只会在该赛季出现。
/// 配置和 OCR 文字都按 Python <c>_normalize_text</c> / <c>_simplify_texts</c> 转成简体再比较，繁中服也能命中。
/// </para>
/// <para>
/// Python 在一次调用里连续做多步（点刻印槽后读描述、长按卡牌看详情、等动画重识别），C# 每帧只用
/// 一张截图决策，所以拆成跨帧的小状态机（ChaosRunState.Mask.cs）。
/// </para>
/// </summary>
public sealed partial class ChaosModeTask
{
    [ChaosGameText]
    private static readonly GameTextEntry[] MaskGameTexts =
    [
        // Python _get_game_text(task, "替换")：繁中服映射为「更换」（game_text_map/zh_tw.py:51）。
        new("替换", ["替换", "替換"], TraditionalOnly: ["更换", "更換"])
    ];

    /// <summary>Python default_config['面具卡牌刻印']（ChaosMode.py:101）。</summary>
    internal const string MaskEngravingConfigKey = "面具卡牌刻印";

    internal const string MaskEngravingConfigDefault = "自身攻击卡牌伤害总量提升30%";

    /// <summary>Python default_config['指定面具卡牌']（ChaosMode.py:100）。</summary>
    internal const string MaskCardConfigKey = "指定面具卡牌";

    internal const string MaskCardConfigDefault = "丢弃最多2张卡牌";

    /// <summary>#11 信息统计页面记录刷存档主战员时截下的头像特征（TargetMemberAvatarCatalog）。</summary>
    internal const string MaskCardOwnerFeature = "target_member_in_mask_card";

    internal const string MaskEngravingRouteId = "mask-engraving";
    internal const string MaskCardRouteId = "mask-card";
    internal const string MaskCardOwnerCheckRouteId = "mask-card-owner-check";

    /// <summary>
    /// 跨帧步骤之间最长隔多久；再久没回到这一页就当本轮已中断，从头开始（Python 每次调用都从头做）。
    /// Python 一次调用里三张卡的长按检测约 16 秒；C# 每步一帧，正常远小于这个值。
    /// </summary>
    internal static readonly TimeSpan MaskFlowStaleAfter = TimeSpan.FromSeconds(30);

    /// <summary>Python <c>for _ in range(2)</c>：识别不足 3 张面具卡时最多再识别 2 次。</summary>
    private const int MaskCardRecognitionRetryLimit = 2;

    /// <summary>Python find_one(..., threshold=0.6)。</summary>
    internal const double MaskCardOwnerThreshold = 0.6;

    /// <summary>Python mouse_down → sleep(2) → mouse_up。</summary>
    private static readonly TimeSpan MaskCardLongPressDuration = TimeSpan.FromSeconds(2);

    // ── #18 面具卡牌刻印获取页面的坐标（utils_chaos.py:883–1013） ───────────────────
    private static readonly RelativeRegion MaskEngravingDescRegion = new(0.583, 0.463, 0.937, 0.621);
    private static readonly RelativeRegion MaskEngravingSlotDescRegion = new(0.589, 0.336, 0.898, 0.487);
    private static readonly RelativeRegion MaskEngravingNewDescRegion = new(0.589, 0.601, 0.902, 0.762);
    private static readonly RelativePoint MaskEngravingRefreshPoint = new(0.913, 0.667);
    private static readonly RelativePoint MaskEngravingReplaceRefreshPoint = new(0.916, 0.810);
    private static readonly RelativePoint MaskEngravingSlot1Point = new(0.399, 0.472);
    private static readonly RelativePoint MaskEngravingSlot2Point = new(0.399, 0.610);
    private static readonly RelativePoint MaskEngravingSkipPoint = new(0.747, 0.932);

    // ── #23 面具卡牌获得页面的坐标（utils_chaos.py:1016–1145） ─────────────────────
    private static readonly RelativeRegion MaskCardOwnerRegion = new(0.006, 0.010, 0.081, 0.131);
    private static readonly RelativeRegion MaskCardRefreshRegion = new(0.120, 0.890, 0.340, 0.965);
    private static readonly RelativePoint MaskCardDetailClosePoint = new(0.513, 0.931);
    private static readonly RelativePoint MaskCardRefreshPoint = new(0.220, 0.931);
    private static readonly RelativePoint MaskCardSkipPoint = new(0.762, 0.931);

    /// <summary>Python re.search(r'(\d+)/3', ...)（刻印页刷新按钮）。</summary>
    private static readonly Regex MaskEngravingRefreshPattern = new(@"(\d+)/3", RegexOptions.CultureInvariant);

    /// <summary>Python re.search(r'(\d+)\s*[/／]\s*3', ...)（面具卡牌页左下角刷新区域）。</summary>
    private static readonly Regex MaskCardRefreshPattern = new(@"(\d+)\s*[/／]\s*3", RegexOptions.CultureInvariant);

    /// <summary>
    /// 优先级（已占用的值见 GetFrameRoutePriorities）：
    /// <list type="bullet">
    /// <item>mask-engraving = 49。Python #18 排在 #16 handle_center_confirm（C# shared-confirmation 50）之后、
    /// #19 handle_equipment（C# 54，以及排在它前面的 51 copy-member / 52 main-member-flash / 53 boss-equipment-reward）之前，
    /// 50–54 之间没有空位。所以取 49，并在判定里让出中心确认弹窗（<see cref="IsMaskEngravingPage"/>），
    /// 效果等同排在 50 之后。#17 handle_archive_target_member 在 C# 不是路由（HandlePageAsync 里先于路由执行）。</item>
    /// <item>mask-card = 80。Python #23 排在 #20 handle_card_assign（C# 55）、#22 handle_confirm 之后、#24 handle_convert（C# 90）之前。
    /// C# 的通用 confirm 排在最后（601），为保持 Python「#22 先于 #23」，处理器自己先点已激活的底部确认（见 HandleMaskCardAsync）。</item>
    /// <item>mask-card-owner-check = 7。Python 在 handle_mask_card 的一次调用里长按卡牌、立刻看详情页、点关闭，
    /// 中间不会轮到别的处理器。C# 长按后下一帧才看得到详情页，所以这一帧由这条只在「刚长按过」时成立的路由先接住，
    /// 排在 close-page（5，优先浮层）之后、其余路由之前。</item>
    /// </list>
    /// 三条都不走动作边界：刻印页「点刻印1 → 点刻印2 → 刷新」、卡牌页「长按 → 关闭 → 长按」都是同一页面上的连续步骤，
    /// Python 每次调用都重新判断，不做「同一路由动作去重」（与 gather-action、copy-member 等同理）。
    /// </summary>
    [ChaosFeatureRoutes("面具刻印与面具卡牌")]
    private static FrameRoute<ChaosModePage>[] MaskFeatureRoutes() =>
    [
        Route(MaskCardOwnerCheckRouteId, 7, IsMaskCardOwnerCheckPending, HandleMaskCardOwnerCheckAsync,
                useActionBoundary: false),
        Route(MaskEngravingRouteId, 49, IsMaskEngravingPage, HandleChaosMaskEngravingAsync,
                useActionBoundary: false),
        Route(MaskCardRouteId, 80, IsMaskCardPage, HandleMaskCardAsync,
                useActionBoundary: false)
    ];

    // ════════════════════════ #18 handle_chaos_mask_engraving ════════════════════════

    /// <summary>
    /// Python utils_chaos.py:883–885：(0.499, 0.126) 处的文字包含「面具卡牌刻印」。
    /// 另外让出中心确认弹窗：Python #16 handle_center_confirm 排在 #18 之前（见路由优先级说明）。
    /// </summary>
    private static bool IsMaskEngravingPage(ChaosModePage page)
        => HasContainedTextAtPoint(page, 0.499, 0.126, "面具卡牌刻印")
           && !HasCenterConfirmationOnPage(page);

    // Python handle_chaos_mask_engraving (utils_chaos.py:877)
    private static async ValueTask<bool> HandleChaosMaskEngravingAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!HasContainedTextAtPoint(page, 0.499, 0.126, "面具卡牌刻印"))
        {
            return false;
        }

        var verbose = ShouldLogMaskState(page, "mask-engraving");
        if (verbose)
        {
            page.Context.LogInfo("检测到面具卡牌刻印获取页面", "activity");
        }

        // Python 890–892：右下角确认按钮还没出现（或去掉符号后不是「确认」）时交给后面的处理器。
        if (!HasTextAtPoint(page, 0.921, 0.931, "确认"))
        {
            return false;
        }

        var specify = ReadMaskConfigText(page, MaskEngravingConfigKey, MaskEngravingConfigDefault);

        // Python 900：(0.495, 0.221) 处有「替换」（繁中服「更换」）就是替换模式。
        var replaceBox = FindBoxAtPoint(page, 0.495, 0.221);
        if (replaceBox is not null && ContainsAny(page, replaceBox, "替换"))
        {
            return await HandleMaskEngravingReplaceAsync(page, specify, verbose, cancellationToken)
                .ConfigureAwait(false);
        }

        page.State.ResetMaskEngravingFlow();
        if (verbose)
        {
            page.Context.LogInfo("无替换模式，执行原逻辑", "activity");
        }

        // Python 980–986：刻印描述包含配置（普通的整段包含；配置为空时也算包含）就交给通用「确认」。
        var description = FoldMaskText(RegionText(page, MaskEngravingDescRegion));
        if (verbose)
        {
            page.Context.LogInfo($"刻印描述: {description}", "activity");
        }

        if (description.Contains(specify, StringComparison.Ordinal))
        {
            if (verbose)
            {
                page.Context.LogInfo($"刻印描述包含「{specify}」，交给确认按钮处理", "activity");
            }

            return false;
        }

        // Python 988–999：(0.913, 0.667) 处读到「n/3」且 n > 0 就刷新。
        if (TryReadMaskEngravingRefresh(page, 0.913, 0.667, out var remaining))
        {
            page.Context.LogInfo($"未命中指定刻印，剩余刷新次数: {remaining}", "activity");
            if (remaining > 0)
            {
                await ClickPointAsync(
                        page,
                        MaskEngravingRefreshPoint,
                        $"剩余刷新次数{remaining}>0，点击刷新",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        // Python 1001–1013：没命中也不能刷新时点「跳过」，绝不交给通用「确认」装上不要的刻印。
        page.Context.LogInfo("未命中指定刻印且无可刷新次数，点击跳过", "activity");
        var skipBox = FindTextAnywhere(page, GameText(page, "跳过"));
        if (skipBox is not null)
        {
            await ClickTextAsync(page, skipBox, "面具卡牌刻印未命中，点击「跳过」", cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await ClickPointAsync(page, MaskEngravingSkipPoint, "面具卡牌刻印未命中，点击固定跳过位置", cancellationToken)
                .ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Python utils_chaos.py:900–976（替换模式，A 逻辑）。
    /// <para>
    /// 有意差异：Python 点刻印1、刻印2 之后都没有重新 OCR，两次读到的都是点击前截图里同一段文字
    /// （流程图 h.handle_chaos_mask_engraving 注释 n1），于是「刻印1 命中」时刻印2 必然也「命中」并直接跳过，
    /// 「刻印1 命中、刻印2 没命中 → 新刻印替换刻印2」这条路走不到。C# 每次点完槽位，在下一帧（点击之后的新画面）
    /// 读这一槽的描述，按 Python 文档写的意图判断两个槽。
    /// </para>
    /// </summary>
    private static async ValueTask<bool> HandleMaskEngravingReplaceAsync(
        ChaosModePage page,
        string specify,
        bool verbose,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        if (state.MaskEngravingSelectedSlot != 0
            && DateTimeOffset.UtcNow - state.MaskEngravingSlotClickedAt > MaskFlowStaleAfter)
        {
            state.ResetMaskEngravingFlow();
        }

        if (state.MaskEngravingSelectedSlot == 0)
        {
            // Python 902–905：点击刻印1。描述在下一帧读。
            page.Context.LogInfo("检测到替换模式（A逻辑），点击刻印1", "activity");
            await ClickPointAsync(page, MaskEngravingSlot1Point, "面具卡牌刻印替换模式：点击刻印1", cancellationToken)
                .ConfigureAwait(false);
            state.MaskEngravingSelectedSlot = 1;
            state.MaskEngravingSlotClickedAt = DateTimeOffset.UtcNow;
            return true;
        }

        var slotDescription = FoldMaskText(RegionText(page, MaskEngravingSlotDescRegion));
        if (state.MaskEngravingSelectedSlot == 1)
        {
            page.Context.LogInfo($"刻印1描述: {slotDescription}", "activity");
            if (!slotDescription.Contains(specify, StringComparison.Ordinal))
            {
                // Python 911–929：刻印1 没命中，看新刻印 / 刷新 / 跳过。
                return await HandleMaskEngravingSlotMissAsync(page, specify, "刻印1", cancellationToken)
                    .ConfigureAwait(false);
            }

            // Python 931–935：刻印1 命中，点击刻印2。
            page.Context.LogInfo("刻印1命中，点击刻印2", "activity");
            await ClickPointAsync(page, MaskEngravingSlot2Point, "面具卡牌刻印替换模式：点击刻印2", cancellationToken)
                .ConfigureAwait(false);
            state.MaskEngravingSelectedSlot = 2;
            state.MaskEngravingSlotClickedAt = DateTimeOffset.UtcNow;
            return true;
        }

        page.Context.LogInfo($"刻印2描述: {slotDescription}", "activity");
        if (slotDescription.Contains(specify, StringComparison.Ordinal))
        {
            // Python 940–945：两个槽都已是目标刻印，点跳过。
            state.ResetMaskEngravingFlow();
            page.Context.LogInfo("刻印2也命中配置，点击跳过", "activity");
            await ClickPointAsync(page, MaskEngravingSkipPoint, "面具卡牌刻印两个槽都已命中，点击跳过", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python 947–976：刻印2 没命中，后续与刻印1 没命中完全相同。
        return await HandleMaskEngravingSlotMissAsync(page, specify, "刻印2", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Python utils_chaos.py:913–929 / 950–976：当前槽没命中后的新刻印、刷新、跳过。</summary>
    private static async ValueTask<bool> HandleMaskEngravingSlotMissAsync(
        ChaosModePage page,
        string specify,
        string slotLabel,
        CancellationToken cancellationToken)
    {
        // 这三条出口都结束本轮：下一次进入替换模式从刻印1重新开始（Python 每次调用都从刻印1开始）。
        page.State.ResetMaskEngravingFlow();
        var newDescription = FoldMaskText(RegionText(page, MaskEngravingNewDescRegion));
        page.Context.LogInfo($"新刻印描述: {newDescription}", "activity");
        if (newDescription.Contains(specify, StringComparison.Ordinal))
        {
            // 交给后面的通用「确认」，替换当前选中的槽。
            page.Context.LogInfo($"新刻印命中「{specify}」，交给确认按钮", "activity");
            return false;
        }

        if (TryReadMaskEngravingRefresh(page, 0.916, 0.810, out var remaining))
        {
            page.Context.LogInfo($"{slotLabel}未命中，剩余刷新次数: {remaining}", "activity");
            if (remaining > 0)
            {
                await ClickPointAsync(
                        page,
                        MaskEngravingReplaceRefreshPoint,
                        "面具卡牌刻印替换模式：点击刷新",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        // 替换模式不找「跳过」文字，直接点固定位置。
        page.Context.LogInfo("无法刷新，点击跳过", "activity");
        await ClickPointAsync(page, MaskEngravingSkipPoint, "面具卡牌刻印替换模式：点击跳过", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Python find_box_at_point + re.search(r'(\d+)/3') + int(...)。</summary>
    private static bool TryReadMaskEngravingRefresh(
        ChaosModePage page,
        double x,
        double y,
        out int remaining)
    {
        remaining = 0;
        var box = FindBoxAtPoint(page, x, y);
        if (box is null)
        {
            return false;
        }

        var match = MaskEngravingRefreshPattern.Match(box.Text);
        if (!match.Success)
        {
            return false;
        }

        remaining = ParseMaskDigits(match.Groups[1].Value);
        return true;
    }

    // ════════════════════════ #23 handle_mask_card ════════════════════════

    /// <summary>
    /// Python utils_chaos.py:1033–1041：(0.507, 0.090) 处的文字同时包含「面具」「获得」「卡牌」。
    /// </summary>
    private static bool IsMaskCardPage(ChaosModePage page)
        => FindBoxAtPoint(page, 0.507, 0.090) is { } box
           && ContainsAny(page, box, "面具")
           && ContainsAny(page, box, "获得")
           && ContainsAny(page, box, "卡牌");

    /// <summary>刚长按过一张面具卡（详情页应该已经打开），本帧要看归属头像。</summary>
    private static bool IsMaskCardOwnerCheckPending(ChaosModePage page)
    {
        var state = page.State;
        return state.MaskCardProbePendingIndex >= 0
               && page.FrameSequence > state.MaskCardProbeFrameSequence
               && DateTimeOffset.UtcNow - state.MaskCardProbeAt <= MaskFlowStaleAfter;
    }

    /// <summary>
    /// Python utils_chaos.py:1083–1104（循环体后半段）：长按之后看左上角有没有目标主战员头像，
    /// 找到就记下位置；然后点详情页的固定关闭位置。找到了或每张都看过，本轮归属检测结束。
    /// </summary>
    private static async ValueTask<bool> HandleMaskCardOwnerCheckAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        if (!IsMaskCardOwnerCheckPending(page))
        {
            return false;
        }

        var index = state.MaskCardProbePendingIndex;
        state.MaskCardProbePendingIndex = -1;

        // Python task.feature_exists("target_member_in_mask_card")：C# 的运行时头像模板在保存目标主战员后才注册
        // （与 CardFlow 的 target_member_in_select_card 相同）。
        var owner = state.SaveTargetMember
            ? FindFeatureOne(page, MaskCardOwnerFeature, MaskCardOwnerRegion, MaskCardOwnerThreshold)
            : null;
        if (owner is not null)
        {
            state.TargetMaskCardPosition = index;
            page.Context.LogInfo(
                $"人格面具卡牌归属检测: 第{index + 1}张属于目标主战员，相似度={owner.Confidence:0.0000}",
                "activity");
        }
        else
        {
            page.Context.LogInfo($"人格面具卡牌归属检测: 第{index + 1}张不属于目标主战员", "activity");
        }

        page.Context.LogInfo("人格面具卡牌详情页面触发关闭事件，点击固定关闭位置", "activity");
        await ClickPointAsync(page, MaskCardDetailClosePoint, "人格面具卡牌详情：点击固定关闭位置", cancellationToken)
            .ConfigureAwait(false);

        if (owner is not null || index + 1 >= state.MaskCardProbeCardCount)
        {
            // Python 1103–1105：找到了就不再看后面的；循环结束后写 _last_change_time。
            state.MaskCardProbeDone = true;
            state.FrameStuck.MarkChanged(DateTimeOffset.UtcNow);
        }
        else
        {
            state.MaskCardProbeNextIndex = index + 1;
        }

        return true;
    }

    // Python handle_mask_card (utils_chaos.py:1027)
    private static async ValueTask<bool> HandleMaskCardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsMaskCardPage(page))
        {
            return false;
        }

        var state = page.State;
        if (state.IsMaskCardProbeActive()
            && DateTimeOffset.UtcNow - state.MaskCardProbeAt > MaskFlowStaleAfter)
        {
            // 归属检测中途离开过这一页（隔了太多帧）：本轮作废，Python 下一次调用会从第一张重新检测。
            state.ResetMaskCardFlow();
        }

        // Python #22 handle_confirm 排在 #23 之前：底部有已激活的「确认」时 Python 先点它，轮不到本处理器。
        // C# 的通用 confirm 在最后（601），而且会让出卡牌奖励类标题的页面，所以在这里按 Python 顺序先点。
        // 只在本轮归属检测没进行到一半时这样做（Python 的长按检测在一次调用里做完，中间不会去点确认）。
        if (!state.IsMaskCardProbeActive() && FindActiveFooterConfirmBox(page) is { } confirm)
        {
            page.Context.LogInfo("检测到确认操作，点击确认", "activity");
            await ClickFooterConfirmAsync(page, confirm, "面具卡牌页面：点击已激活的确认", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var verbose = ShouldLogMaskState(page, "mask-card");
        if (verbose)
        {
            page.Context.LogInfo("检测到面具卡牌获得页面", "activity");
        }

        // Python 1044–1049：⚙「指定面具卡牌」为空（或不是文字）直接跳过。
        var specify = ReadMaskConfigText(page, MaskCardConfigKey, MaskCardConfigDefault);
        if (specify.Length == 0)
        {
            page.Context.LogInfo("指定面具卡牌配置为空，直接点击跳过", "activity");
            state.ResetMaskCardFlow();
            await ClickMaskCardSkipAsync(page, "指定面具卡牌配置为空，点击跳过", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python 1051–1065：只留名称里有「人格面具」的卡；不足 3 张时等动画结束重新识别，最多 2 次。
        var maskNames = GameText(page, "人格面具");
        var maskCards = page.Classification.Cards
            .Where(card => maskNames.Any(text => card.Name.Contains(text, StringComparison.Ordinal)))
            .ToArray();
        if (maskCards.Length < 3)
        {
            if (state.MaskCardRecognitionRetries > 0
                && DateTimeOffset.UtcNow - state.MaskCardRecognitionRetryAt > MaskFlowStaleAfter)
            {
                state.MaskCardRecognitionRetries = 0;
            }

            if (state.MaskCardRecognitionRetries < MaskCardRecognitionRetryLimit)
            {
                state.MaskCardRecognitionRetries++;
                state.MaskCardRecognitionRetryAt = DateTimeOffset.UtcNow;
                page.Context.LogInfo(
                    $"当前仅识别到{maskCards.Length}张人格面具卡牌，等待动画结束后重试识别（{state.MaskCardRecognitionRetries}/{MaskCardRecognitionRetryLimit}）",
                    "activity");
                // Python 重新整屏 OCR：下一帧不复用这一帧的识别结果。
                state.ForceRecognitionRefresh = true;
                return true;
            }

            page.Context.LogInfo("已选择过人格面具，点击跳过", "activity");
            state.ResetMaskCardFlow();
            await ClickMaskCardSkipAsync(page, "已选择过人格面具，点击跳过", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        state.MaskCardRecognitionRetries = 0;
        if (verbose)
        {
            page.Context.LogInfo("检测到3张人格面具卡牌", "activity");
        }

        // Python 1068–1105：本局还没找到属于目标主战员的卡（位置 = -1）时逐张长按检测。
        if (state.TargetMaskCardPosition == -1 && !state.MaskCardProbeDone)
        {
            var probeIndex = state.MaskCardProbeNextIndex;
            if (probeIndex < maskCards.Length)
            {
                var probeCard = maskCards[probeIndex];
                page.Context.LogInfo($"人格面具卡牌归属检测: 长按从左到右第{probeIndex + 1}张卡牌", "activity");
                await LongPressMaskCardAsync(
                        page,
                        new RelativePoint(probeCard.X, probeCard.Y),
                        $"人格面具卡牌归属检测：长按第{probeIndex + 1}张卡牌",
                        cancellationToken)
                    .ConfigureAwait(false);
                state.MaskCardProbePendingIndex = probeIndex;
                state.MaskCardProbeFrameSequence = page.FrameSequence;
                state.MaskCardProbeAt = DateTimeOffset.UtcNow;
                state.MaskCardProbeCardCount = maskCards.Length;
                return true;
            }

            // 卡牌张数比开始检测时少（识别抖动）：剩下的已经看不到，本轮检测到此为止。
            state.MaskCardProbeDone = true;
            state.FrameStuck.MarkChanged(DateTimeOffset.UtcNow);
        }

        // Python 1107–1111：位置不在 0..张数-1 时本次改用第 1 张（不写回状态）。
        var position = state.TargetMaskCardPosition;
        if (position < 0 || position >= maskCards.Length)
        {
            page.Context.LogInfo("未识别到目标主战员的人格面具卡牌，默认启用第一张", "activity");
            position = 0;
        }

        page.Context.LogInfo($"本次启用从左到右第{position + 1}张人格面具卡牌", "activity");

        // 以下每条出口都是本次进入页面的最后一步：Python 下一次调用会重新检测，这里清掉过程状态。
        state.ResetMaskCardFlow();
        var card = maskCards[position];
        var description = FoldMaskText(card.Description);
        page.Context.LogInfo($"卡牌{position + 1}描述: {description}", "activity");

        // Python 1116–1122：子序列命中就点这张卡（名称区域中心）。
        if (ChaosCardRecognition.IsSubsequence(specify, description))
        {
            page.Context.LogInfo($"卡牌{position + 1}描述子序列命中「{specify}」，点击该卡牌", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(card.X, card.Y),
                    $"面具卡牌页面：点击第{position + 1}张人格面具卡牌",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python 1124–1141：左下角刷新区域里读到「n/3」且 n > 0 就刷新。
        var refreshText = string.Concat(
            FindOcrBoxes(page, MaskCardRefreshRegion)
                .Where(line => line.Text.Trim().Length > 0)
                .OrderBy(line => line.Region.X)
                .Select(line => line.Text.Trim()));
        var match = MaskCardRefreshPattern.Match(refreshText);
        if (match.Success)
        {
            var remaining = ParseMaskDigits(match.Groups[1].Value);
            page.Context.LogInfo(
                $"未匹配到指定面具卡牌，刷新区域OCR=「{refreshText}」，剩余刷新次数: {remaining}",
                "activity");
            if (remaining > 0)
            {
                await ClickPointAsync(
                        page,
                        MaskCardRefreshPoint,
                        $"剩余刷新次数{remaining}>0，点击刷新",
                        cancellationToken)
                    .ConfigureAwait(false);
                state.FrameStuck.MarkChanged(DateTimeOffset.UtcNow);
                return true;
            }
        }

        page.Context.LogInfo("无刷新次数或无需刷新，点击跳过", "activity");
        await ClickMaskCardSkipAsync(page, "面具卡牌未命中且无刷新次数，点击跳过", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Python _click_mask_card_skip (utils_chaos.py:1016)：优先点整屏第一个包含「跳过」的文字，
    /// 没有就点右下角跳过图标的固定位置；然后写 _last_change_time。
    /// </summary>
    private static async ValueTask ClickMaskCardSkipAsync(
        ChaosModePage page,
        string message,
        CancellationToken cancellationToken)
    {
        var skipBox = FindTextAnywhere(page, GameText(page, "跳过"));
        if (skipBox is not null)
        {
            await ClickTextAsync(page, skipBox, message, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ClickPointAsync(page, MaskCardSkipPoint, $"{message}（固定位置）", cancellationToken)
                .ConfigureAwait(false);
        }

        page.State.FrameStuck.MarkChanged(DateTimeOffset.UtcNow);
    }

    /// <summary>Python move_relative → mouse_down → sleep(2) → mouse_up：原地按住 2 秒。</summary>
    private static async ValueTask LongPressMaskCardAsync(
        ChaosModePage page,
        RelativePoint point,
        string message,
        CancellationToken cancellationToken)
    {
        var clamped = point.Clamp();
        page.Context.LogInfo(
            $"{message}，长按 ({clamped.X:0.000}, {clamped.Y:0.000}) {MaskCardLongPressDuration.TotalSeconds:0} 秒。",
            "activity");
        await page.Context
            .SwipeRelativeAsync(clamped, clamped, MaskCardLongPressDuration, cancellationToken)
            .ConfigureAwait(false);
        page.State.ForceRecognitionRefresh = true;
        page.State.LastActionFrameSequence = page.FrameSequence;
        page.MarkInputDispatched(message);
    }

    // ════════════════════════ 共用小工具 ════════════════════════

    /// <summary>
    /// Python _get_config_value：读运行配置（没有就用 default_config），文字转简体、去首尾空白。
    /// 配置值不是文字时按 Python <c>isinstance(..., str)</c> 判断当作空。
    /// </summary>
    private static string ReadMaskConfigText(ChaosModePage page, string key, string fallback)
    {
        var raw = page.Context.Config.GetRawValue(key);
        var text = raw switch
        {
            null => fallback,
            string value => value,
            System.Text.Json.JsonElement element
                when element.ValueKind == System.Text.Json.JsonValueKind.String
                => element.GetString() ?? string.Empty,
            _ => string.Empty
        };
        return FoldMaskText(text).Trim();
    }

    /// <summary>Python _normalize_text / _simplify_texts：繁体字形转简体后再比较。</summary>
    private static string FoldMaskText(string text) => ChineseScriptFolding.ToSimplified(text);

    /// <summary>Python int(...)：「\d」也会匹配全角等其他十进制数字，逐位换算；过大时封顶。</summary>
    private static int ParseMaskDigits(string digits)
    {
        long value = 0;
        foreach (var character in digits)
        {
            var digit = (int)char.GetNumericValue(character);
            if (digit < 0)
            {
                continue;
            }

            value = Math.Min(int.MaxValue, (value * 10) + digit);
        }

        return (int)value;
    }

    private static bool HasCenterConfirmationOnPage(ChaosModePage page)
        => page.Observation is { } observation
            ? observation.HasCenterConfirmation
            : FindCenterConfirmation(page) is not null;

    /// <summary>页面信息类日志只在本页内容变化时输出一次（动作日志照常每次输出）。</summary>
    private static bool ShouldLogMaskState(ChaosModePage page, string channel)
        => page.State.ShouldLogState(channel, page.Observation?.StateKey.Value ?? string.Empty);
}
