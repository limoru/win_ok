using System.Text.RegularExpressions;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    private const string RestConsumerId = "rest";

    /// <summary>安全区「德朗商店」标题下方（卡车车身）整块可点，取中心固定坐标。</summary>
    private const double ShopEntryPointX = 0.450;

    private const double ShopEntryPointY = 0.380;

    /// <summary>付费刷新的安全上限（防止剩余次数被误读时无限刷）；真实停止条件是剩余刷新次数 N/M ≤ 0。</summary>
    private const int MaxShopPaidRefreshesSafety = 20;
    private const string CopyMemberConfirmationFeature = "copymemberconfirm";
    private static readonly TimeSpan ShopEntryTransitionTimeout = TimeSpan.FromSeconds(10);
    private static readonly RelativeRegion CopyMemberConfirmationRegion = new(0.145, 0.044, 0.856, 0.214);
    private const string RemoveButtonEnabledFeature = "remove_button_enabled";

    /// <summary>
    /// Shop card-removal pricing steps by 40 per removal inside a run (1st 80, 2nd 120, ...).
    /// OCR misses the number now and then; tracking the run's removal count lets the shop keep
    /// working instead of abandoning every card because one price read failed.
    /// </summary>
    private const int ShopRemovalBaseCost = 80;
    private const int ShopRemovalCostStep = 40;

    /// <summary>
    /// Frames a card-assignment page may go without recognising its members before the handler
    /// gives up. Every "等待下一帧" needs an upper bound, otherwise a single unrecognised
    /// element parks the whole run forever.
    /// </summary>
    private const int AssignmentRecognitionMaxFrames = 8;

    /// <summary>Frames to look for a "获得卡牌" close button before using the fixed hotspot.</summary>
    private const int GetCardCloseFallbackFrames = 3;

    private const string GetCardCloseMissKey = "get-card-close";
    private const string CardSelectionConfirmMissKey = "card-selection-confirm";
    private const string RemoveButtonDisabledFeature = "remove_button_disabled";
    private const double RemoveButtonTemplateThreshold = 0.78;
    private const double RemoveButtonTemplateDecisionMargin = 0.06;
    private const double RemoveButtonTemplateSingleMatchScore = 0.92;
    private static readonly TimeSpan OwnedFooterConfirmationRetryInterval =
        TimeSpan.FromMilliseconds(2500);

    /// <summary>
    /// After the copy-member confirm is sent, nothing may be clicked on this page until the game
    /// has had time to switch. The confirm button sits exactly on top of the next page's 跳过
    /// button, so a second click during the transition silently abandons the copy reward.
    /// </summary>
    private static readonly TimeSpan CopyMemberConfirmCooldown = TimeSpan.FromSeconds(4);

    /// <summary>Give up waiting for the page change after this long (safety net only).</summary>
    private static readonly TimeSpan CopyMemberConfirmPageTimeout = TimeSpan.FromSeconds(12);

    /// <summary>
    /// 复制主战员：头像点击后看不到选中特征时，固定热点确认最多试几次再重点头像（原来 3 次，各 4 秒冷却）。
    /// </summary>
    private const int CopyMemberHotspotConfirmLimit = 1;

    // 临时保底（TODO：干员复制次数逻辑补全后删除）：
    // 2027-01-01 23:13–23:48 实机：目标干员本局已复制满 3 次，游戏不再允许选中；
    // 程序反复点头像/固定热点确认，卡了约 35 分钟。这里先按「最多尝试 3 次头像」兜底：
    // 仍没确认选中就放弃本次复制，改为点其他主战员进入选卡页后立即点「跳过」。
    private const int TemporaryCopyMemberSkipAttemptLimit = 3;

    /// <summary>临时跳过流程的有效期；超时后清除，避免影响之后的正常复制。</summary>
    private static readonly TimeSpan TemporaryCopyMemberSkipTimeout = TimeSpan.FromSeconds(30);
    private static readonly RelativeRegion RemoveButtonStateRegion = new(0.86, 0.88, 1.0, 0.99);
    private static readonly FeatureScaleRange RemoveButtonStateScales = new(0.90, 1.10, 0.05);

    // Python handle_card_reward (utils.py:2352)：卡牌奖励页面。target 卡直接拿；否则按卡牌奖励优先级选，
    // 没命中时等刷新计数、刷新或跳过。C# 另外处理「获得卡牌」弹窗（Python 没有这个分支）。
    // 有意差异（用户 12/28 决定）：Python 2376-2399 的 ⚙「刷初始卡牌」分支（第一个节点之前只认这张卡、
    // 没刷到就退出重开）随该设置一起删除，行为等于 Python 该设置留空时。
    private static async ValueTask<bool> HandleCardRewardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {

        if (await TryConfirmSelectionAsync(page, "确认已选中的奖励", cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        var pageTitle = RegionText(page, new RelativeRegion(0.345, 0.012, 0.642, 0.141));
        var isGetCardPage = pageTitle.Contains("获得卡牌", StringComparison.Ordinal);
        var isRewardPage = GameText(page, "卡牌奖励")
            .Any(text => pageTitle.Contains(text, StringComparison.Ordinal));
        if (!isRewardPage && !isGetCardPage)
        {
            return false;
        }

        page.Context.LogInfo(isGetCardPage ? "检测到获得卡牌页面" : "检测到卡牌奖励页面", "activity");
        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.CardRewardReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var cards = page.Classification.Cards;
        if (cards.Count == 0)
        {
            if (isGetCardPage)
            {
                return await CloseGetCardPageAsync(
                        page,
                        "获得卡牌页面未识别到卡牌，点击关闭",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // Python 2360：返回 True，等下一帧再识别。C# 加上限（有意差异）：连续「识别失败等待轮数」
            // 帧仍识别不到卡，才按原 C# 逻辑去点「跳过」，避免一张识别不出的奖励页卡死整局。
            var cardMiss = page.State.IncrementRecognitionMiss(CardRewardCardsActionKey);
            var waitRounds = GetActionRetryAfterFrames(page);
            if (cardMiss < waitRounds)
            {
                page.Context.LogInfo(
                    $"卡牌奖励页面未识别到卡牌，等待下一轮处理（{cardMiss}/{waitRounds}）。",
                    "warning");
                return true;
            }

            page.Context.LogInfo("卡牌奖励页面连续未识别到卡牌，按跳过处理并记录诊断。", "warning");
            return await SkipCardRewardAsync(page, cancellationToken, "卡牌奖励未识别到卡牌，点击跳过")
                .ConfigureAwait(false);
        }

        page.State.ResetRecognitionMiss(CardRewardCardsActionKey);

        // Python 2364：有 target 标记的卡比优先级更优先，点完不等待。
        var targetClicks = FindTargetCardClickPoints(page);
        if (targetClicks.Count > 0)
        {
            var targetPoint = targetClicks[0];
            page.State.ResetCardRewardRetry();
            page.Context.LogInfo(
                $"卡牌奖励页面: 检测到target卡牌，点击位置({targetPoint.X:0.000}, {targetPoint.Y:0.000})",
                "activity");
            await ClickPointAsync(page, targetPoint, "选择 target 奖励卡牌", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var priority = GetCardRewardPriority(page);

        if (priority.All(string.IsNullOrWhiteSpace) && !isGetCardPage)
        {
            // The reward list is empty: the user's rule is to accept nothing at all, so every
            // reward card is skipped instead of silently taking the first one.
            // 与 Python 的差异：Python 列表为空时仍会先点刷新计数再跳过，结果同样是不拿卡。
            page.State.ResetCardRewardRetry();
            page.Context.LogInfo(
                "奖励页卡牌列表为空，按规则跳过本次奖励卡。",
                "activity");
            return await SkipCardRewardAsync(
                    page,
                    cancellationToken,
                    "奖励页卡牌列表为空，点击跳过")
                .ConfigureAwait(false);
        }

        // Python 2402-2416：逐个优先级名找卡名包含它且编辑距离 ≤ 1 的卡（取最左边的）。
        var choice = ChaosCardFlowLogic.ChooseRewardCard(cards, priority);
        if (choice is { } chosen)
        {
            page.State.ResetCardRewardRetry();
            page.Context.LogInfo(
                $"按优先级选择卡牌: {chosen.Card.Name}（配置: {chosen.Priority}）",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(chosen.Card.X, chosen.Card.Y),
                    $"卡牌奖励页面触发选卡事件，点击「{chosen.Card.Name}」",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (isGetCardPage)
        {
            return await CloseGetCardPageAsync(
                    page,
                    "获得卡牌未命中优先级，点击关闭",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Python 2418-2467（h.handle_card_reward.2）：每张卡下方一个「n/3」刷新计数。最多检查 3 次，
        // 中间等刷新计数都显示出来（Python sleep 1 秒重新 OCR；C# 等下一帧，下一帧整页重新判断）。
        if (page.FrameSequence - page.State.CardRewardRetryFrameSequence > CardRetryMaxGapFrames)
        {
            page.State.ResetCardRewardRetry();
        }

        var refreshBoxes = new List<OcrTextLine>();
        var hasRefreshCounter = false;
        foreach (var line in FindOcrBoxes(page, CardRewardRefreshRegion))
        {
            if (!ChaosCardFlowLogic.TryParseRefreshCounter(line.Text, out var remaining))
            {
                continue;
            }

            hasRefreshCounter = true;
            if (remaining != 0)
            {
                refreshBoxes.Add(line);
            }
        }

        var attempt = page.State.CardRewardRetryAttempt;
        while (true)
        {
            if (refreshBoxes.Count >= 3 || (!hasRefreshCounter && attempt >= 1))
            {
                break;
            }

            if (attempt < 2 && (hasRefreshCounter || cards.Count < 3))
            {
                page.State.CardRewardRetryAttempt = attempt + 1;
                page.State.CardRewardRetryFrameSequence = page.FrameSequence;
                page.Context.LogInfo(
                    $"卡牌奖励页面未命中优先级，刷新计数未全部显示（可点 {refreshBoxes.Count} 个），"
                    + $"等待下一帧重新识别（第{attempt + 1}/2次）。",
                    "activity");
                return true;
            }

            if (attempt >= 2)
            {
                break;
            }

            // Python：这一次不重新 OCR，直接用同一份结果做下一次检查。
            attempt++;
        }

        page.State.ResetCardRewardRetry();
        if (refreshBoxes.Count > 0)
        {
            foreach (var refreshBox in refreshBoxes)
            {
                await ClickTextAsync(
                        page,
                        refreshBox,
                        $"卡牌奖励页面未命中优先级卡牌，点击刷新次数「{refreshBox.Text.Trim()}」刷新卡牌",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }

        page.Context.LogInfo("未命中优先级卡牌，跳过非优先级卡牌", "activity");
        return await SkipCardRewardAsync(page, cancellationToken, "卡牌奖励页面触发跳过事件，点击「跳过」")
            .ConfigureAwait(false);
    }

    private static async ValueTask<bool> CloseGetCardPageAsync(
        ChaosModePage page,
        string message,
        CancellationToken cancellationToken)
    {
        var closeBox = FindTextAnywhere(page, GameText(page, "关闭"));
        if (closeBox is null)
        {
            // Ask for a fresh recognition next frame (the reuse cache may be serving a result
            // captured before the button appeared) and, after a few misses, fall back to the
            // standard top-right close hotspot so the popup cannot hold the run forever.
            var miss = page.State.IncrementRecognitionMiss(GetCardCloseMissKey);
            if (miss < GetCardCloseFallbackFrames)
            {
                page.Context.LogInfo(
                    $"获得卡牌页面未识别到关闭按钮，等待重新识别（{miss}/{GetCardCloseFallbackFrames}）。",
                    "warning");
                return true;
            }

            page.State.ResetRecognitionMiss(GetCardCloseMissKey);
            page.Context.LogInfo(
                $"获得卡牌页面连续{GetCardCloseFallbackFrames}帧未识别到关闭按钮，按“点击屏幕可关闭”的语义点击空白处关闭。",
                "warning");
            // 这类弹窗没有 × 按钮，整屏任意空白处都能关闭；取左侧边距，避免误触卡牌/按钮。
            await ClickPointAsync(
                    page,
                    new RelativePoint(0.055, 0.470),
                    "点击空白处关闭获得卡牌页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        page.State.ResetRecognitionMiss(GetCardCloseMissKey);

        await ClickTextAsync(page, closeBox, message, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async ValueTask<bool> SkipCardRewardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken,
        string message,
        string actionKey = CardRewardSkipActionKey)
    {
        var skipBox = FindOcrBoxes(page, new RelativeRegion(0.620, 0.883, 0.990, 0.983))
            .FirstOrDefault(line => ContainsAny(page, line, "跳过"));
        if (skipBox is not null)
        {
            page.State.ResetRecognitionMiss(actionKey);
            await ClickSkipTextAsync(page, skipBox, message, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        await HandleRecognitionFailureAsync(
                page,
                actionKey,
                "未识别到跳过按钮",
                new RelativePoint(0.745, 0.933),
                cancellationToken)
            .ConfigureAwait(false);
        return false;
    }
    // Python handle_card_assign (utils.py:6327)：普通卡牌分配和商店购买卡牌（h.handle_card_assign 1/2、2/2）。
    private static async ValueTask<bool> HandleCardAssignAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var title = FindBoxAtPoint(page, 0.863, 0.133);
        if (title is null || !ContainsAny(page, title, "请选择要接受卡牌的主战员"))
        {
            return false;
        }

        if (!string.Equals(
                page.State.CardAssignmentPageLoggedKey,
                page.Observation.Fingerprint.Value,
                StringComparison.Ordinal))
        {
            page.State.CardAssignmentPageLoggedKey = page.Observation.Fingerprint.Value;
            page.Context.LogInfo("检测到卡牌分配页面", "activity");
        }

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.CardAssignReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var purchaseTitleBoxes = FindOcrBoxes(page, new RelativeRegion(0.326, 0.057, 0.671, 0.210));
        var isPurchasePage = purchaseTitleBoxes.Any(line => ContainsAny(page, line, "购买卡牌"));
        OcrTextLine? cancelBox = null;
        OcrTextLine? purchaseBox = null;
        OcrTextLine? priceBox = null;
        var currentCredit = 0;
        int? cardPrice = null;
        if (isPurchasePage)
        {
            page.Context.LogInfo("检测到购买卡牌页面", "activity");
            currentCredit = GetCurrentCredit(page);
            var bottomBoxes = FindOcrBoxes(page, new RelativeRegion(0.016, 0.878, 0.995, 0.996));
            cancelBox = bottomBoxes.FirstOrDefault(line => ContainsAny(page, line, "取消"));
            purchaseBox = bottomBoxes.FirstOrDefault(line => ContainsAny(page, line, "购买"));
            priceBox = bottomBoxes.FirstOrDefault(line => Regex.IsMatch(line.Text.Trim(), @"^\d+$"));
            cardPrice = priceBox is null ? null : ParseDiscountedPrice(priceBox.Text);
            page.Context.LogInfo(
                $"购买卡牌页面: 当前信用点={currentCredit}，OCR价格=「{priceBox?.Text ?? string.Empty}」，实际价格={cardPrice?.ToString() ?? "未识别"}");
            if (cancelBox is null || purchaseBox is null)
            {
                if (cancelBox is not null)
                {
                    await ClickTextAsync(page, cancelBox, "购买卡牌页面识别失败，点击取消", cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                }

                return false;
            }

            if (ChaosShopLogic.IsNeutralLimitReached(page.State.NeutralCardCount))
            {
                page.Context.LogInfo("本局中立牌已达到3张上限，取消购买", "activity");
                await ClickTextAsync(page, cancelBox, "取消超出上限的卡牌购买", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        IReadOnlyList<ChaosCardInfo> assignedCards = page.Context.FeatureMatcher is null
            ? Array.Empty<ChaosCardInfo>()
            : ChaosCardRecognition.Recognize(
                page.Frame,
                page.Recognized,
                page.Context.FeatureMatcher,
                new FeatureSearchRegion(0.101, 0.217, 0.291, 0.365));
        var assignedCard = assignedCards.FirstOrDefault();
        var cardName = assignedCard?.Name.Trim() ?? string.Empty;
        var cardDescription = assignedCard?.Description.Trim() ?? string.Empty;
        page.Context.LogInfo($"待分配卡牌: 名称=「{cardName}」，描述=「{cardDescription}」");

        if (page.State.CardAssignmentCardName.Length > 0
            && cardName.Length > 0
            && !string.Equals(page.State.CardAssignmentCardName, cardName, StringComparison.Ordinal))
        {
            page.State.ResetCardAssignmentFlow();
        }

        if (page.State.CardAssignmentCardName.Length == 0 && cardName.Length > 0)
        {
            page.State.CardAssignmentCardName = cardName;
        }

        if (page.State.CardAssignmentMemberClickedFrameSequence > 0)
        {
            var confirmRetryAfterFrames = GetActionRecoveryWaitFrames(page);
            if (page.State.CardAssignmentConfirmClickedFrameSequence > 0
                && page.FrameSequence - page.State.CardAssignmentConfirmClickedFrameSequence < confirmRetryAfterFrames)
            {
                page.Context.LogDebug("卡牌分配确认已下发，等待页面离开当前分配流程。");
                return true;
            }

            var activeConfirm = FindActiveFooterConfirmBox(page);
            if (activeConfirm is null)
            {
                if (page.FrameSequence - page.State.CardAssignmentMemberClickedFrameSequence >= confirmRetryAfterFrames)
                {
                    page.Context.LogInfo("卡牌分配成员已选择，但确认按钮仍未出现；清理选择状态后重新识别。", "warning");
                    page.State.ResetCardAssignmentFlow();
                    return true;
                }

                page.Context.LogDebug("卡牌分配成员已选择，等待确认按钮激活后再点击。");
                return true;
            }

            await ClickFooterConfirmAsync(
                    page,
                    activeConfirm,
                    page.State.CardAssignmentConfirmClickedFrameSequence > 0
                        ? "重新确认接受卡牌的主战员"
                        : "确认接受卡牌的主战员",
                    cancellationToken)
                .ConfigureAwait(false);
            page.State.CardAssignmentConfirmClickedFrameSequence = page.FrameSequence;
            RecordNeutralCard(page);
            return true;
        }

        var bottomBoxesForCard = FindOcrBoxes(page, new RelativeRegion(0.290, 0.878, 0.998, 0.997));
        var refreshBox = bottomBoxesForCard.FirstOrDefault(line => ContainsAny(page, line, "刷新"));
        var skipBox = bottomBoxesForCard.FirstOrDefault(line => ContainsAny(page, line, "跳过"));
        var refreshCount = 0;
        foreach (var line in bottomBoxesForCard)
        {
            var match = Regex.Match(line.Text, @"(\d+)\s*/\s*(\d+)");
            if (match.Success)
            {
                _ = int.TryParse(match.Groups[1].Value, out refreshCount);
                break;
            }
        }

        // Python 6416-6426：奖励优先级 = 卡牌奖励优先级（C#「奖励页卡牌列表」；Python 的「刷初始卡牌」
        // 置顶已随该设置删除），有非空项才会刷新。
        var rewardPriority = GetCardRewardPriority(page);
        var hasRewardPriority = rewardPriority.Any(name => !string.IsNullOrWhiteSpace(name));
        // A card the season flow just picked (its OCR name was recorded there) is a season card
        // even if its name does not start with 记忆. 通用奖励 never comes through that path.
        var seasonCardName = page.State.SnowSelectedMemoryName;
        var cameFromSeasonFlow = seasonCardName.Length > 0
                                 && cardName.Length > 0
                                 && (cardName.Contains(seasonCardName, StringComparison.Ordinal)
                                     || seasonCardName.Contains(cardName, StringComparison.Ordinal));
        var isSeasonMemoryCard = cameFromSeasonFlow
                                 || cardName.StartsWith("记忆：", StringComparison.Ordinal)
                                 || cardName.StartsWith("記憶：", StringComparison.Ordinal)
                                 || cardName.StartsWith("记忆:", StringComparison.Ordinal);
        // Python 6449：卡名含「记忆」时不做白色跳过按钮判断，直接分配（雪季记忆卡没有可读的跳过）。
        var nameHasMemory = GameText(page, "记忆")
            .Any(text => cardName.Contains(text, StringComparison.Ordinal));

        // Rule: a card that is not named in 奖励页卡牌列表 is never accepted, on any page.
        // 通用奖励 with an empty list therefore means "accept nothing".
        // 有意差异：赛季流程刚选的记忆卡（isSeasonMemoryCard）直接分配，不刷新 / 跳过。
        if (!isSeasonMemoryCard
            && ChaosShopLogic.MatchCardPriority(cardName, rewardPriority) is null)
        {
            page.Context.LogInfo($"卡牌「{cardName}」未命中奖励页卡牌列表，不分配");
            if (isPurchasePage && cancelBox is not null)
            {
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                await ClickTextAsync(page, cancelBox, "购买卡牌未命中优先级，点击取消", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            if (hasRewardPriority && refreshBox is not null && refreshCount > 0)
            {
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                await ClickTextAsync(page, refreshBox, "刷新非优先级卡牌", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            if (skipBox is not null)
            {
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                await ClickSkipTextAsync(page, skipBox, "跳过非优先级卡牌", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            if (nameHasMemory)
            {
                // Python 6449：卡名含「记忆」不看白色跳过按钮，落到（2/2）照样分配。
                page.Context.LogInfo($"卡牌「{cardName}」含「记忆」且没有可用的刷新 / 跳过，继续分配", "activity");
            }
            else if (HasWhiteAssignSkipButton(page.Frame))
            {
                // Python 6455：OCR 没读到字、但 (0.64, 0.91)-(0.76, 0.95) 是白色按钮，点固定坐标跳过。
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                page.Context.LogInfo("无可用刷新或刷新次数且检测到白色跳过按钮，点击跳过固定坐标", "activity");
                await ClickPointAsync(
                        page,
                        CardAssignWhiteSkipPoint,
                        "分配页白色跳过按钮",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
            else
            {
                // 有意差异：Python 这里会把列表外的卡分给主战员；C# 保留「列表外的卡不分配」规则。
                // The assignment page always carries a 跳过 button; a miss is an OCR miss, not a
                // missing button. Retry the recognition once, then fall back to its fixed position
                // so the card is refused instead of assigned.
                var skipMisses = page.State.GetRecognitionMissCount(CardAssignmentSkipActionKey);
                if (skipMisses < 1)
                {
                    page.State.IncrementRecognitionMiss(CardAssignmentSkipActionKey);
                    page.Context.LogInfo(
                        "未识别到跳过按钮，下一帧重新识别（不分配列表外的卡）。",
                        "warning");
                    return true;
                }

                page.Context.LogInfo(
                    "仍未识别到跳过按钮，按固定位置点击跳过（分配页必有跳过）。",
                    "warning");
                await ClickPointAsync(
                        page,
                        CardAssignmentSkipPoint,
                        "分配页跳过（固定位置）",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }
        else
        {
            page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
            var matchedPriority = ChaosShopLogic.MatchCardPriority(cardName, rewardPriority);
            page.Context.LogInfo(
                $"卡牌「{cardName}」命中奖励优先级「{matchedPriority}」",
                "activity");
        }

        var memberTags = FindMemberLevelTags(page, new RelativeRegion(0.426, 0.292, 0.473, 0.783));
        if (memberTags.Count == 0)
        {
            if (isPurchasePage && cancelBox is not null)
            {
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                await ClickTextAsync(page, cancelBox, "未找到可分配主战员，点击取消", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            var memberMiss = page.State.IncrementRecognitionMiss("card-assign-member");
            if (memberMiss < AssignmentRecognitionMaxFrames)
            {
                page.Context.LogDebug(
                    $"卡牌分配页暂未识别到成员标记，等待下一帧（{memberMiss}/{AssignmentRecognitionMaxFrames}），不点击确认。");
                return true;
            }

            // Bounded: give up instead of waiting for a frame that may never come.
            page.State.ResetRecognitionMiss("card-assign-member");
            page.Context.LogInfo(
                $"卡牌分配页连续{AssignmentRecognitionMaxFrames}帧未识别到成员标记，放弃本次分配，交给后续路由处理。",
                "warning");
            return false;
        }
        page.State.ResetRecognitionMiss("card-assign-member");

        // Python _find_target_member_index 默认特征 target_member_small（原 C# 用 target_member_tiny，
        // 其模板截取位置 x≈0.66 不在这页的头像区域 (0.484–0.652) 里）。
        var targetMemberIndex = FindTargetMemberIndex(
            page,
            memberTags,
            new RelativeRegion(0.484, 0.169, 0.652, 0.858),
            "target_member_small");
        var availableMembers = new List<(int Index, OcrTextLine Tag)>();
        for (var index = 0; index < memberTags.Count; index++)
        {
            var tag = memberTags[index];
            var centerX = (tag.Region.X + (tag.Region.Width / 2d)) / page.Frame.Width;
            var centerY = (tag.Region.Y + (tag.Region.Height / 2d)) / page.Frame.Height;
            var unavailable = FindBoxAtPoint(page, centerX + 0.0615, centerY - 0.0795);
            if (unavailable is not null && ContainsAny(page, unavailable, "无法获得"))
            {
                continue;
            }

            availableMembers.Add((index, tag));
        }

        if (availableMembers.Count == 0)
        {
            if (isPurchasePage && cancelBox is not null)
            {
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                await ClickTextAsync(page, cancelBox, "所有主战员均无法获得，点击取消", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            if (skipBox is not null)
            {
                page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
                await ClickSkipTextAsync(page, skipBox, "所有主战员均无法获得，点击跳过", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            var availableMiss = page.State.IncrementRecognitionMiss("card-assign-available");
            if (availableMiss < AssignmentRecognitionMaxFrames)
            {
                page.Context.LogDebug(
                    $"卡牌分配页没有可获得的成员，等待下一帧（{availableMiss}/{AssignmentRecognitionMaxFrames}），不点击确认。");
                return true;
            }

            page.State.ResetRecognitionMiss("card-assign-available");
            page.Context.LogInfo(
                $"卡牌分配页连续{AssignmentRecognitionMaxFrames}帧没有可获得的成员，放弃本次分配，交给后续路由处理。",
                "warning");
            return false;
        }
        page.State.ResetRecognitionMiss("card-assign-available");

        var chosen = availableMembers.FirstOrDefault(member => member.Index == targetMemberIndex);
        if (chosen.Tag is null)
        {
            chosen = availableMembers[0];
        }

        if (isPurchasePage && cardPrice is not null && currentCredit <= cardPrice.Value)
        {
            page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
            await ClickTextAsync(page, cancelBox!, "购买卡牌信用点不足，点击取消", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python 6530-6536：分给刷存档主战员时把这张卡记进 member_status.deck（卡名优先用命中的优先级名）。
        // 卡厄思模式一定配置了「刷存档主战员」，所以 Python「没有这个键且选第 1 号」那半句不会成立。
        if (targetMemberIndex is not null && chosen.Index == targetMemberIndex.Value)
        {
            var deckName = ChaosShopLogic.MatchCardPriority(cardName, rewardPriority) ?? cardName;
            page.State.MemberDeckCards[deckName] = cardDescription;
            page.Context.LogInfo($"优先选择刷存档主战员（第{chosen.Index + 1}号）接受卡牌「{deckName}」", "activity");
        }
        else
        {
            page.Context.LogInfo($"优先选择第{chosen.Index + 1}号主战员接受卡牌", "activity");
        }

        var clickY = (chosen.Tag.Region.Y + (chosen.Tag.Region.Height / 2d)) / page.Frame.Height;
        page.State.ResetRecognitionMiss(CardAssignmentSkipActionKey);
        await ClickPointAsync(
                page,
                new RelativePoint(0.756, clickY),
                "选择接受卡牌的主战员",
                cancellationToken)
            .ConfigureAwait(false);
        page.State.CardAssignmentMemberClickedFrameSequence = page.FrameSequence;
        page.State.CardAssignmentConfirmClickedFrameSequence = 0;
        if (isPurchasePage)
        {
            await ClickTextAsync(page, purchaseBox!, "购买卡牌", cancellationToken).ConfigureAwait(false);
            RecordNeutralCard(page);
            page.State.ResetCardAssignmentFlow();
            return true;
        }

        page.Context.LogInfo("已选择接受卡牌的主战员，等待下一帧确认按钮，不在同一帧重复点击。", "activity");
        return true;
    }

    // Python handle_shop (utils.py:5402)：德朗商店。未开启「刷装备刻印」时的顺序：
    // 先花信用点删卡 → 按配置买卡牌或装备 → 免费刷新 → 按「商店付费刷新信用点下限」付费刷新。
    // 开启「刷装备刻印」时：按刻印角标找刻印装备 → 免费/付费刷新 → 最后才删卡（ChaosModeTask.Engraving.cs）。
    private static async ValueTask<bool> HandleShopAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        EnsureShopRestNodeState(page);
        var removeCardBox = FindBoxAtPoint(page, 0.729, 0.261);
        var soldOutBox = FindBoxAtPoint(page, 0.727, 0.286);
        var hasRemoveCard = removeCardBox is not null && ContainsAny(page, removeCardBox, "移除卡牌");
        var soldOut = soldOutBox is not null && ContainsAny(page, soldOutBox, "售");
        // utils.py:5410：认页面（「移除卡牌」或售罄标记）。
        if (!hasRemoveCard && !soldOut)
        {
            return false;
        }

        page.State.CompleteShopEntryTransition();

        // The shop page is static while a leave click is still settling, and OCR reuse keeps
        // re-serving the same recognition. Re-printing the price list on every such frame
        // buried the log in identical blocks, so the item list is logged once per page state
        // (PageStateKey keeps numbers, so a purchase or a refresh logs again).
        var shopStateKey = page.Observation.StateKey.Value;
        var logShopDetails = page.State.ShouldLogState("shop-details", shopStateKey);
        if (logShopDetails)
        {
            page.Context.LogInfo("检测到德朗商店页面", "activity");
        }

        await CaptureDecisionSnapshotAsync(
                page,
                DecisionSnapshotCatalog.ShopReasonId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // utils.py:5412-5416：删卡入口；售罄时清 shop 标记并去掉入口。
        var removalEntry = hasRemoveCard ? removeCardBox : null;
        if (soldOut)
        {
            if (logShopDetails)
            {
                page.Context.LogInfo("德朗商店移除卡牌已售罄", "activity");
            }

            page.State.Shop = false;
            removalEntry = null;
        }

        // utils.py:5417-5423 _shop_removal_block_reason：「刷装备刻印」和「刻印专业模式」都开启时，
        // 「商店删卡信用点下限」≤ 0 或当前信用点没超过它，就把删卡入口置空（跳过「移除卡牌」）。
        var engravingEnabled = IsEquipmentEngravingEnabled(page);
        if (removalEntry is not null)
        {
            var removalBlockReason = ShopRemovalBlockReason(page);
            if (removalBlockReason.Length > 0)
            {
                LogShopDecision(page, logShopDetails, $"德朗商店: {removalBlockReason}，跳过「移除卡牌」");
                removalEntry = null;
            }
        }

        // utils.py:5430 defer_remove_card：「刷装备刻印」开启时删卡推迟到货架和刷新都处理完之后（HandleEngravingShopTailAsync）。
        var deferRemoveCard = removalEntry is not null && engravingEnabled;
        // utils.py:5433：非刻印规则下先花信用点删卡。
        if (removalEntry is not null
            && !deferRemoveCard
            && await TryRemoveShopCardAsync(page, removalEntry, logShopDetails, cancellationToken)
                .ConfigureAwait(false))
        {
            return true;
        }

        // utils.py:5437
        var currentCredit = GetCurrentCredit(page);
        if (logShopDetails)
        {
            page.Context.LogInfo($"德朗商店挑选商品: 当前信用点={currentCredit}");
        }

        // utils.py:5439-5448 engraving_credit_floor：购买页用同一个下限取消，这里提前过滤，避免「点开 → 取消 → 再点开」。
        var engravingCreditFloor = engravingEnabled ? EngravingCreditFloor(page) : 0;
        var routeRegion = new RelativeRegion(0.019, 0.761, 0.979, 0.890);
        var creditIcons = FindFeatures(page, "credit_icon", routeRegion).OrderBy(box => box.X).ToArray();
        var cardTypeFeatures = new List<FeatureBox>();
        foreach (var featureName in new[] { "attack_in_shop", "skill_in_shop", "enhance_in_shop" })
        {
            cardTypeFeatures.AddRange(FindFeatures(
                page,
                featureName,
                new RelativeRegion(0.032, 0.669, 0.968, 0.799)));
        }

        var cardIndexes = ChaosShopLogic.BindCardTypeIndexes(
            creditIcons,
            cardTypeFeatures,
            page.Frame.Width,
            page.Frame.Height);
        var cardPriority = GetCardRewardPriority(page);
        // utils.py:5488 _equipment_priority：已在其他装备位装着独特装备时，本位优先级里的独特装备跳过。
        IReadOnlyList<IReadOnlyList<string>> rawEquipmentPriorities =
        [
            page.Context.Config.GetStringList("装备1号位优先级"),
            page.Context.Config.GetStringList("装备2号位优先级"),
            page.Context.Config.GetStringList("装备3号位优先级")
        ];
        var equipmentCatalog = ChaosEquipmentCatalog.Default;
        var equipmentPriorities = Enumerable.Range(0, 3)
            .Select(slot => ChaosShopLogic.EffectiveEquipmentPriority(
                slot,
                rawEquipmentPriorities,
                page.State.EquipmentNames,
                page.State.EquipmentQualities,
                equipmentCatalog))
            .ToArray();

        // utils.py:5490-5579 r.shop-badges：三个装备位状态（记录的名称、描述、生效优先级）、⚙「装备刻印优先级」、
        // 目标刻印的光/暗类型，以及「刷装备刻印」开启且有信用点图标时的刻印角标检测。
        var engravingKeywords = EngravingKeywords(page);
        IReadOnlyList<(string Name, string Description, IReadOnlyList<string> TargetNames)> slotStates = Enumerable
            .Range(0, 3)
            .Select(slot => (
                slot < page.State.EquipmentNames.Count ? page.State.EquipmentNames[slot] : string.Empty,
                slot < page.State.EquipmentDescriptions.Count ? page.State.EquipmentDescriptions[slot] : string.Empty,
                equipmentPriorities[slot]))
            .ToArray();
        var engravingTypeCandidates = engravingEnabled
            ? ChaosEngravingLogic.EngravingTypesForKeywords(engravingKeywords)
            : new HashSet<string>(StringComparer.Ordinal);
        var badgeDetection = ChaosShopBadgeDetection.Empty;
        if (engravingEnabled && creditIcons.Length > 0)
        {
            badgeDetection = DetectShopEngravingBadges(page, creditIcons);
            LogShopBadgeDetection(page, badgeDetection, engravingTypeCandidates, engravingKeywords, logShopDetails);
        }

        // utils.py:5582-5597：逐个信用点图标读名称和价格。
        var shopItems = new List<(int Index, double IconX, double IconY, string Name, int? Price)>(creditIcons.Length);
        for (var index = 0; index < creditIcons.Length; index++)
        {
            var icon = creditIcons[index];
            var iconX = icon.CenterX(page.Frame.Width);
            var iconY = icon.CenterY(page.Frame.Height);
            var itemName = RegionText(
                page,
                new RelativeRegion(
                    Math.Clamp(iconX - 0.013, 0, 1),
                    Math.Clamp(iconY - 0.247, 0, 1),
                    Math.Clamp(iconX + 0.120, 0, 1),
                    Math.Clamp(iconY - 0.105, 0, 1))).Trim();
            var price = FindShopPrice(page, iconX, iconY, out var priceEvidence);
            if (price is null)
            {
                page.Context.LogDebug(
                    $"德朗商店第{index + 1}个商品价格未识别：锚点=({iconX:0.000},{iconY:0.000})，原文={priceEvidence}。");
            }

            shopItems.Add((index, iconX, iconY, itemName, price));
        }

        // utils.py:5599-5612：货架签名变了（≥ 2 个商品不同或商品数变了）就重置本页记录。
        var shelfSignature = ChaosShopLogic.BuildShelfSignature(
            shopItems.Select(item => (item.Index, item.Name, item.Price)).ToArray());
        if (ChaosShopLogic.IsShelfChanged(page.State.ShopPageSignature, shelfSignature))
        {
            page.State.ResetShopShelf(shelfSignature);
        }

        var inspectedItems = page.State.ShopInspectedItems;
        var clickAttempts = page.State.ShopClickAttempts;
        var unaffordableItems = new List<string>();
        foreach (var (index, iconX, iconY, itemName, price) in shopItems)
        {
            var isCard = cardIndexes.Contains(index);
            var itemType = isCard ? "卡牌" : "装备";
            if (logShopDetails)
            {
                page.Context.LogInfo(
                    $"德朗商店第{index + 1}个商品: 类型={itemType}，名称=「{itemName}」，价格={price?.ToString() ?? "未识别"}");
            }

            // utils.py:5619
            if (itemName.Length == 0 || price is null)
            {
                continue;
            }

            // utils.py:5622-5697：刻印模式（是装备且「刷装备刻印」开启）下的逐件预筛选——信用点低于刻印购买下限、
            // 没有角标（例外：只差目标名的装备位、分数在边界区间）、角标类型确定不符、本货架周期已拒绝，都跳过。
            var engravingMode = !isCard && engravingEnabled;
            if (engravingMode
                && !PassesShopEngravingFilter(
                    page,
                    index,
                    itemName,
                    price.Value,
                    currentCredit,
                    engravingCreditFloor,
                    badgeDetection,
                    engravingTypeCandidates,
                    slotStates,
                    engravingKeywords,
                    logShopDetails))
            {
                continue;
            }

            string? matchedName;
            var itemKey = ChaosRunState.ShopItemKey(index, itemName);
            if (isCard)
            {
                // utils.py:5699 r.neutral-cards：本局中立牌达到 3 张就跳过商店卡牌。
                if (ChaosShopLogic.IsNeutralLimitReached(page.State.NeutralCardCount))
                {
                    if (logShopDetails)
                    {
                        page.Context.LogInfo(
                            $"本局已获得{page.State.NeutralCardCount}张中立牌，达到固定上限{ChaosShopLogic.NeutralCardLimit}张，跳过商店卡牌",
                            "activity");
                    }

                    continue;
                }

                // utils.py:5709
                matchedName = ChaosShopLogic.MatchCardPriority(itemName, cardPriority);
            }
            else
            {
                // utils.py:5716：本页已检查过或已点开 ≥ 2 次的装备不再点。
                if (inspectedItems.Contains(itemKey) || clickAttempts.GetValueOrDefault(itemKey) >= 2)
                {
                    if (logShopDetails)
                    {
                        page.Context.LogInfo($"德朗商店: 装备「{itemName}」本页已检查并跳过，不再重复点击");
                    }

                    continue;
                }

                // utils.py:5719 _shop_unique_block_reason
                var uniqueBlockReason = ChaosShopLogic.ShopUniqueBlockReason(
                    itemName,
                    rawEquipmentPriorities,
                    page.State.EquipmentNames,
                    page.State.EquipmentQualities,
                    equipmentCatalog);
                if (uniqueBlockReason.Length > 0)
                {
                    if (logShopDetails)
                    {
                        page.Context.LogInfo($"德朗商店: 装备「{itemName}」是独特装备，{uniqueBlockReason}，跳过");
                    }

                    continue;
                }

                // utils.py:5725：刻印模式下货架上看不到刻印描述，不按名字过滤，买得起就点开，交给购买页按刻印判定。
                // utils.py:5731：否则依次在 1、2、3 号位优先级里匹配。
                matchedName = null;
                if (engravingMode)
                {
                    matchedName = itemName;
                }
                else
                {
                    foreach (var priority in equipmentPriorities)
                    {
                        var matched = ChaosEquipmentLogic.MatchEquipmentName(itemName, priority);
                        if (matched.Rank is not null)
                        {
                            matchedName = matched.Name;
                            break;
                        }
                    }
                }
            }

            // utils.py:5738
            if (string.IsNullOrEmpty(matchedName))
            {
                if (logShopDetails)
                {
                    page.Context.LogInfo($"德朗商店: {itemType}「{itemName}」未命中配置，跳过");
                }

                continue;
            }

            // utils.py:5741：购买规则要求当前信用点严格大于价格。
            if (price.Value >= currentCredit)
            {
                unaffordableItems.Add(itemName);
                if (logShopDetails)
                {
                    var reason = price.Value > currentCredit
                        ? "余额不足"
                        : "余额等于价格，当前购买规则要求余额大于价格";
                    page.Context.LogInfo(
                        $"德朗商店: {itemType}「{itemName}」命中配置「{matchedName}」，价格={price}，当前信用点={currentCredit}，{reason}，跳过购买");
                }

                continue;
            }

            // utils.py:5751：装备记点开次数和待记录商品（#19 购买装备页据此记为本页已检查）。
            if (!isCard)
            {
                clickAttempts[itemKey] = clickAttempts.GetValueOrDefault(itemKey) + 1;
                page.State.ShopPendingItem = itemKey;
            }

            // utils.py:5767-5774：记下点开的商品有没有刻印角标（没开刷装备刻印时为未知），购买页用它区分
            // 「候选真的没有刻印」与「候选自带非目标刻印」。
            page.State.ShopOpenedHasEngraving = engravingEnabled ? badgeDetection.EngravedIndexes.Contains(index) : null;
            // utils.py:5756：刻印模式的日志写「不按名字过滤，点开看详情」。
            await ClickPointAsync(
                    page,
                    new RelativePoint(iconX, iconY),
                    engravingMode
                        ? $"德朗商店: {itemType}「{itemName}」（刷装备刻印模式，不按名字过滤），价格{price}小于当前信用点{currentCredit}，点击信用点图标查看详情"
                        : $"德朗商店: {itemType}「{itemName}」命中配置「{matchedName}」，价格{price}小于当前信用点{currentCredit}，点击信用点图标",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // utils.py:5779-5802：免费刷新。
        var refreshRegionBoxes = FindOcrBoxes(page, new RelativeRegion(0.012, 0.892, 0.258, 0.979))
            .Where(line => line.Text.Trim().Length > 0)
            .ToArray();
        var freeRefresh = refreshRegionBoxes.FirstOrDefault(line => ContainsAny(page, line, "免费"));
        if (freeRefresh is not null)
        {
            var message = unaffordableItems.Count > 0
                ? $"德朗商店找到配置商品[{string.Join("、", unaffordableItems)}]，但余额未满足购买条件，点击「免费」刷新"
                : "德朗商店没有符合要求的商品，点击「免费」刷新";
            page.State.ResetShopShelfAfterRefresh();
            // 免费刷新会弹一个中心确认框：先登记"下一个动作会出中心确认"，
            // 下一帧就只探测中心区域，不用全图 OCR（省 300~600ms/帧）。
            page.ExpectCenterConfirmationAfterAction("德朗商店免费刷新");
            // 实机 2026-12-29：商店货架有动画，「免费」刷新被拦 5 次、4 次 8 秒内重点成功。
            await ClickTextAsync(page, freeRefresh, message, cancellationToken, animatedPage: true)
                .ConfigureAwait(false);
            // utils.py:5801 _clear_shop_engraving_rejected：货架刷新后清空刻印拒绝记录。
            page.State.ClearShopEngravingRejected();
            return true;
        }

        // utils.py:5804-5893：「刷装备刻印」开启时付费刷新与推迟的删卡按刻印规则（见 HandleEngravingShopTailAsync）。
        if (engravingEnabled)
        {
            return await HandleEngravingShopTailAsync(
                    page,
                    removalEntry,
                    deferRemoveCard,
                    logShopDetails,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // utils.py:5895-5956：未开启刷装备刻印时按通用规则付费刷新。
        if (await TryPaidRefreshShopAsync(page, currentCredit, logShopDetails, cancellationToken)
                .ConfigureAwait(false))
        {
            return true;
        }

        page.State.Shop = false;
        if (logShopDetails)
        {
            page.Context.LogInfo("德朗商店已无可执行操作，本次商店流程结束", "activity");
        }
        else
        {
            page.Context.LogDebug(
                $"商店页状态未变化（{creditIcons.Length} 个商品），跳过重复记录。");
        }

        return false;
    }

    // Python handle_rest (utils.py:4875)：休息或冥想；都不做时看营地里的德朗商店入口。
    // 页首的 special_flash_luosi 分支（utils.py:4877-4888）是独立路由 rest-special-flash（ChaosModeTask.RouteRest.cs）；
    // 页尾的「派遣支援」入口（utils.py:4995-5014）是批次 D 的 camp-dispatch-support 路由。
    // 这里没事可做时返回 false，交给排在后面的路由，等价于 Python 的分支顺序。
    private static async ValueTask<bool> HandleRestAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        EnsureShopRestNodeState(page);

        // 改回 Python：原 C# 在「节点带商店标记」时先点固定坐标进商店、不看 ⚙「进入商店」。Python 只在
        // node_status.shop（⚙「进入商店」开启）为真时、休息/冥想都不做之后才点「德朗商店」（见下方 utils.py:4989）。

        // Python _find_rest_feature (utils.py:4853) + 「免费」区域文字 (utils.py:4890)。
        var restFeature = FindRestFeature(page);
        var freeText = RegionText(page, FreeRestTagRegion);
        var hasFreeRest = ContainsGameText(page, freeText, "免费");
        // 有意差异（C# 既有）：rest 模板没命中时，用休息区域里的「休息」文字兜底定位。
        var restTextBox = FindOcrBoxes(page, RestFeatureRegion)
            .FirstOrDefault(line => ContainsAny(page, line, "休息"));
        var hasRestAction = restFeature is not null || restTextBox is not null;

        var canRest = hasRestAction
                      && hasFreeRest
                      && page.State.FlashOrRest;

        var restPoint = new RelativePoint(0.267, 0.750);
        if (restFeature is not null)
        {
            var center = RelativeCenter(restFeature, page);
            restPoint = new RelativePoint(center.X, center.Y);
        }
        else if (restTextBox is not null)
        {
            restPoint = new RelativePoint(
                (restTextBox.Region.X + (restTextBox.Region.Width / 2d)) / page.Frame.Width,
                (restTextBox.Region.Y + (restTextBox.Region.Height / 2d)) / page.Frame.Height);
        }

        // Python utils.py:4895-4945：冥想图标、离图标最近的纯数字费用、待冥想的卡、信用点与门槛。
        var meditationRegion = RestMeditationRegion;
        var meditateFeature = FindFeatureOne(page, "meditate", meditationRegion);
        var meditationCost = meditateFeature is null
            ? null
            : FindNearestNumericCost(page, meditationRegion, meditateFeature);
        EnsureMeditationState(page);
        var hasPendingMeditation = page.State.MeditationCards.Values.Any(value => value);
        var currentCredit = GetCurrentCredit(page);
        var meditationCreditThreshold = page.Context.GetTaskConfig("多少信用点以上冥想", 300);
        var canMeditate = page.State.FlashOrRest
                          && meditateFeature is not null
                          && meditationCost is not null
                          && hasPendingMeditation
                          && currentCredit > meditationCreditThreshold
                          && currentCredit > meditationCost.Value;

        // Python utils.py:4947-4956：两个都能选时血量 ＜ 50% 选休息，否则（含血量读不到）选冥想。
        var chooseRest = canRest;
        if (canRest && canMeditate)
        {
            var hpPercent = GetCurrentHpPercent(page);
            chooseRest = ChooseRestWhenBothAvailable(hpPercent);
            page.Context.LogInfo(
                $"休息与冥想均可用，当前血量={(hpPercent is int hp ? hp.ToString() : "未识别")}%，选择{(chooseRest ? "休息" : "冥想")}",
                "activity");
        }

        if (chooseRest && ShouldWaitForSnowActivityFlashBeforeRest(page))
        {
            // This frame performs no click, so release the action boundary before claiming it.
            page.ActionArbiter.CancelPageAction(RestConsumerId, page.Observation);
            return true;
        }

        if (restFeature is not null || meditateFeature is not null)
        {
            var snapshotActionLabel = chooseRest
                ? "点击休息"
                : canMeditate
                    ? "点击冥想"
                    : null;
            var snapshotActionX = chooseRest
                ? restPoint.X
                : canMeditate && meditateFeature is not null
                    ? meditateFeature.CenterX(page.Frame.Width)
                    : (double?)null;
            var snapshotActionY = chooseRest
                ? restPoint.Y
                : canMeditate && meditateFeature is not null
                    ? meditateFeature.CenterY(page.Frame.Height)
                    : (double?)null;
            await CaptureDecisionSnapshotAsync(
                    page,
                    DecisionSnapshotCatalog.RestReasonId,
                    snapshotActionLabel,
                    snapshotActionX,
                    snapshotActionY,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (chooseRest)
        {
            if (restFeature is null)
            {
                page.Context.LogInfo("rest特征未命中，使用“休息”文字位置兜底。", "warning");
            }

            page.ExpectCenterConfirmationAfterAction("休息");
            // 批次 W1（实机 2026-12-29 00:12）：休息图标一直在闪（落点差异 40–42），豁免画面变化校验。
            await ClickPointAsync(
                    page,
                    restPoint,
                    "检测到休息界面，点击休息",
                    cancellationToken,
                    animatedPage: true)
                .ConfigureAwait(false);
            page.State.AwaitingRestConfirmation = true;
            page.State.RestConfirmationStartedAt = DateTimeOffset.Now;
            return true;
        }

        if (canMeditate)
        {
            var pendingCards = page.State.MeditationCards
                .Where(pair => pair.Value)
                .Select(pair => pair.Key)
                .ToArray();
            page.Context.LogInfo(
                $"检测到可冥想卡牌[{string.Join(", ", pendingCards)}]，当前信用点={currentCredit}，冥想费用={meditationCost}，点击冥想",
                "activity");
            var center = RelativeCenter(meditateFeature!, page);
            page.State.SnowMeditationTargetCard = pendingCards[0];
            page.State.SnowMeditationTargetFrameSequence = page.FrameSequence;
            page.ExpectCenterConfirmationAfterAction("冥想");
            page.State.AwaitingMeditationConfirmFrameSequence = page.FrameSequence;
            // 实机 2026-12-29 22:34：冥想按钮和休息图标一样会闪（落点差异 73 / 41），同样豁免画面变化校验。
            await ClickPointAsync(
                    page,
                    new RelativePoint(center.X, center.Y),
                    "点击冥想",
                    cancellationToken,
                    animatedPage: true)
                .ConfigureAwait(false);
            page.State.AwaitingRestConfirmation = true;
            page.State.RestConfirmationStartedAt = DateTimeOffset.Now;
            return true;
        }

        // Python utils.py:4984：有 rest 图标、但区域文字没有「免费」→ 只写日志，不点休息。
        if (restFeature is not null && !hasFreeRest
            && page.State.ShouldLogState("rest-not-free", page.Observation?.StateKey.Value ?? string.Empty))
        {
            page.Context.LogInfo("检测到rest特征，但休息区域未找到「免费」，跳过点击休息", "activity");
        }

        // While the shop page is loading, the rest page is still on screen and has nothing left
        // to do. Neither the entrance (already clicked) nor the fallback "离开" may fire: the
        // router used to fall back to 离开, which cancelled the entry — then the shop opened,
        // was left, the rest page returned and the whole cycle repeated.
        if (page.State.IsShopEntryTransitionActive(ShopEntryTransitionTimeout))
        {
            page.Context.LogDebug("已点击德朗商店入口，等待商店页面出现；本帧不交给离开/跳过。");
            return true;
        }

        // Python utils.py:4988-4993：(0.360, 0.138) 处文字含「德朗商店」且 node_status.shop 为真 → 点它进商店。
        var shopBox = FindBoxAtPoint(page, 0.360, 0.138);
        if (shopBox is not null && ContainsAny(page, shopBox, "德朗商店") && page.State.Shop)
        {
            page.State.BeginShopEntryTransition(DateTimeOffset.Now);
            page.Context.LogInfo("检测到德朗商店，且 node_status['shop']=True，进入商店", "activity");
            await ClickTextAsync(page, shopBox, "检测到德朗商店入口，进入商店", cancellationToken)
                .ConfigureAwait(false);
            // 实机 2026-12-29 22:34：点击被点击前校验拦下时并没有进商店，不能留着「等待商店页」状态白等 10 秒。
            // （状态要在点击前置上：点击发出后紧接的过渡帧就要靠它挡住离开 / 派遣支援。）
            if (page.State.LastClickBlocked)
            {
                page.State.CompleteShopEntryTransition();
            }

            return true;
        }

        // Python utils.py:4995-5014 的「派遣支援」入口由批次 D 的 camp-dispatch-support 路由处理（本方法返回 false 后轮到它）。
        page.Context.LogDebug(
            $"休息页当前没有可执行操作：hasRestAction={hasRestAction}，hasFreeRest={hasFreeRest}，canRest={canRest}，flashOrRest={page.State.FlashOrRest}，canMeditate={canMeditate}，shop={page.State.Shop}，latch={page.State.ShopRestNodeStateInitialized}。");
        return false;
    }

    private static void EnsureShopRestNodeState(ChaosModePage page)
    {
        var isShopPage = IsShopPage(page);
        var isRestPage = IsRestOrMeditationPage(page);
        if (!isShopPage && !isRestPage)
        {
            return;
        }

        // A rest page proves the current node still allows resting. This must not be
        // gated by the one-shot latch below: a shop page sets the latch first, and the
        // rest page of the same node would then never enable the rest intent, which
        // made the task fall through to "skip" for the whole node.
        // 有意差异（C# 既有，只用于任务中途接入）：Python 的 flash_or_rest 只在路线选择页置 True。
        // 本节点已经休息/冥想过（Python 置 False，见 RestConsumedThisNode）时不再补回。
        if (isRestPage && !page.State.FlashOrRest && !page.State.RestConsumedThisNode)
        {
            page.State.FlashOrRest = true;
            page.Context.LogDebug(
                $"[rest] 休息页出现，恢复本节点的休息/冥想意图（latch={page.State.ShopRestNodeStateInitialized}）。");
        }

        if (page.State.ShopRestNodeStateInitialized)
        {
            return;
        }

        // A task may attach after the route node was entered. Rebuild only the
        // page-local intent once, so a consumed rest node cannot be reopened by OCR.
        page.State.ShopRestNodeStateInitialized = true;
        page.State.ShopPaidRefreshCount = 0;
        if (!page.State.Shop)
        {
            page.State.Shop = page.Context.GetTaskConfig("进入商店", false);
        }
    }

    private static bool IsRemoveButtonActive(ChaosModePage page, OcrTextLine line)
    {
        var enabled = FindFeatureOne(
            page,
            RemoveButtonEnabledFeature,
            RemoveButtonStateRegion,
            RemoveButtonTemplateThreshold,
            RemoveButtonStateScales);
        var disabled = FindFeatureOne(
            page,
            RemoveButtonDisabledFeature,
            RemoveButtonStateRegion,
            RemoveButtonTemplateThreshold,
            RemoveButtonStateScales);
        var enabledScore = enabled?.Confidence ?? 0;
        var disabledScore = disabled?.Confidence ?? 0;

        if (enabled is not null
            && disabled is not null
            && enabledScore >= disabledScore + RemoveButtonTemplateDecisionMargin)
        {
            page.Context.LogDebug(
                $"移除按钮模板判断：可点击={enabledScore:0.000}，不可点击={disabledScore:0.000}，结果=可点击。");
            return true;
        }

        if (enabled is not null
            && disabled is not null
            && disabledScore >= enabledScore + RemoveButtonTemplateDecisionMargin)
        {
            page.Context.LogDebug(
                $"移除按钮模板判断：可点击={enabledScore:0.000}，不可点击={disabledScore:0.000}，结果=不可点击。");
            return false;
        }

        if (disabled is null && enabledScore >= RemoveButtonTemplateSingleMatchScore)
        {
            page.Context.LogDebug($"移除按钮模板判断：仅命中可点击模板，置信度={enabledScore:0.000}。");
            return true;
        }

        if (enabled is null && disabledScore >= RemoveButtonTemplateSingleMatchScore)
        {
            page.Context.LogDebug($"移除按钮模板判断：仅命中不可点击模板，置信度={disabledScore:0.000}。");
            return false;
        }

        page.Context.LogDebug(
            $"移除按钮模板判断不明确：可点击={enabledScore:0.000}，不可点击={disabledScore:0.000}，回退颜色判断。");
        return IsButtonActive(page.Frame, line);
    }

    // Python handle_remove (utils.py:3925)：通用“移除”按钮，并记录商店删牌来源。
    private static async ValueTask<bool> HandleRemoveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        // utils.py:3928：(0.945, 0.918) 处文字去掉符号后等于「移除」。
        var line = FindBoxAtPoint(page, 0.945, 0.918);
        if (line is null || !MatchesAny(page, line, "移除"))
        {
            return false;
        }

        // utils.py:3929：C# 先用移除按钮的可点/不可点模板判断，不明确时回退到 Python 的颜色判断。
        if (!IsRemoveButtonActive(page, line))
        {
            page.Context.LogInfo("移除按钮未激活（灰色），跳过点击", "activity");
            return false;
        }

        await ClickTextAsync(page, line, "检测到移除操作，点击移除", cancellationToken)
            .ConfigureAwait(false);
        // utils.py:3932-3939：张数 = max(1, 待删张数)；取下商店删卡标记决定是否计入商店删卡数。
        RecordRemovedCards(page, Math.Max(1, page.State.PendingRemovedCardCount));
        return true;
    }

    // Python handle_three_choice_card_remove (utils.py:3947)：三选一卡牌移除页面的低优先级兜底。
    private static async ValueTask<bool> HandleThreeChoiceCardRemoveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        // utils.py:3950-3958：按 OCR 顺序找第一个中心在区域内、文字正好是「移除」的框（原样比较）。
        var removeBox = FindOcrBoxes(page, new RelativeRegion(0.507, 0.889, 0.740, 0.967))
            .FirstOrDefault(line => GameText(page, "移除").Contains(line.Text, StringComparer.Ordinal));
        if (removeBox is null)
        {
            return false;
        }

        if (!IsButtonActive(page.Frame, removeBox))
        {
            page.Context.LogInfo("三选一卡牌移除页面的移除按钮未激活（灰色），跳过点击", "activity");
            return false;
        }

        await ClickTextAsync(page, removeBox, "检测到三选一卡牌移除页面，点击移除", cancellationToken)
            .ConfigureAwait(false);
        // utils.py:3967：固定记 1 张。
        RecordRemovedCards(page, 1);
        return true;
    }
    // Python handle_select_card (utils.py:3725)：统一选卡页面（移除 / 复制 / 闪光 / 灵光），
    // 先把成员列表翻到目标主战员，再按 select_card 逐页选卡（ChaosModeTask.CardFlow.cs）。
    private static async ValueTask<bool> HandleSelectCardAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {

        if (await TryConfirmSelectionAsync(page, "确认已选中的奖励", cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        var prompt = FindBoxAtPoint(page, 0.198, 0.039);
        if (prompt is null || !TryParseCardSelectionPrompt(prompt.Text, out var action, out var count))
        {
            return false;
        }

        // 灵光和闪光共用「闪光卡牌列表」，但按钮文字、闪光优先级排除和冥想重置都按原词「灵光」判断。
        var selectAction = prompt.Text.Contains("灵光", StringComparison.Ordinal)
                           || prompt.Text.Contains("靈光", StringComparison.Ordinal)
            ? "灵光"
            : action;
        var configKey = action switch
        {
            "移除" => "移除卡牌列表",
            "复制" => "复制卡牌列表",
            "闪光" => "闪光卡牌列表",
            _ => string.Empty
        };
        if (configKey.Length == 0)
        {
            return false;
        }

        page.Context.LogInfo($"检测到卡牌{action}选择，需选择{count}张", "activity");
        // Python 3743：右下角选牌操作提示只写日志。
        if (FindBoxAtPoint(page, 0.945, 0.918) is { } actionTip)
        {
            page.Context.LogDebug($"右下角选牌操作提示: 「{actionTip.Text}」");
        }

        // 批次 W1：冥想后的「待冥想卡」窗口在闪光选卡页上不计时；新的选卡页不继承旧页面的“已选中、待确认”。
        if (selectAction is "闪光" or "灵光")
        {
            KeepMeditationTargetWindowOnCardSelectPage(page);
        }

        DropPendingCardSelectionConfirmFromOtherPage(page, prompt.Text);

        // 选卡页是"选中 → 确认"两步：选完卡后必须点底部确认，页面才会推进。
        // 之前只选卡不确认，导致同一张卡被反复点击。
        if (page.State.PendingCardSelectionConfirm)
        {
            // 批次 W1（实机 2026-12-28 23:32）：提交按钮的文字是这一页的动作词（「赋予闪光」「重新闪光」…），
            // 不一定是「确认」；灰色（未激活）时不点。
            var selectionConfirm = FindSelectCardSubmitButton(page, selectAction);
            if (selectionConfirm is not null && !IsButtonActive(page.Frame, selectionConfirm))
            {
                if (WaitOrReturnToSelectionOnGreySubmit(page, action, selectionConfirm))
                {
                    return true;
                }
            }
            else if (selectionConfirm is not null)
            {
                page.State.ClearPendingCardSelectionConfirm();
                page.State.ResetRecognitionMiss(CardSelectionConfirmMissKey);
                page.State.ResetRecognitionMiss(CardSelectionGreyConfirmKey);
                page.Context.LogInfo(
                    $"卡牌{action}已选好，点击「{selectionConfirm.Text.Trim()}」提交选择。",
                    "activity");
                await ClickFooterConfirmAsync(
                        page,
                        selectionConfirm,
                        $"确认卡牌{action}选择",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        if (page.State.PendingCardSelectionConfirm)
        {
            // 确认按钮可能是模板/颜色判断失败（同装备页那次），两帧后按底部固定热点兜底，
            // 否则会一直重选同一张卡。
            var confirmMiss = page.State.IncrementRecognitionMiss(CardSelectionConfirmMissKey);
            if (confirmMiss < 2)
            {
                page.Context.LogInfo(
                    $"卡牌{action}已选中，等待确认按钮（{confirmMiss}/2 帧）。",
                    "activity");
                return true;
            }

            page.State.ResetRecognitionMiss(CardSelectionConfirmMissKey);
            page.State.ClearPendingCardSelectionConfirm();
            page.Context.LogInfo(
                $"卡牌{action}已选中但未识别到确认按钮，按底部确认热点提交。",
                "warning");
            await ClickPointAsync(
                    page,
                    FooterConfirmButtonHotspot,
                    $"确认卡牌{action}选择（固定热点兜底）",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (action == "移除")
        {
            return await HandleRemoveCardSelectionAsync(page, count, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<ChaosCardInfo> cards = page.Context.FeatureMatcher is null
            ? Array.Empty<ChaosCardInfo>()
            : ChaosCardRecognition.RecognizeDeck(
                page.Frame,
                page.Recognized,
                page.Context.FeatureMatcher,
                readMissingName: DeckCardNameReader(page));
        var priority = page.Context.Config.GetStringList(configKey);
        // 单选页面：点过一次就等页面变化，别在下一帧用另一条判定再点一次
        // （冥想页就因此把"剑鸣九霄"换成了"明灭剑 无限"）。只在真的点了卡之后才上锁，
        // 翻页找卡的帧不上锁。
        var latchKey = page.Observation.Fingerprint.Value;
        if (count == 1
            && page.State.SingleSelectLatchKey.Length > 0
            && string.Equals(page.State.SingleSelectLatchKey, latchKey, StringComparison.Ordinal)
            && page.FrameSequence - page.State.SingleSelectLatchFrameSequence <= 8)
        {
            page.Context.LogDebug("本页已选过一张卡，等待页面变化，本帧不再重复选择。");
            return true;
        }

        // 冥想后的闪光页：优先重新闪光「需要冥想的那张卡」，而不是闪光优先级里排第一的卡，
        // 否则会把已经拿到的好闪光（例如「明灭剑 无限」）换掉。
        // 有意差异（批次 W1，实机 2026-12-28 23:32）：冥想后的页面是整副卡组的「赋予闪光」选卡页，待冥想卡
        // 常常不在第一屏。原来“当前画面没有就取消冥想”会白花冥想费用；现在按选卡流程（先滚到目标主战员、
        // 再逐页向下）只找这张卡，到底都没有才由选卡收尾点「跳过 / 取消」并重置冥想状态。
        // 点中之后走同一套单选锁 + 待确认，下一帧不会再点一次（再点会取消选中）。
        if (selectAction is "闪光" or "灵光" && IsMeditationTargetActive(page))
        {
            var meditationTarget = page.State.SnowMeditationTargetCard;
            var visible = cards.Any(card => ChaosShopLogic.MatchesPriorityName(card.Name.Trim(), meditationTarget));
            if (page.State.CardSelectPhase == CardSelectPhase.None)
            {
                page.Context.LogInfo(
                    $"冥想闪光：优先重新闪光待冥想卡「{meditationTarget}」"
                    + (visible ? "（当前画面可见）。" : "（当前画面没有，按选卡流程翻页查找）。"),
                    "activity");
            }

            priority = [meditationTarget];
        }

        // Python select_card：按配置卡名逐页找、到底后点「跳过 / 取消」，都没有才兜底补选。
        var outcome = await RunSelectCardAsync(page, priority, count, selectAction, cancellationToken)
            .ConfigureAwait(false);
        if (outcome.ClickedCards > 0 && count == 1)
        {
            page.State.SingleSelectLatchKey = latchKey;
            page.State.SingleSelectLatchFrameSequence = page.FrameSequence;
        }

        if (outcome.Completed)
        {
            // 冥想/复制/闪光：选中之后还要点确认（批次 W1：记下属于哪个选卡页）
            MarkPendingCardSelectionConfirm(page, prompt.Text);
        }

        if (!outcome.Handled && selectAction is "闪光" or "灵光")
        {
            // Python 3756：select_card 没识别到卡也没有按钮时，闪光 / 灵光找「跳过」点掉。
            var skipBox = FindOcrBoxes(page, CardSkipRegion)
                .FirstOrDefault(line => ContainsAny(page, line, "跳过"));
            if (skipBox is not null)
            {
                await ClickTextAsync(page, skipBox, $"卡牌{selectAction}选择无可用卡牌，点击「跳过」", cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        return outcome.Handled;
    }

    /// <summary>Hard cap on paid shop refreshes per shop visit.</summary>
    private const int MaxShopPaidRefreshes = 2;

    private const string CardRemovalConfirmationWaitActionKey = "card-removal-confirmation-wait";

    private static async ValueTask<bool> HandleRemoveCardSelectionAsync(
        ChaosModePage page,
        int count,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        if (!string.Equals(state.CardSelectionAction, "移除", StringComparison.Ordinal)
            || state.CardSelectionTargetCount != count)
        {
            state.ResetCardSelectionSearch();
            state.CardSelectionAction = "移除";
            state.CardSelectionTargetCount = count;
        }

        if (state.PendingRemovedCardCount >= count)
        {
            var configuredRounds = page.Context.GetTaskConfig(
                ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
                2);
            var waitRounds = Math.Clamp(configuredRounds, 1, 10);

            // Count *frames*, not handler invocations: the same unchanged screen can be handled
            // several times within 100 ms (frames arrive in bursts), which used to burn the
            // whole wait window instantly and then re-select the card — removing a second card
            // from a page that asked for one.
            var framesWaited = state.CardSelectionClickFrameSequence > 0
                ? page.FrameSequence - state.CardSelectionClickFrameSequence
                : waitRounds;
            if (framesWaited < waitRounds)
            {
                page.Context.LogInfo(
                    $"移除选卡已记录{state.PendingRemovedCardCount}张，但移除按钮仍未激活（已等{framesWaited}/{waitRounds}帧），等待下一帧确认。",
                    "activity");
                return true;
            }

            page.Context.LogInfo(
                $"移除选卡等待{framesWaited}帧后按钮仍未激活，清理遗留的待移除计数{state.PendingRemovedCardCount}张并重新选卡。",
                "warning");
            state.ClearPendingRemoval();
            state.CardSelectionClickFrameSequence = 0;
            state.ResetRecognitionMiss(CardRemovalConfirmationWaitActionKey);
            state.ResetCardSelectionSearch();
            state.ResetCardSelectSession();
            state.CardSelectionAction = "移除";
            state.CardSelectionTargetCount = count;
        }
        else
        {
            state.ResetRecognitionMiss(CardRemovalConfirmationWaitActionKey);
        }

        // Python select_card（r.select-card 1/3–3/3）的移除分支按批次 R 用户规则改写（ChaosModeTask.CardRemoval.cs）：
        // 「移除卡牌列表」里还没删够的卡逐页向下 → 商店删卡：「跳过 / 取消」；
        // 事件删卡：刷存档主战员以外主战员的基础卡（最后一页起向上逐页找）→「跳过 / 取消」。不删咒术卡，不兜底任意选。
        var outcome = await RunSelectCardAsync(page, Array.Empty<string>(), count, "移除", cancellationToken)
            .ConfigureAwait(false);
        return outcome.Handled;
    }

    private static OcrTextLine? FindCardSelectionCancelOrSkip(ChaosModePage page)
    {
        var actionRegion = new RelativeRegion(0.495, 0.878, 0.997, 1.001);
        var buttons = FindOcrBoxes(page, actionRegion).ToArray();
        return buttons.FirstOrDefault(line => ContainsAny(page, line, "取消"))
               ?? buttons.FirstOrDefault(line => ContainsAny(page, line, "跳过"));
    }

    /// <summary>
    /// 清空「复制主战员选择」页的进度状态：正常进入复制选卡页、临时跳过完成或超时时调用。
    /// 不触碰 <see cref="ChaosRunState.CopyMemberTemporarySkipPending"/>。
    /// </summary>
    private static void ResetCopyMemberFlowState(ChaosRunState state)
    {
        state.CopyMemberAttemptIndex = 0;
        state.CopyMemberSelectionConfirmed = false;
        state.CopyMemberCandidateClickedAt = default;
        state.CopyMemberConfirmClickedAt = default;
        state.CopyMemberConfirmFingerprint = string.Empty;
        state.CopyMemberHotspotConfirmAttempts = 0;
        state.CopyMemberAttemptCount = 0;
    }

    private static void LogCardSelectionCandidates(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards)
    {
        var candidates = string.Join(
            " | ",
            cards.Select(card => $"「{card.Name}」[{card.Type}]"));
        page.Context.LogDebug($"帧 #{page.FrameSequence} 移除选卡识别候选({cards.Count})：{candidates}");
    }

    // Python handle_copy_card_choice (utils.py:3208)：复制卡牌选择页面。
    private static async ValueTask<bool> HandleCopyCardChoiceAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var prompt = FindBoxAtPoint(page, 0.498, 0.133);
        if (!IsCopyCardChoicePage(page)
            || (prompt is not null && !ContainsAny(page, prompt, "请选择要复制的卡牌")))
        {
            return false;
        }

        page.Context.LogInfo("检测到复制卡牌选择页面", "activity");

        // 临时保底（TODO：干员复制次数逻辑补全后删除）：
        // 目标主战员重试到上限后，复制选卡页只负责点「跳过」，绝不选卡，否则会复制到其他主战员。
        if (page.State.CopyMemberTemporarySkipPending)
        {
            if (DateTimeOffset.UtcNow - page.State.CopyMemberTemporarySkipPendingSince
                > TemporaryCopyMemberSkipTimeout)
            {
                page.State.CopyMemberTemporarySkipPending = false;
                page.State.CopyMemberTemporarySkipPendingSince = default;
                page.Context.LogInfo(
                    "临时跳过流程已超时，清除跳过标记，恢复正常复制卡牌选择。",
                    "warning");
            }
            else
            {
                var temporarySkip = FindCardSelectionCancelOrSkip(page);
                if (temporarySkip is null)
                {
                    page.Context.LogInfo(
                        "临时逻辑：准备跳过本次复制，但当前帧未识别到「跳过」按钮，等待下一帧。",
                        "warning");
                    return true;
                }

                page.Context.LogInfo(
                    "临时逻辑（重试达到上限）：跳过本次复制，不选择任何卡牌。",
                    "warning");
                await ClickSkipTextAsync(
                        page,
                        temporarySkip,
                        "临时跳过本次复制（复制主战员重试达到上限）",
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!page.State.LastClickBlocked)
                {
                    ResetCopyMemberFlowState(page.State);
                    page.State.CopyMemberTemporarySkipPending = false;
                    page.State.CopyMemberTemporarySkipPendingSince = default;
                }

                return true;
            }
        }

        ResetCopyMemberFlowState(page.State);
        page.State.CopyMemberTemporarySkipPending = false;
        page.State.CopyMemberTemporarySkipPendingSince = default;
        var target = FindFeatureOne(
            page,
            "target",
            new RelativeRegion(0.090, 0.179, 0.927, 0.342));
        if (target is not null)
        {
            var targetX = Math.Clamp(target.CenterX(page.Frame.Width) - 0.0975, 0, 1);
            var targetY = Math.Clamp(target.CenterY(page.Frame.Height) + 0.2460, 0, 1);
            page.Context.LogInfo(
                $"复制卡牌选择: 检测到 target 卡牌，点击位置 ({targetX:0.000}, {targetY:0.000})",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(targetX, targetY),
                    "选择复制 target 卡牌",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var cards = page.Classification.Cards;
        var priority = page.Context.Config.GetStringList("复制卡牌列表");
        // When the configured name misses, this line shows what OCR actually read.
        page.Context.LogDebug(
            "复制卡牌候选："
            + string.Join(
                "，",
                cards.Select(card => $"{card.Name}@({card.X:0.000},{card.Y:0.000})")));

        // A click on the name strip can land on a decoration instead of the card. If the page
        // survived the previous click, retry once at the card body before giving up.
        if (page.State.CopyCardFallbackPoint is { } retryPoint
            && page.State.CopyCardClickedAt != default
            && DateTimeOffset.Now - page.State.CopyCardClickedAt < TimeSpan.FromSeconds(3))
        {
            page.State.CopyCardFallbackPoint = null;
            page.State.CopyCardClickedAt = default;
            page.Context.LogInfo(
                "复制卡牌上一次点击后页面未变化，改点卡牌主体重试。",
                "warning");
            await ClickPointAsync(
                    page,
                    retryPoint,
                    "重试选择复制卡牌（卡牌主体）",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // The cards slide/fade in when this page opens. A click computed from a frame that was
        // captured during that animation lands on empty space, and the game then drops the
        // screen without copying anything (observed: page gone, no card highlighted).
        if (!IsCopyCardFrameFresh(page))
        {
            page.Context.LogDebug(
                "复制卡牌选择页面尚未稳定（帧较旧），本帧不点击，等下一帧再选卡。");
            return true;
        }

        var click = ChooseCopyCardClickPoint(cards, priority);
        if (click is not null)
        {
            page.Context.LogInfo(
                $"复制卡牌选择: 按优先级选择「{click.Value.Name}」(匹配「{click.Value.Keyword}」)，"
                + $"名称中心 ({click.Value.Point.X:0.000}, {click.Value.Point.Y:0.000})，"
                + $"主体兜底点 ({click.Value.Body.X:0.000}, {click.Value.Body.Y:0.000})。",
                "activity");
            page.State.CopyCardClickedAt = DateTimeOffset.Now;
            page.State.CopyCardFallbackPoint = click.Value.Body;
            await ClickPointAsync(
                    page,
                    click.Value.Body,
                    $"选择复制卡牌「{click.Value.Name}」",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Python handle_copy_card_choice (utils.py:3796)：没命中（包括「复制卡牌列表」为空）就跳过本次复制奖励。
        // Wait a frame when the skip control is not readable yet instead of clicking blindly (its
        // position overlaps the confirm button of the previous page).
        if (cards.Count > 0)
        {
            var skip = FindCardSelectionCancelOrSkip(page);
            if (skip is null)
            {
                page.Context.LogInfo(
                    $"复制卡牌选择: 候选里没有配置的卡（{DescribeCopyPriority(priority)}），暂未找到跳过按钮，等待下一帧。",
                    "warning");
                return true;
            }

            page.Context.LogInfo(
                $"复制卡牌选择: 候选里没有配置的卡（{DescribeCopyPriority(priority)}），跳过本次复制奖励。",
                "warning");
            page.State.CopyCardClickedAt = default;
            page.State.CopyCardFallbackPoint = null;
            SaveCardMissScreenshot(page, "复制卡牌选择");
            await ClickTextAsync(page, skip, "复制卡牌未命中目标，点击跳过", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }


        page.Context.LogInfo(
            "复制卡牌选择: 未识别到任何卡牌，保持本页等待下一帧，绝不跳过。",
            "warning");
        return true;
    }

    // Python handle_copy_member (utils.py:3240)：按目标主战员头像优先选择复制对象。
    private static async ValueTask<bool> HandleCopyMemberAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var promptBox = FindBoxAtPoint(page, 0.502, 0.932);
        if (promptBox is null || !ContainsAny(page, promptBox, "选择要复制卡牌的主战员"))
        {
            return false;
        }

        page.Context.LogInfo("检测到卡牌复制主战员选择事件，进行相应操作", "activity");
        var clickPositions = PrioritizeTargetMemberClicks(page, out var targetMatched);
        if (page.State.CopyMemberTemporarySkipPending)
        {
            if (DateTimeOffset.UtcNow - page.State.CopyMemberTemporarySkipPendingSince
                > TemporaryCopyMemberSkipTimeout)
            {
                page.State.CopyMemberTemporarySkipPending = false;
                page.State.CopyMemberTemporarySkipPendingSince = default;
                ResetCopyMemberFlowState(page.State);
                page.Context.LogInfo(
                    "临时跳过流程已超时，清除跳过标记，恢复正常复制主战员选择。",
                    "warning");
            }
            else if (targetMatched && clickPositions.Count > 1)
            {
                // 临时保底：不再点目标主战员，改点其他主战员进入选卡页；下一页由
                // HandleCopyCardChoiceAsync 立即点「跳过」，不会复制其他主战员的卡牌。
                clickPositions = clickPositions.Skip(1).ToArray();
                targetMatched = false;
            }
        }

        if (!page.State.CopyMemberTemporarySkipPending
            && targetMatched
            && clickPositions.Count > 1)
        {
            // A verified target must never fall through to another member;
            // the remaining positions belong to the no-target fallback path.
            clickPositions = [clickPositions[0]];
            page.Context.LogDebug("复制主战员已命中保存头像，后续只恢复该目标，不切换到其他候选。");
        }

        var now = page.Observation.CapturedAt == default
            ? DateTimeOffset.UtcNow
            : page.Observation.CapturedAt;
        var activeConfirm = FindActiveFooterConfirmBox(page);
        // The enabled confirm is orange, the disabled one is grey. Locate it by template and
        // check the colour of that exact box: steadier than OCR text detection (the text is
        // missed intermittently) and than probing pixels left of the text box.
        var pageFingerprint = page.Observation.Fingerprint.Value;
        if (page.State.CopyMemberConfirmFingerprint.Length > 0)
        {
            // Time-based only: the picker's background animates, so the full-frame fingerprint
            // differs every frame and a fingerprint check let a second confirm through 3 s
            // later — that second tap landed on the next page and cancelled the copy.
            var elapsed = DateTimeOffset.UtcNow - page.State.CopyMemberConfirmClickedAt;
            if (elapsed < CopyMemberConfirmCooldown)
            {
                page.Context.LogDebug("复制主战员确认已下发，等待页面切换，本帧不再重复点击。");
                return true;
            }

            page.State.CopyMemberConfirmFingerprint = string.Empty;
            if (elapsed > CopyMemberConfirmPageTimeout)
            {
                page.Context.LogInfo(
                    "复制主战员确认后长时间未离开当前页，重置确认等待重新识别。",
                    "warning");
            }
        }

        var templateConfirm = FindCopyMemberConfirmButton(page);
        if (templateConfirm is not null)
        {
            page.State.CopyMemberSelectionConfirmed = true;
            page.State.CopyMemberCandidateClickedAt = default;
            page.State.CopyMemberConfirmClickedAt = DateTimeOffset.UtcNow;
            page.State.CopyMemberConfirmFingerprint = pageFingerprint;
            page.State.CopyMemberHotspotConfirmAttempts = 0;
            page.State.CopyMemberAttemptCount = 0;
            page.Context.LogInfo(
                "复制主战员确认（模板定位的橙色按钮已可用）",
                "activity");
            await ClickPointAsync(
                    page,
                    templateConfirm.Value,
                    "复制主战员确认",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // The `copymemberconfirm` template is intermittent on this screen, and when it misses
        // the flow falls back to re-selecting the avatar forever even though the footer 确认 is
        // already enabled (an enabled 确认 only appears after a member is selected). Accept the
        // active footer button as corroboration so the confirm step is reachable.
        var selectionConfirmed = FindCopyMemberSelectionConfirmation(page);
        var confirmButtonState = FindCopyMemberConfirmButtonState(page);
        if (activeConfirm is not null
            && (confirmButtonState.State == ConfirmButtonState.Disabled
                || (page.State.CopyMemberAttemptIndex == 0 && page.State.CopyMemberCandidateClickedAt == default)))
        {
            // 实机 12-31 12:15：刚从上一页切进来的过渡帧上，OCR + 取色把灰色「确认」判成可用，
            // 没选人就点了确认，又进 4 秒冷却 × 3 次固定热点，白等 19 秒。OCR 判的「确认可用」
            // 只在本页点过头像之后才算数；模板认出是灰色按钮时也不算。
            page.Context.LogDebug(
                confirmButtonState.State == ConfirmButtonState.Disabled
                    ? "底部「确认」按模板是灰色，OCR 判的可用不算数。"
                    : "本页还没点过主战员，OCR 判的「确认可用」不算数，先点主战员。");
            activeConfirm = null;
        }

        if (!selectionConfirmed
            && activeConfirm is null
            && confirmButtonState.State == ConfirmButtonState.Unknown
            && page.State.CopyMemberCandidateClickedAt != default)
        {
            // Fallback only: the normal single-frame check already failed, so a short burst
            // costs ~50-100 ms and rescues the flickering template without slowing down the
            // common path.
            selectionConfirmed = await TryBurstMatchFeatureAsync(
                    page,
                    CopyMemberConfirmationFeature,
                    CopyMemberConfirmationRegion,
                    0.8,
                    cancellationToken)
                .ConfigureAwait(false) is not null;
        }

        if (selectionConfirmed || activeConfirm is not null)
        {
            if (!page.State.CopyMemberSelectionConfirmed)
            {
                page.Context.LogInfo(
                    activeConfirm is not null && !selectionConfirmed
                        ? "复制主战员已选中（按底部确认按钮可用判定）"
                        : "复制主战员选中特征 copymemberconfirm 已确认（单帧或连拍）",
                    "activity");
            }

            page.State.CopyMemberSelectionConfirmed = true;
            page.State.CopyMemberCandidateClickedAt = default;
            page.State.CopyMemberAttemptCount = 0;
        }

        // 确认命令发送后必须先等待它自己的结果，不能被“未看到确认按钮”误判成选人超时。
        if (page.State.CopyMemberConfirmClickedAt != default)
        {
            if (now - page.State.CopyMemberConfirmClickedAt < OwnedFooterConfirmationRetryInterval)
            {
                page.Context.LogDebug("复制主战员确认已下发，等待页面离开当前复制流程。");
                return true;
            }

            if (activeConfirm is not null)
            {
                page.Context.LogInfo(
                    "复制主战员确认后页面长时间未变化，确认按钮仍存在，仅重试确认。",
                    "warning");
                    page.State.CopyMemberConfirmFingerprint = pageFingerprint;
                page.State.CopyMemberConfirmClickedAt = DateTimeOffset.UtcNow;
                await ClickFooterConfirmAsync(
                        page,
                        activeConfirm,
                        "重试复制主战员确认",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            page.Context.LogInfo(
                "复制主战员确认后页面未离开且确认按钮已不可见，释放确认等待；本帧不再重复选择主战员。",
                "warning");
            page.State.CopyMemberConfirmClickedAt = default;
            page.State.CopyMemberCandidateClickedAt = default;
            page.State.CopyMemberSelectionConfirmed = false;
            return false;
        }

        if (activeConfirm is not null)
        {
        page.State.CopyMemberConfirmFingerprint = pageFingerprint;
            page.State.CopyMemberAttemptIndex = Math.Max(1, page.State.CopyMemberAttemptIndex);
            page.State.CopyMemberConfirmClickedAt = DateTimeOffset.UtcNow;
            await ClickFooterConfirmAsync(
                    page,
                    activeConfirm,
                    "复制主战员确认",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (page.State.CopyMemberSelectionConfirmed)
        {
            page.Context.LogDebug("复制主战员选中特征已确认，等待底部确认按钮出现。");
            return true;
        }

        if (page.State.CopyMemberAttemptIndex > 0
            || page.State.CopyMemberCandidateClickedAt != default)
        {
            if (page.State.CopyMemberCandidateClickedAt != default
                && now - page.State.CopyMemberCandidateClickedAt < OwnedFooterConfirmationRetryInterval)
            {
                page.Context.LogDebug("复制主战员候选已点击，等待 copymemberconfirm 特征。");
                return true;
            }

            if (targetMatched)
            {
                // Same avatar, same target: clicking it again toggles the selection OFF
                // (verified in game), so the confirm could never succeed. Press the footer
                // confirm at its stable hotspot instead; it is a no-op while nothing is
                // selected.
                page.Context.LogInfo(
                    "复制主战员候选点击后未检测到 copymemberconfirm，改用固定热点确认（重复点击头像会把已选中的主战员取消）。",
                    "warning");
                page.State.CopyMemberCandidateClickedAt = default;
                page.State.CopyMemberSelectionConfirmed = false;

                // 实机 12-31：没选中时固定热点确认是无效点击，3 次 × 4 秒冷却白等 12 秒。
                // 模板认出确认是灰色 = 确实没选中，直接重点头像；认不出时只试 1 次热点确认。
                if (confirmButtonState.State != ConfirmButtonState.Disabled
                    && page.State.CopyMemberHotspotConfirmAttempts < CopyMemberHotspotConfirmLimit)
                {
                    page.State.CopyMemberConfirmFingerprint = pageFingerprint;
                    page.State.CopyMemberHotspotConfirmAttempts++;
                    page.State.CopyMemberConfirmClickedAt = DateTimeOffset.UtcNow;
                    await ClickPointAsync(
                            page,
                            FooterConfirmButtonHotspot,
                            "复制主战员确认（固定热点）",
                            cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                }

                // The hotspot confirm changed nothing (or the template shows a grey confirm), so
                // the selection really is missing and one more avatar click is justified.
                page.State.CopyMemberHotspotConfirmAttempts = 0;
            }
            else
            {
                page.Context.LogInfo(
                    "复制主战员候选点击后未检测到 copymemberconfirm，结束本次候选等待并按允许的候选范围恢复。",
                    "warning");
                page.State.CopyMemberCandidateClickedAt = default;
                page.State.CopyMemberSelectionConfirmed = false;
            }
        }

        if (clickPositions.Count == 0)
        {
            page.Context.LogInfo("复制主战员页面没有可用候选人位置，本帧不占用消费者。", "warning");
            return false;
        }

        // 临时保底（TODO：干员复制次数逻辑补全后删除）：
        // 这次又要点头像说明上一次尝试已经失败；达到上限时不再点下一次，
        // 转入「跳过本次复制」流程（先选其他主战员，再在选卡页立即跳过）。
        if (!page.State.CopyMemberTemporarySkipPending
            && page.State.CopyMemberAttemptCount >= TemporaryCopyMemberSkipAttemptLimit)
        {
            page.State.CopyMemberTemporarySkipPending = true;
            page.State.CopyMemberTemporarySkipPendingSince = DateTimeOffset.UtcNow;
            ResetCopyMemberFlowState(page.State);
            page.Context.LogInfo(
                $"临时保底（待干员复制次数逻辑补全后删除）：复制主战员已尝试 {TemporaryCopyMemberSkipAttemptLimit} 次仍未确认选中（到达重试上限），准备跳过本次复制。",
                "warning");
            return true;
        }

        var attemptIndex = page.State.CopyMemberAttemptIndex;
        if (attemptIndex < 0 || attemptIndex >= clickPositions.Count)
        {
            attemptIndex = 0;
            page.State.CopyMemberAttemptIndex = 0;
            page.Context.LogInfo(
                targetMatched
                    ? "复制主战员目标候选尚未确认选中，重新恢复同一目标。"
                    : "复制主战员候选顺序已耗尽且页面未变化，从首个候选重新恢复。",
                "warning");
        }

        var position = clickPositions[attemptIndex];
        page.State.CopyMemberAttemptIndex = attemptIndex + 1;
        page.State.CopyMemberCandidateClickedAt = now;
        page.State.CopyMemberSelectionConfirmed = false;
        page.State.CopyMemberHotspotConfirmAttempts = 0;
        page.State.CopyMemberAttemptCount++;
        page.Context.LogInfo($"点击位置 ({position.X:0.000}, {position.Y:0.000})", "activity");
        await ClickPointAsync(
                page,
                position,
                "选择要复制卡牌的主战员",
                cancellationToken)
            .ConfigureAwait(false);
        if (page.State.LastClickBlocked)
        {
            // 实机 12-31 11:56：头像点击被点击前校验拦下（没发出），原来仍记成「已点击」，
            // 之后等 copymemberconfirm、固定热点确认 ×3，白等 16 秒。没发出就不记，下一帧重新点同一个候选。
            page.State.CopyMemberAttemptIndex = attemptIndex;
            page.State.CopyMemberCandidateClickedAt = default;
            page.State.CopyMemberAttemptCount = Math.Max(0, page.State.CopyMemberAttemptCount - 1);
            page.Context.LogDebug("复制主战员头像点击被拦下（未发出），下一帧重新点击同一候选。");
        }

        return true;
    }

    /// <summary>
    /// The copy-card page animates its cards in. A click computed from a frame older than this
    /// can point at where a card was during the animation instead of where it is now.
    /// 批次 W1（实机 2026-12-29 00:13）：原来 500ms 比一帧的处理时间（OCR + 路由 + 分发，帧龄常在 700ms+）还短，
    /// 永远“尚未稳定”；快速模式放宽到 2 秒。
    /// </summary>
    private static readonly TimeSpan CopyCardMaxFrameAge = TimeSpan.FromSeconds(2);

    private static bool IsCopyCardFrameFresh(ChaosModePage page)
    {
        // 批次 W1：稳定模式本来就是点击后等待、再用之后才开始拍的新帧做决策，不再看帧龄
        // （稳定模式每帧约 780ms，500ms 的帧龄判断永远不成立）。
        if (IsStableMode(page.Context))
        {
            return true;
        }

        var capturedAt = page.Observation.CapturedAt;
        return capturedAt == default
               || DateTimeOffset.Now - capturedAt <= CopyCardMaxFrameAge;
    }

    private static string DescribeCopyPriority(IReadOnlyList<string> priority)
        => priority.Count == 0 ? "复制卡牌列表为空" : string.Join("、", priority);

    private static (RelativePoint Point, RelativePoint Body, string Name, string Keyword)?
        ChooseCopyCardClickPoint(
            IReadOnlyList<ChaosCardInfo> cards,
            IReadOnlyList<string> priority)
    {
        foreach (var keyword in priority.Where(name => !string.IsNullOrWhiteSpace(name)))
        {
            foreach (var card in cards)
            {
                if (card.Name.Length == 0
                    || !card.Name.Contains(keyword, StringComparison.Ordinal))
                {
                    continue;
                }

                // The name region sits up-right of the card centre (name offsets -0.015/-0.0635
                // .. 0.145/-0.0175), so the card body is slightly left and well below it.
                var body = new RelativePoint(
                    Math.Clamp(card.X - 0.065, 0, 1),
                    Math.Clamp(card.Y + 0.18, 0, 1));
                return (new RelativePoint(card.X, card.Y), body, card.Name, keyword);
            }
        }

        return null;
    }

    /// <summary>Template of the footer confirm button (orange when enabled, grey when not).</summary>
    private const string CopyMemberConfirmButtonFeature = "confirm_button";

    /// <summary>
    /// The copy flow switches pages the instant the member is confirmed. A confirm click made
    /// from an older frame lands on the next page (its bottom-right 跳过 overlaps the confirm),
    /// which silently abandons the copy reward.
    /// </summary>
    private static readonly TimeSpan CopyMemberConfirmMaxFrameAge = TimeSpan.FromMilliseconds(600);

    private const string CopyMemberConfirmButtonDisabledFeature = "confirm_button_disabled";

    private static readonly RelativeRegion CopyMemberConfirmButtonRegion = new(0.78, 0.86, 0.995, 0.995);

    /// <summary>
    /// Locates the footer confirm by template and returns its centre only when the button is
    /// the enabled (orange) variant. A grey button implies nothing is selected yet.
    /// </summary>
    private enum ConfirmButtonState
    {
        Unknown,
        Enabled,
        Disabled
    }

    private static RelativePoint? FindCopyMemberConfirmButton(ChaosModePage page)
        => FindCopyMemberConfirmButtonState(page) is { State: ConfirmButtonState.Enabled } result
            ? result.Point
            : null;

    /// <summary>
    /// Footer confirm state from the bound templates (orange = enabled, grey = disabled). Shared
    /// by every flow whose confirm sits in the bottom-right corner.
    /// </summary>
    private static (ConfirmButtonState State, RelativePoint? Point) FindFooterConfirmButtonState(
        ChaosModePage page)
        => FindConfirmButtonState(page, "确认按钮");

    private static (ConfirmButtonState State, RelativePoint? Point) FindCopyMemberConfirmButtonState(
        ChaosModePage page)
        => FindConfirmButtonState(page, "确认按钮");

    private static (ConfirmButtonState State, RelativePoint? Point) FindConfirmButtonState(
        ChaosModePage page,
        string label)
    {
        var box = FindFeatureOne(
            page,
            CopyMemberConfirmButtonFeature,
            CopyMemberConfirmButtonRegion,
            0.80);
        if (box is not null && IsOrangeButton(page.Frame, box))
        {
            page.Context.LogDebug(
                $"确认按钮模板命中且为橙色，置信度={box.Confidence:0.0000}");
            return (
                ConfirmButtonState.Enabled,
                new RelativePoint(
                    box.CenterX(page.Frame.Width),
                    box.CenterY(page.Frame.Height)));
        }

        var disabled = FindFeatureOne(
            page,
            CopyMemberConfirmButtonDisabledFeature,
            CopyMemberConfirmButtonRegion,
            0.80);
        if (disabled is not null)
        {
            page.Context.LogDebug(
                $"确认按钮为灰色（未选中主战员），置信度={disabled.Confidence:0.0000}");
            return (ConfirmButtonState.Disabled, null);
        }

        return (ConfirmButtonState.Unknown, null);
    }

    /// <summary>Enabled confirm measures ~(246,147,63); disabled ~(200,200,200).</summary>
    private static bool IsOrangeButton(BgraFrame frame, FeatureBox box)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || box.Width <= 8 || box.Height <= 8)
        {
            return false;
        }

        var insetX = box.Width / 8;
        var insetY = box.Height / 8;
        var left = Math.Clamp(box.X + insetX, 0, frame.Width - 1);
        var top = Math.Clamp(box.Y + insetY, 0, frame.Height - 1);
        var right = Math.Clamp(box.X + box.Width - insetX, left + 1, frame.Width);
        var bottom = Math.Clamp(box.Y + box.Height - insetY, top + 1, frame.Height);

        long red = 0;
        long blue = 0;
        var count = 0;
        for (var y = top; y < bottom; y++)
        {
            var offset = (y * frame.Stride) + (left * 4);
            for (var x = left; x < right; x++)
            {
                blue += frame.Pixels[offset];
                red += frame.Pixels[offset + 2];
                offset += 4;
                count++;
            }
        }

        return count > 0 && ((double)red / count) - ((double)blue / count) > 55;
    }

    private static bool FindCopyMemberSelectionConfirmation(ChaosModePage page)        => FindFeatureOne(
            page,
            CopyMemberConfirmationFeature,
            CopyMemberConfirmationRegion) is not null;

    private static IReadOnlyList<RelativePoint> PrioritizeTargetMemberClicks(
        ChaosModePage page,
        out bool targetMatched)
    {
        var defaults = new[]
        {
            new RelativePoint(0.228, 0.510),
            new RelativePoint(0.504, 0.504),
            new RelativePoint(0.755, 0.508)
        };
        var target = FindFeatureOne(
            page,
            "target_member_large",
            new RelativeRegion(0.173, 0.232, 0.858, 0.508),
            0.35);
        if (target is null)
        {
            targetMatched = false;
            page.Context.LogInfo(
                "刷存档主战员头像匹配跳过：未找到 target_member_large，保持原主战员点击顺序");
            return defaults;
        }

        var targetX = target.CenterX(page.Frame.Width);
        var targetY = target.CenterY(page.Frame.Height);
        var preferred = defaults
            .OrderBy(position =>
                Math.Pow(position.X - targetX, 2)
                + Math.Pow(position.Y - targetY, 2))
            .First();
        targetMatched = true;
        page.Context.LogInfo(
            $"刷存档主战员头像匹配成功，相似度={target.Confidence:0.0000}，优先绑定点击位置（{preferred.X:0.000}, {preferred.Y:0.000}）",
            "activity");
        return [preferred, .. defaults.Where(position => position != preferred)];
    }
    // Python _try_remove_shop_card (utils.py:5366)：德朗商店花信用点移除一张卡牌，真的点了「移除卡牌」返回 true。
    // 不管点没点，最后都把 Shop 清为 false（同一次进店只有第一次尝试可能点删卡）。
    private static async ValueTask<bool> TryRemoveShopCardAsync(
        ChaosModePage page,
        OcrTextLine removeCardBox,
        bool logDetails,
        CancellationToken cancellationToken)
    {
        var currentCredit = GetCurrentCredit(page);
        var shopRemovedCardCount = page.State.ShopRemovedCardCount;
        var costBox = FindBoxAtPoint(page, 0.724, 0.319);
        // utils.py:5378：费用必须整段都是数字（这里先去掉首尾空白）。
        var cost = ChaosShopLogic.ParseAllDigits(costBox?.Text.Trim()) ?? ReadShopRemovalCostFromSmallRegion(page);
        if (logDetails)
        {
            page.Context.LogInfo(
                $"德朗商店删卡: 当前信用点={currentCredit}，0.724,0.319处费用文本='{costBox?.Text ?? "None"}'");
        }

        var clicked = false;
        if (cost is null)
        {
            if (logDetails)
            {
                // 估算值只写进日志，不参与判断（Python 读不到费用就不删卡）。
                var estimate = EstimateShopRemovalCost(shopRemovedCardCount, page.State.LastShopRemovalCost);
                page.Context.LogInfo(
                    $"德朗商店: 移除卡牌费用读取失败（按第{shopRemovedCardCount + 1}次删卡估算约{estimate}信用点，仅供参考），继续挑选其他商品",
                    "warning");
            }
        }
        else
        {
            page.State.LastShopRemovalCost = cost.Value;
            // utils.py:5342 _shop_removal_limit：「刷装备刻印」和「刻印专业模式」都开启时上限改用
            // ⚙「商店删卡次数上限」（默认 2，负数按 0），否则固定 5。
            var removeLimit = ShopRemovalLimit(page);
            // 批次 R（用户规则，Python 没有）：商店只删「移除卡牌列表」里还没删够的卡。列表里的卡本局都删够了
            // （商店、事件、三选一删的都算）就不删、不花信用点。取代原来「商店删卡数不超过列表卡名数」的规则；
            // 上面的商店删卡上限（含刻印专业模式的「商店删卡次数上限」）照样生效，两者取更严格的。
            var remainingQuota = GetRemainingRemovalQuota(page, includePending: false);
            if (shopRemovedCardCount >= removeLimit)
            {
                if (logDetails)
                {
                    page.Context.LogInfo(
                        $"本局已在商店移除{shopRemovedCardCount}张卡牌，达到商店删卡上限{removeLimit}，不再使用信用点移除卡牌",
                        "activity");
                }
            }
            else if (remainingQuota.Count == 0)
            {
                if (logDetails)
                {
                    page.Context.LogInfo(
                        $"「移除卡牌列表」里的卡本局都已删够（合计{ChaosCardRemovalLogic.TotalCount(GetRemovalQuota(page))}次），不再使用信用点移除卡牌",
                        "activity");
                }
            }
            else if (cost.Value <= currentCredit && page.State.Shop)
            {
                await ClickTextAsync(
                        page,
                        removeCardBox,
                        $"德朗商店: 移除卡牌需{cost}信用点，当前{currentCredit}，足够，点击移除",
                        cancellationToken)
                    .ConfigureAwait(false);
                // 点开删卡页还不算删掉：真正的「移除」由 HandleRemoveAsync / HandleThreeChoiceCardRemoveAsync
                // 完成，这里先打标记（Python _mark_pending_shop_removal），那次删除才计入商店删卡数。
                page.State.PendingShopRemoval = true;
                clicked = true;
            }
            else if (logDetails)
            {
                // Python 两种情况都写「不足」（utils.py:5395）；这里按实际原因写日志，行为相同。
                page.Context.LogInfo(
                    cost.Value > currentCredit
                        ? $"德朗商店: 移除卡牌需{cost}信用点，当前{currentCredit}，不足，继续挑选其他商品"
                        : $"德朗商店: 移除卡牌需{cost}信用点，当前{currentCredit}，但本次进店已尝试过删卡，继续挑选其他商品",
                    "activity");
            }
        }

        page.State.Shop = false;
        return clicked;
    }

    /// <summary>
    /// Removal cost guess when the shop price is unreadable, written to the log only (Python does
    /// not remove a card when the price cannot be read). Prefer extrapolating from the last cost
    /// actually read from the game, then fall back to the run's removal count.
    /// </summary>
    internal static int EstimateShopRemovalCost(int shopRemovedCardCount, int lastShopRemovalCost)
        => lastShopRemovalCost > 0
            ? lastShopRemovalCost + ShopRemovalCostStep
            : ShopRemovalBaseCost + (ShopRemovalCostStep * Math.Max(0, shopRemovedCardCount));

    // Python _get_card_reward_priority (utils.py:105)：卡牌奖励优先级（Python「卡牌奖励优先级」=
    // C#「奖励页卡牌列表」）。卡牌奖励、卡牌分配、商店卡牌共用。Python 在「刷初始卡牌」非空时把它置顶，
    // 该设置已删除（用户 12/28），这里只剩列表本身。
    private static IReadOnlyList<string> GetCardRewardPriority(ChaosModePage page)
        => page.Context.Config.GetStringList(ChaosModeConfigSchema.RewardPageCardListKey);

    private static void RecordNeutralCard(ChaosModePage page)
    {
        page.State.NeutralCardCount++;
        page.Context.LogInfo($"本局获得中立牌数量增加1，当前共{page.State.NeutralCardCount}张", "activity");
    }

    private static void EnsureMeditationState(ChaosModePage page)
    {
        if (page.State.MeditationCards.Count > 0)
        {
            return;
        }

        foreach (var name in page.Context.Config.GetStringList("需要冥想的卡牌"))
        {
            var normalized = name.Trim();
            if (normalized.Length > 0)
            {
                page.State.MeditationCards.TryAdd(normalized, false);
            }
        }
    }


    private static int? GetCurrentHpPercent(ChaosModePage page)
    {
        var hpBox = FindBoxAtPoint(page, 0.209, 0.040);
        if (hpBox is null)
        {
            return null;
        }

        var match = Regex.Match(hpBox.Text, @"(\d+)/(\d+)");
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out var currentHp)
            || !int.TryParse(match.Groups[2].Value, out var maxHp)
            || maxHp <= 0)
        {
            return null;
        }

        var percent = (int)(currentHp * 100L / maxHp);
        page.Context.LogInfo($"当前生命值: {currentHp}/{maxHp} = {percent}%");
        return percent;
    }

    // Python handle_rest (utils.py:4900-4916)：区域内（文字中心在区域里）去首尾空白后全是数字的文字，
    // 取文字中心离 anchor 中心像素距离最近的那个。原 C# 把像素坐标和相对坐标混在一起算距离，已改正。
    private static int? FindNearestNumericCost(
        ChaosModePage page,
        RelativeRegion region,
        FeatureBox anchor)
    {
        var anchorX = anchor.X + (anchor.Width / 2d);
        var anchorY = anchor.Y + (anchor.Height / 2d);
        return FindOcrBoxes(page, region)
            .Select(line => (Line: line, Text: line.Text.Trim()))
            .Where(item => IsAsciiDigits(item.Text) && int.TryParse(item.Text, out _))
            .Select(item => new
            {
                Cost = int.Parse(item.Text, System.Globalization.CultureInfo.InvariantCulture),
                Distance = Math.Pow(item.Line.Region.X + (item.Line.Region.Width / 2d) - anchorX, 2)
                           + Math.Pow(item.Line.Region.Y + (item.Line.Region.Height / 2d) - anchorY, 2)
            })
            .OrderBy(item => item.Distance)
            .Select(item => (int?)item.Cost)
            .FirstOrDefault();
    }

    private static bool TryParseCardSelectionPrompt(string text, out string action, out int count)
    {
        var match = Regex.Match(
            text,
            @"(?:请选择|請選擇)\s*(\d*)\s*(?:张|張)?.*?(移除|复制|複製|闪光|閃光|灵光|靈光).*?卡牌");
        if (!match.Success)
        {
            action = string.Empty;
            count = 1;
            return false;
        }

        count = int.TryParse(match.Groups[1].Value, out var parsedCount) && parsedCount > 0
            ? parsedCount
            : 1;
        action = match.Groups[2].Value switch
        {
            "複製" => "复制",
            "閃光" or "靈光" => "闪光",
            var value => value
        };
        return true;
    }
}
