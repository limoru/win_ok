using Automation.Core.Configuration;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 批次 F2：卡牌奖励、选卡、闪光效果、卡牌分配的共用规则。
/// Python 在一次调用里 sleep、重新 OCR、滚动多页；C# 每帧只用一张整屏截图，
/// 循环变量放在 <see cref="ChaosRunState"/>（ChaosRunState.Cards.cs），下一帧继续。
/// </summary>
public sealed partial class ChaosModeTask
{
    [ChaosGameText]
    private static readonly GameTextEntry[] CardFlowGameTexts =
    [
        new("卡牌奖励", ["卡牌奖励", "卡牌獎勵"]),
        new("记忆", ["记忆", "記憶"]),
        new("灵光", ["灵光", "靈光"])
    ];

    private const string TargetMemberInSelectCardFeature = "target_member_in_select_card";
    private const string CardRewardCardsActionKey = "card-reward-cards";
    private const int MaxCardSelectScrolls = 20;

    /// <summary>选卡会话两次推进之间允许隔的帧数（滚动后的动作门会压掉几帧）。</summary>
    private const int CardSelectSessionMaxGapFrames = 30;

    /// <summary>卡牌奖励 / 闪光效果的跨帧重试，隔太久就当成新页面。</summary>
    private const int CardRetryMaxGapFrames = 10;

    private static readonly RelativeRegion TargetCardRegion = new(0.090, 0.179, 0.927, 0.342);
    private static readonly RelativeRegion CardRewardRefreshRegion = new(0.105, 0.764, 0.903, 0.851);
    private static readonly RelativeRegion CardSkipRegion = new(0.620, 0.883, 0.990, 0.983);
    private static readonly RelativeRegion CardScrollbarRegion = new(0.976, 0.119, 0.988, 0.858);
    private static readonly RelativePoint CardScrollbarBottomPoint = new(0.982, 0.846);
    private static readonly RelativePoint CardScrollbarTopPoint = new(0.982, 0.128);
    private static readonly RelativeRegion SelectCardMemberColumnRegion = new(0.079, 0.092, 0.209, 0.675);
    private static readonly RelativeRegion SelectCardActionButtonRegion = new(0.495, 0.878, 0.997, 1.001);
    private static readonly RelativeRegion SelectCardFinishButtonRegion = new(0.424, 0.882, 1.000, 0.999);
    private static readonly RelativePoint SelectCardDownScrollPoint = new(0.251, 0.735);
    private static readonly RelativePoint SelectCardUpScrollPoint = new(0.252, 0.179);
    private static readonly RelativeRegion CardAssignWhiteSkipRegion = new(0.64, 0.91, 0.76, 0.95);
    private static readonly RelativePoint CardAssignWhiteSkipPoint = new(0.703, 0.931);

    /// <summary>
    /// 卡牌列表一次滑动的距离。有意差异（批次 W1，用户需求 2026-12-28）：Python 默认 0.25（_scroll_card_page
    /// distance=0.25）一次只推进一两张卡，改成 0.5（从 y 0.735 拖到 0.235）。
    /// </summary>
    private const double CardScrollSwipeDistance = 0.5;

    /// <summary>
    /// 卡牌列表一次滚动的滚轮格数（向下为负、向上为正）。有意差异（批次 W1，用户实测 2026-12-28）：Python 是 3 格，
    /// 一次只推进约 1.5 张卡，一屏约 5~6 张；9 格约推进 4~5 张，不会跳过卡。最多滚动次数仍是 <see cref="MaxCardSelectScrolls"/>。
    /// </summary>
    private const int CardScrollWheelNotches = 9;

    /// <summary>
    /// TargetScroll（找目标主战员）一次滚动的滚轮格数。有意差异（批次 W5，用户 2026-12-29「先滚动6格，3格的实机演示，
    /// 太低了」）：Python 是 3 格，改成 6 格。没有跟卡牌列表一起用 9 格：头像模板只在成员列 (0.092–0.675) 里找，
    /// 9 格约推进一屏，头像可能一步跳过这个范围。
    /// </summary>
    private const int TargetMemberScrollWheelNotches = 6;

    /// <summary>
    /// TargetScroll 的安卓拖动距离，随滚轮格数按比例放大：原来 3 格对应成员列高度的 1/4
    /// （(0.675 − 0.092) / 4 = 0.14575），6 格对应 1/2 = 0.2915（从 y 0.735 拖到 0.4435）。
    /// </summary>
    private static readonly double TargetMemberScrollSwipeDistance =
        (SelectCardMemberColumnRegion.Bottom - SelectCardMemberColumnRegion.Top) / 4 * (TargetMemberScrollWheelNotches / 3.0);

    /// <summary>
    /// 滚动后画面基本没变的判定（整屏 64×36 灰度签名的平均差）。实机 2026-12-28/29：无效滚动 0.0–0.8，
    /// 有效滚动 25–55，取 2.0。
    /// </summary>
    private const double CardScrollNoEffectMaeThreshold = 2.0;

    /// <summary>TargetScroll 连续几次滚动都没生效就停止，按当前画面继续选卡。</summary>
    private const int CardScrollNoEffectLimit = 2;

    /// <summary>
    /// Python find_target_card (utils.py:474)：在 (0.090, 0.179)-(0.927, 0.342) 找「target」，
    /// 点击点 = 中心 x − 0.0975、y + 0.2460；框按从上到下、从左到右排列。
    /// </summary>
    private static IReadOnlyList<RelativePoint> FindTargetCardClickPoints(ChaosModePage page)
        => FindFeatures(page, "target", TargetCardRegion)
            .OrderBy(box => box.Y)
            .ThenBy(box => box.X)
            .Select(box => new RelativePoint(
                Math.Clamp(box.CenterX(page.Frame.Width) - 0.0975, 0, 1),
                Math.Clamp(box.CenterY(page.Frame.Height) + 0.2460, 0, 1)))
            .ToArray();

    /// <summary>Python region_white_ratio：B、G、R 最小值 ≥ 240 且最大值 − 最小值 ≤ 15 算白色。</summary>
    private static double RegionWhiteRatio(BgraFrame frame, RelativeRegion region)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length == 0)
        {
            return 1.0;
        }

        var (left, top, right, bottom) = ToPixelBox(frame, region);
        if (right <= left || bottom <= top)
        {
            return 1.0;
        }

        var white = 0;
        for (var y = top; y < bottom; y++)
        {
            var offset = (y * frame.Stride) + (left * 4);
            for (var x = left; x < right; x++)
            {
                if (IsScrollbarWhite(frame.Pixels[offset], frame.Pixels[offset + 1], frame.Pixels[offset + 2]))
                {
                    white++;
                }

                offset += 4;
            }
        }

        return (double)white / ((right - left) * (bottom - top));
    }

    /// <summary>Python _point_is_white：滚动条白色点（判断到顶 / 到底）。</summary>
    private static bool PointIsWhite(ChaosModePage page, RelativePoint point, string label)
    {
        var frame = page.Frame;
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length == 0)
        {
            return false;
        }

        var x = Math.Clamp((int)Math.Round(point.X * frame.Width), 0, frame.Width - 1);
        var y = Math.Clamp((int)Math.Round(point.Y * frame.Height), 0, frame.Height - 1);
        var offset = (y * frame.Stride) + (x * 4);
        var blue = frame.Pixels[offset];
        var green = frame.Pixels[offset + 1];
        var red = frame.Pixels[offset + 2];
        var isWhite = IsScrollbarWhite(blue, green, red);
        page.Context.LogDebug(
            $"{label}: 点({point.X:0.000}, {point.Y:0.000})颜色=B{blue}/G{green}/R{red}，是否白色={isWhite}");
        return isWhite;
    }

    private static bool IsScrollbarWhite(byte blue, byte green, byte red)
    {
        var min = Math.Min(blue, Math.Min(green, red));
        var max = Math.Max(blue, Math.Max(green, red));
        return min >= 240 && max - min <= 15;
    }

    /// <summary>Python box_of_screen 取整：左上取 int（向下取整），右下限制在画面内。</summary>
    private static (int Left, int Top, int Right, int Bottom) ToPixelBox(BgraFrame frame, RelativeRegion region)
    {
        var left = Math.Clamp((int)(region.Left * frame.Width), 0, frame.Width);
        var top = Math.Clamp((int)(region.Top * frame.Height), 0, frame.Height);
        var right = Math.Clamp((int)(region.Right * frame.Width), 0, frame.Width);
        var bottom = Math.Clamp((int)(region.Bottom * frame.Height), 0, frame.Height);
        return (left, top, right, bottom);
    }

    /// <summary>
    /// Python handle_card_assign (utils.py:6449-6455)：截图 (0.64, 0.91)-(0.76, 0.95) 这块
    /// B、G、R 三通道平均值 ＞ 180 = OCR 没读到字的白色「跳过」按钮。
    /// </summary>
    private static bool HasWhiteAssignSkipButton(BgraFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length == 0)
        {
            return false;
        }

        var (left, top, right, bottom) = ToPixelBox(frame, CardAssignWhiteSkipRegion);
        if (right <= left || bottom <= top)
        {
            return false;
        }

        long sum = 0;
        for (var y = top; y < bottom; y++)
        {
            var offset = (y * frame.Stride) + (left * 4);
            for (var x = left; x < right; x++)
            {
                sum += frame.Pixels[offset] + frame.Pixels[offset + 1] + frame.Pixels[offset + 2];
                offset += 4;
            }
        }

        var mean = (double)sum / ((right - left) * (bottom - top) * 3);
        return mean > 180;
    }

    /// <summary>
    /// Python _scroll_card_page (utils.py:1460)：鼠标在 (x, y) 滚动 amount 格；安卓（ADB）改为滑动，
    /// 向下时终点 y = max(0.05, y − 距离)，向上时 = min(0.95, y + 距离)。
    /// 滚动后下一帧必须重新识别（稳定模式本来就每帧整屏识别）。
    /// </summary>
    private static async ValueTask ScrollCardPageAsync(
        ChaosModePage page,
        RelativePoint point,
        int amount,
        double swipeDistance,
        string label,
        CancellationToken cancellationToken)
    {
        var direction = amount < 0 ? "向下" : "向上";
        if (page.Context.UiProfile != UiProfile.WindowsPc)
        {
            var toY = amount < 0
                ? Math.Max(0.05, point.Y - swipeDistance)
                : Math.Min(0.95, point.Y + swipeDistance);
            page.Context.LogInfo(
                $"{label}: 从({point.X:0.000}, {point.Y:0.000})滑动到({point.X:0.000}, {toY:0.000})，{direction}浏览卡牌",
                "activity");
            await page.Context
                .SwipeRelativeAsync(point, new RelativePoint(point.X, toY), TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            page.Context.LogInfo(
                $"{label}: 在({point.X:0.000}, {point.Y:0.000}){direction}滚动，滚轮={amount}。",
                "activity");
            await page.Context
                .ScrollRelativeAsync(point, amount, cancellationToken)
                .ConfigureAwait(false);
        }

        page.State.ForceRecognitionRefresh = true;
        page.State.CardSelectionScrollFrameSequence = page.FrameSequence;
        // select-card 路由的动作键带这个版本号：每次输入后换一个阶段，下一帧才不会被动作门压住。
        page.State.CardSelectionInputVersion++;
        page.MarkInputDispatched(label);
    }

    /// <summary>
    /// Python handle_view_original 冥想状态 (utils.py:6076-6086)：页面上属于冥想配置的卡，
    /// 没选中优先级卡且没有 target 时记为待冥想（True），否则无需冥想（False）。
    /// </summary>
    private static void UpdateMeditationStateFromFlashPage(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards,
        ChaosCardInfo? chosenCard,
        bool hasTarget)
    {
        EnsureMeditationState(page);
        var matched = ChaosCardFlowLogic.MatchingMeditationCardNames(page.State.MeditationCards.Keys.ToArray(), cards);
        if (matched.Count == 0)
        {
            return;
        }

        var pending = chosenCard is null && !hasTarget;
        foreach (var configuredName in matched)
        {
            page.State.MeditationCards[configuredName] = pending;
            page.Context.LogInfo(
                $"冥想卡牌「{configuredName}」状态更新为{(pending ? "待冥想" : "无需冥想")}",
                "activity");
        }
    }


    /// <summary>本帧这一遍选卡：本帧点过的卡（还没有金边）和「点击被拦下」标记。</summary>
    private sealed class SelectCardPass
    {
        public HashSet<ChaosCardInfo> Clicked { get; } = [];

        public bool Blocked { get; set; }
    }

    /// <summary>选卡会话本帧的结果。</summary>
    private readonly record struct CardSelectOutcome(bool Handled, int ClickedCards, bool Completed);

    /// <summary>
    /// Python select_card (utils.py:1479) + _scroll_to_target_member_for_card_removal (utils.py:3671)。
    /// 每帧推进一步：要滚动时滚一次并返回，下一帧用新截图继续；同一帧里能点的卡一次点完（同 Python）。
    /// <paramref name="action"/> 是标题里的原词（移除 / 复制 / 闪光 / 灵光），按钮文字和闪光规则都看它。
    /// </summary>
    private static async ValueTask<CardSelectOutcome> RunSelectCardAsync(
        ChaosModePage page,
        IReadOnlyList<string> cardNames,
        int count,
        string action,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        var label = $"select_card-{action}";
        if (state.CardSelectPhase == CardSelectPhase.None
            || !string.Equals(state.CardSelectAction, action, StringComparison.Ordinal)
            || state.CardSelectCount != count
            || page.FrameSequence - state.CardSelectFrameSequence > CardSelectSessionMaxGapFrames)
        {
            state.ResetCardSelectSession();
            state.CardSelectAction = action;
            state.CardSelectCount = count;
            state.CardSelectPhase = CardSelectPhase.TargetScroll;
            state.CardSelectFrameSequence = page.FrameSequence;
        }

        if (state.CardSelectPhase == CardSelectPhase.Done)
        {
            // Python 每帧重新开始 select_card，靠金边把已选张数同步回来，所以不会重复点。
            // C# 记住本次已选够：等待后续路由点「移除 / 复制 / 闪光」或确认；
            // 等太久页面还在就重新开始（金边会同步已选中的卡）。
            if (page.FrameSequence - state.CardSelectFrameSequence < GetActionRecoveryWaitFrames(page))
            {
                page.Context.LogDebug($"{label}: 本次已选够 {state.CardSelectSelected}/{count} 张，等待页面推进。");
                return new CardSelectOutcome(true, 0, false);
            }

            page.Context.LogInfo($"{label}: 已选够但页面长时间未推进，重新开始选卡。", "warning");
            state.ResetCardSelectSession();
            state.CardSelectAction = action;
            state.CardSelectCount = count;
            state.CardSelectPhase = CardSelectPhase.TargetScroll;
        }

        state.CardSelectFrameSequence = page.FrameSequence;
        var isRemove = string.Equals(action, "移除", StringComparison.Ordinal);
        var isFlash = action is "闪光" or "灵光";
        var flashPriority = isFlash
            ? page.Context.Config.GetStringList("闪光优先级")
            : Array.Empty<string>();
        // 批次 R（用户规则）：移除时商店删卡页只删「移除卡牌列表」里还没删够的卡；
        // 事件删卡页先删列表卡，没有再删刷存档主战员以外主战员的基础卡。咒术卡都不删，也不兜底任意选。
        var removalFromShop = isRemove && state.PendingShopRemoval;
        var pass = new SelectCardPass();
        var clickedCount = 0;

        if (state.CardSelectPhase == CardSelectPhase.TargetScroll)
        {
            // 有意差异（批次 R）：移除时不再先把成员列表翻到目标主战员（Python 为「刷空档」先删他的卡）。
            // 刷存档主战员的基础卡现在不能删；先翻到他那一排还会让向下找列表卡时漏掉排在他上面的主战员。
            if (!isRemove && await ScrollToTargetMemberAsync(page, cancellationToken).ConfigureAwait(false))
            {
                return new CardSelectOutcome(true, 0, false);
            }

            state.CardSelectPhase = CardSelectPhase.Begin;
        }

        IReadOnlyList<ChaosCardInfo> cards = RefreshSelectCards(page, label, flashPriority);
        if (state.CardSelectPhase == CardSelectPhase.Begin)
        {
            if (cards.Count == 0)
            {
                if (FindSelectActionButton(page, action) is null)
                {
                    page.Context.LogInfo($"{label}: 未识别到任何卡牌或操作按钮，终止选卡", "activity");
                    state.ResetCardSelectSession();
                    return new CardSelectOutcome(false, 0, false);
                }

                page.Context.LogInfo($"{label}: 首次识别卡牌漏识别，但仍存在「{action}」按钮，继续执行选卡流程", "activity");
            }

            // Python sync_visible_selected：上一帧可能已经点过，按金边同步已选张数。
            if (state.CardSelectSelected == 0)
            {
                state.CardSelectSelected = Math.Min(count, cards.Count(card => card.Selected));
            }

            var whiteRatio = RegionWhiteRatio(page.Frame, CardScrollbarRegion);
            state.CardSelectSinglePage = whiteRatio < 0.01;
            page.Context.LogDebug(
                $"{label}: 滚动条区域白色像素占比={whiteRatio:P2}，是否仅一页卡牌={state.CardSelectSinglePage}");
            state.CardSelectPhase = CardSelectPhase.Down;
        }
        else if (cards.Count == 0)
        {
            if (FindSelectActionButton(page, action) is null)
            {
                page.Context.LogInfo(
                    $"{label}: {(state.CardSelectPhase == CardSelectPhase.Up ? "向上" : "向下")}滚动后未识别到卡牌或操作按钮，终止选卡",
                    "activity");
                state.ResetCardSelectSession();
                return new CardSelectOutcome(false, 0, false);
            }

            page.Context.LogInfo(
                $"{label}: {(state.CardSelectPhase == CardSelectPhase.Up ? "向上" : "向下")}滚动后卡牌漏识别，但仍存在「{action}」按钮，继续滚动",
                "activity");
        }

        if (state.CardSelectPhase == CardSelectPhase.Down)
        {
            // 批次 R：Python 的「刷空档同排卡优先」(click_target_member_row_cards) 随「刷空档」删除。
            clickedCount += isRemove
                ? await ClickRemovalListCardsAsync(page, cards, pass, label, cancellationToken).ConfigureAwait(false)
                : await ClickPriorityCardsAsync(page, cards, cardNames, pass, isRemove, label, cancellationToken)
                    .ConfigureAwait(false);
            if (pass.Blocked)
            {
                return new CardSelectOutcome(true, clickedCount, false);
            }

            if (state.CardSelectSelected >= count)
            {
                return CompleteSelectCard(page, label, clickedCount);
            }

            var reachedEnd = false;
            if (state.CardSelectSinglePage)
            {
                page.Context.LogDebug($"{label}: 当前仅一页卡牌，不执行向下滚动");
                reachedEnd = true;
            }
            else if (PointIsWhite(page, CardScrollbarBottomPoint, label))
            {
                page.Context.LogInfo($"{label}: 检测到已到达卡牌底部", "activity");
                reachedEnd = true;
            }
            else if (state.CardSelectDownScrolls >= MaxCardSelectScrolls)
            {
                page.Context.LogInfo($"{label}: 向下滚动已达到{MaxCardSelectScrolls}次限制", "activity");
                reachedEnd = true;
            }

            if (!reachedEnd)
            {
                state.CardSelectDownScrolls++;
                await ScrollCardPageAsync(page, SelectCardDownScrollPoint, -CardScrollWheelNotches, CardScrollSwipeDistance, label, cancellationToken)
                    .ConfigureAwait(false);
                return new CardSelectOutcome(true, clickedCount, false);
            }

            // r.select-card（2/3）：已经到最后一页，手上是最后一页的卡。
            // 批次 R：Python 在这里先删咒术卡、再按「优先移除基础牌」删基础牌；按用户规则改为
            // 商店删卡直接点「跳过 / 取消」，事件删卡只删刷存档主战员以外主战员的基础卡（咒术卡不删）。
            if (isRemove && !removalFromShop && state.CardSelectSelected < count)
            {
                clickedCount += await ClickEventRemovalBaseCardsAsync(
                        page,
                        cards,
                        pass,
                        label,
                        $"{label}: 事件删卡，底部页面移除非刷存档主战员的基础卡，点击",
                        cancellationToken)
                    .ConfigureAwait(false);
                if (pass.Blocked)
                {
                    return new CardSelectOutcome(true, clickedCount, false);
                }

                if (state.CardSelectSelected >= count)
                {
                    return CompleteSelectCard(page, label, clickedCount);
                }

                state.CardSelectPhase = CardSelectPhase.Up;
                state.CardSelectUpScrolls = 0;
                return await StepSelectCardUpAsync(page, action, count, label, pass, clickedCount, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await FinishSelectCardAsync(page, action, count, label, flashPriority, pass, clickedCount, cancellationToken)
                .ConfigureAwait(false);
        }

        // Up（只有事件删卡会进来）：向上逐页找刷存档主战员以外主战员的基础卡。
        clickedCount += await ClickEventRemovalBaseCardsAsync(
                page,
                cards,
                pass,
                label,
                $"{label}: 事件删卡，向上翻页找到非刷存档主战员的基础卡，点击",
                cancellationToken)
            .ConfigureAwait(false);
        if (pass.Blocked)
        {
            return new CardSelectOutcome(true, clickedCount, false);
        }

        if (state.CardSelectSelected >= count)
        {
            return CompleteSelectCard(page, label, clickedCount);
        }

        return await StepSelectCardUpAsync(page, action, count, label, pass, clickedCount, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>向上翻页一步：到顶 / 只有一页 / 翻满 20 次就去点「跳过 / 取消」或兜底。</summary>
    private static async ValueTask<CardSelectOutcome> StepSelectCardUpAsync(
        ChaosModePage page,
        string action,
        int count,
        string label,
        SelectCardPass pass,
        int clickedCount,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        var reachedTop = state.CardSelectSinglePage;
        if (!reachedTop && PointIsWhite(page, CardScrollbarTopPoint, label))
        {
            page.Context.LogInfo($"{label}: 检测到已到达卡牌顶部", "activity");
            reachedTop = true;
        }
        else if (!reachedTop && state.CardSelectUpScrolls >= MaxCardSelectScrolls)
        {
            page.Context.LogInfo($"{label}: 向上滚动已达到{MaxCardSelectScrolls}次限制", "activity");
            reachedTop = true;
        }

        if (!reachedTop)
        {
            state.CardSelectUpScrolls++;
            await ScrollCardPageAsync(page, SelectCardUpScrollPoint, CardScrollWheelNotches, CardScrollSwipeDistance, label, cancellationToken)
                .ConfigureAwait(false);
            return new CardSelectOutcome(true, clickedCount, false);
        }

        var flashPriority = action is "闪光" or "灵光"
            ? page.Context.Config.GetStringList("闪光优先级")
            : Array.Empty<string>();
        return await FinishSelectCardAsync(page, action, count, label, flashPriority, pass, clickedCount, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// r.select-card（2/3）末尾：依次找「跳过」「取消」点掉（已点选的卡一并放弃）；
    /// 都没有就从下往上随便补选（移除除外，批次 R）。Python 这里重新整屏 OCR，C# 用本帧的识别结果。
    /// </summary>
    private static async ValueTask<CardSelectOutcome> FinishSelectCardAsync(
        ChaosModePage page,
        string action,
        int count,
        string label,
        IReadOnlyList<string> flashPriority,
        SelectCardPass pass,
        int clickedCount,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        var buttons = FindOcrBoxes(page, SelectCardFinishButtonRegion);
        foreach (var buttonName in new[] { "跳过", "取消" })
        {
            var button = buttons.FirstOrDefault(line => ContainsAny(page, line, buttonName));
            if (button is null)
            {
                continue;
            }

            SaveCardMissScreenshot(page, label);
            await ClickTextAsync(page, button, $"{label}: 未找到足够卡牌，点击「{buttonName}」", cancellationToken)
                .ConfigureAwait(false);
            state.CardSelectionInputVersion++;
            if (string.Equals(action, "移除", StringComparison.Ordinal))
            {
                // 这次删卡放弃了：点中的卡名不记账；商店删卡标记一并清掉，免得下次事件删卡被记成商店删卡。
                state.EventRemovalNoExitStrikes = 0;
                state.ClearPendingRemoval();
                state.PendingShopRemoval = false;
            }
            else if (action is "灵光" or "闪光")
            {
                // 批次 W1：冥想后的选卡页翻到底也没有待冥想卡，这次冥想结束，别让下一个选卡页继续认它。
                state.SnowMeditationTargetCard = string.Empty;
                foreach (var configuredName in state.MeditationCards.Keys.ToArray())
                {
                    if (state.MeditationCards[configuredName])
                    {
                        state.MeditationCards[configuredName] = false;
                        page.Context.LogInfo(
                            $"{label}: 未找到可{action}卡牌而取消，重置冥想卡牌「{configuredName}」为无需冥想",
                            "activity");
                    }
                }
            }

            state.ResetCardSelectSession();
            return new CardSelectOutcome(true, clickedCount, false);
        }

        if (string.Equals(action, "移除", StringComparison.Ordinal))
        {
            // 用户规则：商店删卡页只删列表卡，不兜底（商店页总有「取消」）。
            // 事件删卡页第一次翻完都没有可删的卡、也没有「跳过 / 取消」时先等一轮（可能是按钮这一帧没认出来）；
            // 选卡会话重新开始后仍是这样，就删一张刷存档主战员以外主战员的卡，避免一直卡在这一页。
            if (!state.PendingShopRemoval && state.EventRemovalNoExitStrikes >= 1)
            {
                var allowed = ResolveRemovableBaseCardFilter(page, label, "卡牌");
                if (allowed is not null)
                {
                    var anyCards = RefreshSelectCards(page, $"{label}-兜底", flashPriority);
                    var anyClicked = await ClickCardsAsync(
                            page,
                            ChaosCardFlowLogic.OrderBottomToTop(anyCards),
                            allowed,
                            pass,
                            isRemove: true,
                            $"{label}: 事件删卡没有可删的卡也没有「跳过 / 取消」，兜底删除刷存档主战员以外主战员的卡牌，点击",
                            cancellationToken)
                        .ConfigureAwait(false);
                    clickedCount += anyClicked;
                    if (anyClicked > 0)
                    {
                        state.EventRemovalNoExitStrikes = 0;
                        state.CardSelectPhase = CardSelectPhase.Done;
                        return new CardSelectOutcome(true, clickedCount, state.CardSelectSelected >= count);
                    }
                }
            }

            state.EventRemovalNoExitStrikes++;
            page.Context.LogInfo(
                state.PendingShopRemoval
                    ? $"{label}: 商店删卡未找到列表里的卡，也没有「跳过 / 取消」按钮；不删列表外的卡牌，等待页面变化"
                    : $"{label}: 未找到足够可删的卡牌，也没有「跳过 / 取消」按钮；等待页面变化，下一轮仍是这样就删一张刷存档主战员以外主战员的卡牌",
                "warning");
            state.CardSelectPhase = CardSelectPhase.Done;
            return new CardSelectOutcome(true, clickedCount, false);
        }

        // 同一帧里刚点过的卡还没有金边，靠 pass.Clicked 记住，不会再点一次（再点会取消选中）。
        var fallbackCards = RefreshSelectCards(page, $"{label}-兜底", flashPriority);
        clickedCount += await ClickCardsAsync(
                page,
                ChaosCardFlowLogic.OrderBottomToTop(fallbackCards),
                _ => true,
                pass,
                isRemove: false,
                $"{label}: 兜底补选卡牌，点击",
                cancellationToken)
            .ConfigureAwait(false);
        var completed = state.CardSelectSelected >= count;
        state.CardSelectPhase = CardSelectPhase.Done;
        return new CardSelectOutcome(true, clickedCount, completed);
    }

    private static CardSelectOutcome CompleteSelectCard(ChaosModePage page, string label, int clickedCount)
    {
        page.State.EventRemovalNoExitStrikes = 0;
        page.Context.LogInfo(
            $"{label}: 已选中{page.State.CardSelectSelected}/{page.State.CardSelectCount}张卡牌",
            "activity");
        page.State.CardSelectPhase = CardSelectPhase.Done;
        return new CardSelectOutcome(true, clickedCount, true);
    }

    /// <summary>
    /// Python _scroll_to_target_member_for_card_removal：已保存目标主战员头像时，把成员列表往下翻到
    /// 目标主战员那一排。返回 true 表示本帧滚动了一次（下一帧继续找）。
    /// </summary>
    private static async ValueTask<bool> ScrollToTargetMemberAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        const string label = "移除卡牌目标主战员查找";
        var state = page.State;
        // Python task.feature_exists：C# 的运行时头像模板在保存目标主战员后才注册。
        if (!state.SaveTargetMember)
        {
            page.Context.LogDebug($"{label}: 尚未保存{TargetMemberInSelectCardFeature}特征，跳过查找");
            return false;
        }

        var target = FindFeatureOne(page, TargetMemberInSelectCardFeature, SelectCardMemberColumnRegion, 0.5);
        if (target is not null)
        {
            page.Context.LogDebug($"{label}: 找到目标主战员，相似度={target.Confidence:0.0000}");
            return false;
        }

        if (RegionWhiteRatio(page.Frame, CardScrollbarRegion) < 0.01)
        {
            page.Context.LogDebug($"{label}: 当前仅一页，未找到目标主战员");
            return false;
        }

        if (PointIsWhite(page, CardScrollbarBottomPoint, label))
        {
            page.Context.LogInfo($"{label}: 已到达底部，未找到目标主战员", "activity");
            return false;
        }

        if (state.CardSelectTargetScrolls >= MaxCardSelectScrolls)
        {
            page.Context.LogInfo($"{label}: 向下滚动已达到{MaxCardSelectScrolls}次限制", "activity");
            return false;
        }

        // 批次 W1（实机 2026-12-29 00:00 / 00:05）：滚了画面却没动（mae≈0），连续两次就停，不再空转。
        var signature = FrameSignature.Compute(page.Frame);
        if (state.CardSelectTargetScrollSignature is { } beforeScroll)
        {
            var change = signature.MeanAbsoluteDifference(beforeScroll);
            if (!double.IsNaN(change) && change < CardScrollNoEffectMaeThreshold)
            {
                state.CardSelectTargetIneffectiveScrolls++;
                page.Context.LogDebug(
                    $"{label}: 上一次滚动后画面差异={change:0.0}（< {CardScrollNoEffectMaeThreshold:0.0}），"
                    + $"连续 {state.CardSelectTargetIneffectiveScrolls} 次滚动无效。");
                if (state.CardSelectTargetIneffectiveScrolls >= CardScrollNoEffectLimit)
                {
                    page.Context.LogInfo(
                        $"{label}: 连续 {state.CardSelectTargetIneffectiveScrolls} 次滚动后画面基本没变（画面差异={change:0.0}），"
                        + "滚动无效，按当前画面继续选卡。",
                        "warning");
                    return false;
                }
            }
            else
            {
                state.CardSelectTargetIneffectiveScrolls = 0;
            }
        }

        state.CardSelectTargetScrolls++;
        state.CardSelectTargetScrollSignature = signature;
        // 有意差异（批次 W1，实机 2026-12-29）：Python 在成员列中心 (0.144, 0.384) 滚；改用卡牌列表已知有效的
        // 滚动点（安卓拖动起点同理），成员列和卡牌在同一个滚动列表里，滚哪里都会带着头像一起动。
        await ScrollCardPageAsync(
                page,
                SelectCardDownScrollPoint,
                -TargetMemberScrollWheelNotches,
                TargetMemberScrollSwipeDistance,
                label,
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Python select_card refresh_cards：识别卡组区域的卡（金边记为已选中），闪光 / 灵光时去掉
    /// 已命中闪光优先级的卡，并把它的冥想状态改成无需冥想（r.select-card 3/3 ①）。
    /// </summary>
    private static IReadOnlyList<ChaosCardInfo> RefreshSelectCards(
        ChaosModePage page,
        string label,
        IReadOnlyList<string> flashPriority)
    {
        IReadOnlyList<ChaosCardInfo> cards = page.Context.FeatureMatcher is null
            ? Array.Empty<ChaosCardInfo>()
            : ChaosCardRecognition.RecognizeDeck(
                page.Frame,
                page.Recognized,
                page.Context.FeatureMatcher,
                readMissingName: DeckCardNameReader(page));
        LogCardSelectionCandidates(page, cards);
        if (flashPriority.Count == 0)
        {
            return cards;
        }

        var filtered = new List<ChaosCardInfo>(cards.Count);
        foreach (var card in cards)
        {
            var keyword = ChaosCardFlowLogic.MatchFlashPriorityKeyword(card, flashPriority);
            if (keyword is null)
            {
                filtered.Add(card);
                continue;
            }

            page.Context.LogInfo(
                $"{label}: 卡牌「{card.Name}」的名称和描述命中闪光优先级「{keyword}」，排除该卡牌",
                "activity");
            EnsureMeditationState(page);
            foreach (var configuredName in ChaosCardFlowLogic.MatchingMeditationCardNames(
                         page.State.MeditationCards.Keys.ToArray(),
                         [card]))
            {
                if (page.State.MeditationCards[configuredName])
                {
                    page.State.MeditationCards[configuredName] = false;
                    page.Context.LogInfo(
                        $"{label}: 冥想卡牌「{configuredName}」已符合闪光优先级，状态更新为无需冥想",
                        "activity");
                }
            }
        }

        return filtered;
    }

    /// <summary>Python select_card find_action_button：底部 (0.495, 0.878)-(0.997, 1.001) 有本次用途的按钮。</summary>
    private static OcrTextLine? FindSelectActionButton(ChaosModePage page, string action)
        => action.Length == 0
            ? null
            : FindOcrBoxes(page, SelectCardActionButtonRegion)
                .FirstOrDefault(line => ContainsAny(page, line, action));

    private static bool IsBaseCard(ChaosModePage page, ChaosCardInfo card)
        => GameText(page, "基础").Any(text => card.Type.Contains(text, StringComparison.Ordinal));

    /// <summary>
    /// Python select_card click_priority_cards：按配置卡名顺序点本页命中的卡，同一个配置名可以连续命中多张。
    /// 名称匹配沿用 C# 的整词规则 <see cref="ChaosShopLogic.MatchesPriorityName"/>（有意差异：
    /// Python 用「互相包含」，OCR 只读出一个字时会误删列表外的卡）。
    /// </summary>
    private static async ValueTask<int> ClickPriorityCardsAsync(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards,
        IReadOnlyList<string> cardNames,
        SelectCardPass pass,
        bool isRemove,
        string label,
        CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var configured in cardNames)
        {
            if (page.State.CardSelectSelected >= page.State.CardSelectCount)
            {
                break;
            }

            var target = configured?.Trim() ?? string.Empty;
            if (target.Length == 0)
            {
                continue;
            }

            total += await ClickCardsAsync(
                    page,
                    cards,
                    card => ChaosShopLogic.MatchesPriorityName(card.Name.Trim(), target),
                    pass,
                    isRemove,
                    $"{label}: 命中优先级「{target}」，点击目标卡牌",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return total;
    }

    /// <summary>
    /// Python select_card click_cards：按给定顺序点满足条件、还没选中（金边或本次点过）的卡，选够就停。
    /// 用途是移除时每点一张待删张数 + 1（#28 点「移除」时按它记删卡数），并记下卡名和它算在
    /// 「移除卡牌列表」哪个卡名下（<paramref name="removalListName"/>，批次 R）。
    /// <paramref name="maxClicks"/> 限制这次最多点几张（列表卡名剩余次数）。
    /// </summary>
    private static async ValueTask<int> ClickCardsAsync(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards,
        Func<ChaosCardInfo, bool> predicate,
        SelectCardPass pass,
        bool isRemove,
        string reason,
        CancellationToken cancellationToken,
        string? removalListName = null,
        int maxClicks = int.MaxValue)
    {
        var state = page.State;
        var total = 0;
        foreach (var card in cards)
        {
            if (state.CardSelectSelected >= state.CardSelectCount || total >= maxClicks)
            {
                break;
            }

            if (card.Selected || pass.Clicked.Contains(card) || !predicate(card))
            {
                continue;
            }

            await ClickPointAsync(
                    page,
                    new RelativePoint(card.X, card.Y),
                    $"{reason}「{card.Name}」",
                    cancellationToken)
                .ConfigureAwait(false);
            if (page.State.LastClickBlocked)
            {
                // 画面已变化、点击被拦下：这张不算选中，本帧不再继续（下一帧重新识别）。
                pass.Blocked = true;
                break;
            }

            pass.Clicked.Add(card);
            state.CardSelectionInputVersion++;
            state.CardSelectSelected++;
            total++;
            if (isRemove)
            {
                state.PendingRemovedCardCount++;
                state.PendingRemovedCards.Add(new PendingRemovedCard(card.Name, removalListName ?? string.Empty));
                state.CardSelectionClickFrameSequence = page.FrameSequence;
            }
        }

        return total;
    }
}
