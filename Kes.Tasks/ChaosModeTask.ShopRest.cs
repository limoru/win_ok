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

    /// <summary>刷新按钮（免费/付费共用同一块）的固定坐标。</summary>
    private const double ShopRefreshPointX = 0.159;

    private const double ShopRefreshPointY = 0.932;

    /// <summary>付费刷新的安全上限（防止刷不动的页面无限刷）；真实停止条件是"刷新后商品没变"。</summary>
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
    private static readonly RelativeRegion RemoveButtonStateRegion = new(0.86, 0.88, 1.0, 0.99);
    private static readonly FeatureScaleRange RemoveButtonStateScales = new(0.90, 1.10, 0.05);

    // Python handle_card_reward (utils.py:2193)：卡牌奖励页面按优先级选牌，未命中时刷新或跳过。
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
        if (!pageTitle.Contains("卡牌奖励", StringComparison.Ordinal) && !isGetCardPage)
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

            page.Context.LogInfo("卡牌奖励页面未识别到卡牌，等待重新识别并记录诊断。", "warning");
            return await SkipCardRewardAsync(page, cancellationToken, "卡牌奖励未识别到卡牌，点击跳过")
                .ConfigureAwait(false);
        }
        var priority = GetCardRewardPriority(page);
        if (priority.All(string.IsNullOrWhiteSpace) && !isGetCardPage)
        {
            // The reward list is empty: the user's rule is to accept nothing at all, so every
            // reward card is skipped instead of silently taking the first one.
            page.Context.LogInfo(
                "奖励页卡牌列表为空，按规则跳过本次奖励卡。",
                "activity");
            return await SkipCardRewardAsync(
                    page,
                    cancellationToken,
                    "奖励页卡牌列表为空，点击跳过")
                .ConfigureAwait(false);
        }
        ChaosCardInfo? chosenCard = null;
        string? matchedPriority = null;
        foreach (var card in cards)
        {
            matchedPriority = ChaosShopLogic.MatchCardPriority(card.Name, priority);
            if (matchedPriority is null)
            {
                continue;
            }

            chosenCard = card;
            break;
        }

        if (chosenCard is not null)
        {
            page.Context.LogInfo(
                $"卡牌奖励页面命中优先级「{matchedPriority}」，选择「{chosenCard.Name}」",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(chosenCard.X, chosenCard.Y),
                    "选择卡牌奖励",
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

        var refreshBoxes = FindOcrBoxes(page, new RelativeRegion(0.105, 0.764, 0.903, 0.851))
            .Where(line =>
            {
                var match = Regex.Match(line.Text.Trim(), @"^(\d)\s*/\s*3$");
                return match.Success && int.TryParse(match.Groups[1].Value, out var remaining) && remaining > 0;
            })
            .ToArray();
        if (refreshBoxes.Length > 0)
        {
            foreach (var refreshBox in refreshBoxes)
            {
                await ClickTextAsync(page, refreshBox, "卡牌奖励未命中优先级，点击刷新", cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }

        return await SkipCardRewardAsync(page, cancellationToken, "卡牌奖励未命中优先级，点击跳过")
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
    // Python handle_card_assign (utils.py:5500)：普通卡牌分配和商店购买卡牌。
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

        // Rule: a card that is not named in 奖励页卡牌列表 is never accepted, on any page.
        // 通用奖励 with an empty list therefore means "accept nothing".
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

        var targetMemberIndex = FindTargetMemberIndex(
            page,
            memberTags,
            new RelativeRegion(0.484, 0.169, 0.652, 0.858),
            "target_member_tiny");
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

    // Python handle_shop (utils.py:4853)：普通德朗商店购买、免费刷新和删牌入口。
    private static async ValueTask<bool> HandleShopAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        EnsureShopRestNodeState(page);
        var removeCardBox = FindBoxAtPoint(page, 0.729, 0.261);
        var soldOutBox = FindBoxAtPoint(page, 0.727, 0.286);
        var hasRemoveCard = removeCardBox is not null && ContainsAny(page, removeCardBox, "移除卡牌");
        var soldOut = soldOutBox is not null && ContainsAny(page, soldOutBox, "售");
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
        if (soldOut)
        {
            if (logShopDetails)
            {
                page.Context.LogInfo("德朗商店移除卡牌已售罄", "activity");
            }

            page.State.Shop = false;
            hasRemoveCard = false;
        }

        var currentCredit = GetCurrentCredit(page);
        if (logShopDetails)
        {
            page.Context.LogInfo($"德朗商店挑选商品: 当前信用点={currentCredit}");
        }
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

        var stockSignature = new System.Text.StringBuilder();
        var cardIndexes = ChaosShopLogic.BindCardTypeIndexes(
            creditIcons,
            cardTypeFeatures,
            page.Frame.Width,
            page.Frame.Height);
        var cardPriority = GetCardRewardPriority(page);
        var equipmentPriorities = new[]
        {
            page.Context.Config.GetStringList("装备1号位优先级"),
            page.Context.Config.GetStringList("装备2号位优先级"),
            page.Context.Config.GetStringList("装备3号位优先级")
        };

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
            var priceBox = FindBoxAtPoint(page, iconX + 0.099, iconY - 0.001);
            var price = priceBox is null ? null : ParseDiscountedPrice(priceBox.Text);
            var priceEvidence = priceBox?.Text ?? string.Empty;
            if (price is null)
            {
                price = FindShopPrice(page, iconX, iconY, out priceEvidence);
                if (price is null)
                {
                    page.Context.LogDebug(
                        $"德朗商店第{index + 1}个商品价格未识别：锚点=({iconX:0.000},{iconY:0.000})，区域原文={priceEvidence}。");
                }
            }
            var isCard = cardIndexes.Contains(index);
            var itemType = isCard ? "卡牌" : "装备";
            if (logShopDetails)
            {
                page.Context.LogInfo($"德朗商店第{index + 1}个商品: 类型={itemType}，名称=「{itemName}」，价格={price?.ToString() ?? "未识别"}");
            }

            stockSignature.Append(itemName).Append(':').Append(price?.ToString() ?? "?").Append('|');
            if (itemName.Length == 0 || price is null || price.Value >= currentCredit)
            {
                continue;
            }

            string? matchedName;
            if (isCard)
            {
                if (ChaosShopLogic.IsNeutralLimitReached(page.State.NeutralCardCount))
                {
                    page.Context.LogInfo("本局中立牌已达到3张上限，跳过商店卡牌", "activity");
                    continue;
                }

                matchedName = ChaosShopLogic.MatchCardPriority(itemName, cardPriority);
            }
            else
            {
                matchedName = null;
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

            if (matchedName is null)
            {
                continue;
            }

            page.Context.LogInfo(
                $"德朗商店: {itemType}「{itemName}」命中配置「{matchedName}」，价格{price}小于当前信用点{currentCredit}，点击查看",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(iconX, iconY),
                    $"点击商店商品「{itemName}」",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // 刷新是否生效不看次数，看商品列表变没变：点完刷新后列表一模一样 = 刷新已用完。
        var currentStock = stockSignature.ToString();
        if (page.State.ShopRefreshSignature.Length > 0
            && string.Equals(page.State.ShopRefreshSignature, currentStock, StringComparison.Ordinal)
            && page.FrameSequence - page.State.ShopRefreshFrameSequence >= 3)
        {
            page.Context.LogInfo(
                "刷新后商品列表没有变化，判定刷新次数已用完，结束本次商店流程。",
                "activity");
            page.State.ShopRefreshSignature = string.Empty;
            page.State.Shop = false;
            return true;
        }

        var refreshRegion = new RelativeRegion(0.012, 0.892, 0.258, 0.979);
        var freeRefresh = FindOcrBoxes(page, refreshRegion)
            .FirstOrDefault(line => line.Text.Contains("免费", StringComparison.Ordinal)
                                    || line.Text.Contains("免費", StringComparison.Ordinal));
        if (freeRefresh is not null)
        {
            // 免费刷新会弹一个中心确认框：先登记"下一个动作会出中心确认"，
            // 下一帧就只探测中心区域，不用全图 OCR（省 300~600ms/帧）。
            page.State.ShopRefreshSignature = stockSignature.ToString();
            page.State.ShopRefreshFrameSequence = page.FrameSequence;
            page.ExpectCenterConfirmationAfterAction("德朗商店免费刷新");
            await ClickTextAsync(page, freeRefresh, "德朗商店无可购买商品，点击免费刷新", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // Paid refresh: only when the user allowed it and enough credits remain.
        var paidRefreshThreshold = page.Context.GetTaskConfig("商店付费刷新信用点下限", 0);
        if (paidRefreshThreshold > 0
            && currentCredit > paidRefreshThreshold
            && page.State.ShopPaidRefreshCount < MaxShopPaidRefreshesSafety)
        {
            var paidRefresh = FindOcrBoxes(page, refreshRegion)
                .FirstOrDefault(line => line.Text.Contains("刷新", StringComparison.Ordinal)
                                        || line.Text.Contains("重刷", StringComparison.Ordinal));
            page.State.ShopPaidRefreshCount++;
            page.Context.LogInfo(
                $"德朗商店: 当前信用点={currentCredit} 高于付费刷新下限 {paidRefreshThreshold}，"
                + $"点击付费刷新（第{page.State.ShopPaidRefreshCount}次，"
                + $"{(paidRefresh is null ? "固定坐标" : "文字定位")}）。",
                "activity");
            // 免费刷新用完后按钮可能只剩图标 + 价格，OCR 读不到「刷新」，
            // 这时按免费刷新所在位置点下去（同一块按钮区域）。
            if (paidRefresh is not null)
            {
                await ClickTextAsync(page, paidRefresh, "德朗商店付费刷新", cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await ClickPointAsync(
                        page,
                        new RelativePoint(ShopRefreshPointX, ShopRefreshPointY),
                        "德朗商店付费刷新（固定坐标）",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }

        // Spend the free refresh before the paid card removal entry.
        if (hasRemoveCard && await TryRemoveShopCardAsync(page, removeCardBox!, cancellationToken).ConfigureAwait(false))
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

    // Python handle_rest (utils.py:4364)：普通休息、冥想和德朗商店入口。
    private static async ValueTask<bool> HandleRestAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        EnsureShopRestNodeState(page);

        // 进这个节点时地图上带商店标记 → 先找商店入口点进去，别直接休息走人。
        if (page.State.NodeHasShop)
        {
            // 安全区页面上「德朗商店」标题下方那块（卡车车身）整块都能点，写死固定坐标。
            page.State.NodeHasShop = false;
            page.Context.LogInfo(
                "节点带商店标记，点击商店入口固定坐标 (0.450, 0.380)。",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(ShopEntryPointX, ShopEntryPointY),
                    "进入节点商店",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var restFeature = FindFeatureOne(page, "rest", new RelativeRegion(0.157, 0.503, 0.467, 0.863));
        var freeRestBox = FindFreeRestBox(page);
        var hasFreeRest = freeRestBox is not null;
        var restTextBox = FindOcrBoxes(page, new RelativeRegion(0.157, 0.503, 0.467, 0.863))
            .FirstOrDefault(line => ContainsAny(page, line, "休息"));
        var hasRestAction = restFeature is not null || restTextBox is not null;
        if (hasRestAction && !hasFreeRest)
        {
            page.Context.LogInfo(
                "休息按钮已识别，但免费标签缺失；按钮可能已使用，跳过点击休息。",
                "debug");
        }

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
        else if (freeRestBox is not null)
        {
            restPoint = new RelativePoint(
                (freeRestBox.Region.X + (freeRestBox.Region.Width / 2d)) / page.Frame.Width,
                (freeRestBox.Region.Y + (freeRestBox.Region.Height / 2d)) / page.Frame.Height);
        }

        var meditationRegion = new RelativeRegion(0.671, 0.433, 0.945, 0.801);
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

        var chooseRest = canRest && !canMeditate;
        if (chooseRest && ShouldWaitForSnowActivityFlashBeforeRest(page))
        {
            // This frame performs no click, so release the action boundary before claiming it.
            page.ActionArbiter.CancelPageAction(RestConsumerId, page.Observation);
            return true;
        }

        if (canRest && canMeditate)
        {
            page.Context.LogInfo("休息与冥想均可用，满足冥想条件，优先冥想。", "activity");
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
            await ClickPointAsync(
                    page,
                    restPoint,
                    "检测到休息界面，点击休息",
                    cancellationToken)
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
            await ClickPointAsync(
                    page,
                    new RelativePoint(center.X, center.Y),
                    "点击冥想",
                    cancellationToken)
                .ConfigureAwait(false);
            page.State.AwaitingRestConfirmation = true;
            page.State.RestConfirmationStartedAt = DateTimeOffset.Now;
            return true;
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

        var shopBox = FindBoxAtPoint(page, 0.360, 0.138);
        if (shopBox is not null && ContainsAny(page, shopBox, "德朗商店") && page.State.Shop)
        {
            page.State.BeginShopEntryTransition(DateTimeOffset.Now);
            page.Context.LogInfo("已点击德朗商店入口，等待商店页面识别；过渡期间忽略通用跳过。", "activity");
            await ClickTextAsync(page, shopBox, "检测到德朗商店入口，进入商店", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        page.Context.LogInfo(
            $"休息页当前没有可执行操作：hasRestAction={hasRestAction}，hasFreeRest={hasFreeRest}，canRest={canRest}，flashOrRest={page.State.FlashOrRest}，canMeditate={canMeditate}，shop={page.State.Shop}，latch={page.State.ShopRestNodeStateInitialized}。",
            "debug");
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
        if (isRestPage && !page.State.FlashOrRest)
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

    // Python handle_remove (utils.py:3363)：通用“移除”按钮，并记录商店删牌来源。
    private static async ValueTask<bool> HandleRemoveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var line = FindBoxAtPoint(page, 0.945, 0.918);
        if (line is null || !MatchesAny(page, line, "移除"))
        {
            return false;
        }

        if (!IsRemoveButtonActive(page, line))
        {
            page.Context.LogInfo("移除按钮未激活，跳过点击", "activity");
            return false;
        }

        await ClickTextAsync(page, line, "检测到移除操作，点击移除", cancellationToken)
            .ConfigureAwait(false);
        var removedCount = Math.Max(1, page.State.PendingRemovedCardCount);
        page.State.RemovedCardCount += removedCount;
        if (page.State.PendingShopRemoval)
        {
            page.State.ShopRemovedCardCount += removedCount;
        }

        page.State.PendingRemovedCardCount = 0;
        page.State.PendingShopRemoval = false;
        page.Context.LogInfo(
            $"本局移除卡牌数量增加{removedCount}，当前共{page.State.RemovedCardCount}张（其中商店删卡{page.State.ShopRemovedCardCount}张）",
            "activity");
        return true;
    }

    // Python handle_three_choice_card_remove (utils.py:3385)：三选一卡牌移除页面的低优先级兜底。
    private static async ValueTask<bool> HandleThreeChoiceCardRemoveAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var removeBox = FindOcrBoxes(page, new RelativeRegion(0.507, 0.889, 0.740, 0.967))
            .FirstOrDefault(line => ContainsAny(page, line, "移除"));
        if (removeBox is null)
        {
            return false;
        }

        if (!IsButtonActive(page.Frame, removeBox))
        {
            page.Context.LogInfo("三选一卡牌移除页面的移除按钮未激活，跳过点击", "activity");
            return false;
        }

        await ClickTextAsync(page, removeBox, "检测到三选一卡牌移除页面，点击移除", cancellationToken)
            .ConfigureAwait(false);
        page.State.RemovedCardCount += 1;
        if (page.State.PendingShopRemoval)
        {
            page.State.ShopRemovedCardCount += 1;
        }

        page.State.PendingRemovedCardCount = 0;
        page.State.PendingShopRemoval = false;
        page.Context.LogInfo(
            $"本局移除卡牌数量增加1，当前共{page.State.RemovedCardCount}张（其中商店删卡{page.State.ShopRemovedCardCount}张）",
            "activity");
        return true;
    }
    // Python handle_select_card (utils.py:3177)：当前页面的删牌/复制/闪光选卡兜底。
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

        // 选卡页是"选中 → 确认"两步：选完卡后必须点底部确认，页面才会推进。
        // 之前只选卡不确认，导致同一张卡被反复点击。
        if (page.State.PendingCardSelectionConfirm)
        {
            var selectionConfirm = FindFooterConfirmBox(page);
            if (selectionConfirm is not null)
            {
                page.State.PendingCardSelectionConfirm = false;
                page.State.ResetRecognitionMiss(CardSelectionConfirmMissKey);
                page.Context.LogInfo(
                    $"卡牌{action}已选好，点击确认提交选择。",
                    "activity");
                await ClickFooterConfirmAsync(
                        page,
                        selectionConfirm,
                        $"确认卡牌{action}选择",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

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
            page.State.PendingCardSelectionConfirm = false;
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
            : ChaosCardRecognition.RecognizeDeck(page.Frame, page.Recognized, page.Context.FeatureMatcher);
        var priority = page.Context.Config.GetStringList(configKey);
        var preferBase = action == "移除" && page.Context.GetTaskConfig("优先移除基础牌", true);
        // 单选页面：点过一次就等页面变化，别在下一帧用另一条判定再点一次
        // （冥想页就因此把"剑鸣九霄"换成了"明灭剑 无限"）。
        if (count == 1)
        {
            var latchKey = page.Observation.Fingerprint.Value;
            if (page.State.SingleSelectLatchKey.Length > 0
                && string.Equals(page.State.SingleSelectLatchKey, latchKey, StringComparison.Ordinal)
                && page.FrameSequence - page.State.SingleSelectLatchFrameSequence <= 8)
            {
                page.Context.LogDebug("本页已选过一张卡，等待页面变化，本帧不再重复选择。");
                return true;
            }

            page.State.SingleSelectLatchKey = latchKey;
            page.State.SingleSelectLatchFrameSequence = page.FrameSequence;
        }

        // 冥想后的闪光页：优先重新闪光「需要冥想的那张卡」，而不是闪光优先级里排第一的卡，
        // 否则会把已经拿到的好闪光（例如「明灭剑 无限」）换掉。
        var meditationTargetCard = page.State.SnowMeditationTargetCard;
        var meditationTargetActive = meditationTargetCard.Length > 0
            && page.FrameSequence - page.State.SnowMeditationTargetFrameSequence <= 12;
        if (meditationTargetActive)
        {
            var meditationTarget = meditationTargetCard;
            var meditationIndex = -1;
            for (var index = 0; index < cards.Count; index++)
            {
                var name = cards[index].Name;
                if (name.Length > 0
                    && (name.Contains(meditationTarget, StringComparison.Ordinal)
                        || meditationTarget.Contains(name, StringComparison.Ordinal)))
                {
                    meditationIndex = index;
                    break;
                }
            }

            if (meditationIndex < 0)
            {
                // 三选一里没有目标闪光：冥想只会白花信用点并把现有卡换差，直接取消。
                var cancelMeditation = FindCardSelectionCancelOrSkip(page);
                page.State.SnowMeditationTargetCard = string.Empty;
                if (cancelMeditation is not null)
                {
                    page.Context.LogInfo(
                        $"冥想三选一没有目标闪光（待冥想卡：{meditationTarget}），取消本次冥想。",
                        "warning");
                    await ClickTextAsync(page, cancelMeditation, "取消没有目标闪光的冥想", cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                }

                page.Context.LogInfo(
                    $"冥想三选一没有目标闪光（待冥想卡：{meditationTarget}），但没有取消按钮，保持本帧不动。",
                    "warning");
                return true;
            }

            if (meditationIndex >= 0)
            {
                page.Context.LogInfo(
                    $"冥想闪光：优先重新闪光「{cards[meditationIndex].Name}」（待冥想卡：{meditationTarget}）。",
                    "activity");
                await ClickPointAsync(
                        page,
                        new RelativePoint(cards[meditationIndex].X, cards[meditationIndex].Y),
                        $"选择卡牌「{cards[meditationIndex].Name}」",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        var selectedIndexes = ChaosShopLogic.SelectCardIndexes(
            cards,
            priority,
            count,
            isRemoveAction: action == "移除",
            preferBaseCards: preferBase);
        if (selectedIndexes.Count == 0)
        {
            var actionRegion = new RelativeRegion(0.495, 0.878, 0.997, 1.001);
            var cancelOrSkip = FindOcrBoxes(page, actionRegion)
                .FirstOrDefault(line => ContainsAny(page, line, "跳过") || ContainsAny(page, line, "取消"));
            if (cancelOrSkip is not null)
            {
                await ClickTextAsync(page, cancelOrSkip, $"未找到{action}卡牌，取消本次选择", cancellationToken)
                    .ConfigureAwait(false);
                page.State.PendingRemovedCardCount = 0;
                page.State.PendingShopRemoval = false;
                return true;
            }

            return false;
        }

        foreach (var index in selectedIndexes)
        {
            var card = cards[index];
            await ClickPointAsync(
                    page,
                    new RelativePoint(card.X, card.Y),
                    $"选择卡牌「{card.Name}」",
                    cancellationToken)
                .ConfigureAwait(false);
            if (action == "移除")
            {
                page.State.PendingRemovedCardCount++;
                page.State.CardSelectionClickFrameSequence = page.FrameSequence;
            }
            else
            {
                // 冥想/复制/闪光：选中之后还要点确认
                page.State.PendingCardSelectionConfirm = true;
            }
        }

        return true;
    }

    private const int CardSelectionMaxScrolls = 8;
    private const int CardSelectionNoChangeLimit = 2;

    /// <summary>Hard budget for a removal search; a static 4-card deck used to cost ~40 s.</summary>
    private static readonly TimeSpan CardSelectionSearchBudget = TimeSpan.FromSeconds(12);
    /// <summary>Hard cap on paid shop refreshes per shop visit.</summary>
    private const int MaxShopPaidRefreshes = 2;

    private const string CardRemovalConfirmationWaitActionKey = "card-removal-confirmation-wait";
    private static readonly RelativePoint CardSelectionScrollPoint = new(0.251, 0.735);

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
            state.PendingRemovedCardCount = 0;
            state.CardSelectionClickFrameSequence = 0;
            state.ResetRecognitionMiss(CardRemovalConfirmationWaitActionKey);
            state.ResetCardSelectionSearch();
            state.CardSelectionAction = "移除";
            state.CardSelectionTargetCount = count;
        }
        else
        {
            state.ResetRecognitionMiss(CardRemovalConfirmationWaitActionKey);
        }

        IReadOnlyList<ChaosCardInfo> cards = page.Context.FeatureMatcher is null
            ? Array.Empty<ChaosCardInfo>()
            : ChaosCardRecognition.RecognizeDeck(page.Frame, page.Recognized, page.Context.FeatureMatcher);
        LogCardSelectionCandidates(page, cards);
        var remaining = Math.Max(1, count - state.PendingRemovedCardCount);
        var priority = page.Context.Config.GetStringList("移除卡牌列表");
        var priorityIndexes = ChaosShopLogic.SelectPriorityCardIndexes(cards, priority, remaining);
        if (priorityIndexes.Count > 0)
        {
            await ClickSelectedCardIndexesAsync(
                    page,
                    cards,
                    priorityIndexes,
                    "命中移除优先级",
                    cancellationToken)
                .ConfigureAwait(false);
            state.CardSelectionInputVersion++;
            return true;
        }

        if (state.CardSelectionSearchStartedAt == default)
        {
            state.CardSelectionSearchStartedAt = DateTimeOffset.Now;
        }

        // 只比名字，不比坐标：OCR 的坐标每帧有几像素抖动，带坐标比较会让"列表没动"永远判不出来，
        // 于是白白滚动到超时（删牌页滚不动时就是这样浪费 12 秒的）。
        var candidateKey = string.Join(
            "|",
            cards.Select(card => card.Name).OrderBy(name => name, StringComparer.Ordinal));
        var unchanged = state.CardSelectionScrollCount > 0
                        && string.Equals(
                            state.CardSelectionLastCandidateKey,
                            candidateKey,
                            StringComparison.Ordinal);
        state.CardSelectionUnchangedScrollCount = unchanged
            ? state.CardSelectionUnchangedScrollCount + 1
            : 0;
        state.CardSelectionLastCandidateKey = candidateKey;
        var budgetExceeded =
            DateTimeOffset.Now - state.CardSelectionSearchStartedAt > CardSelectionSearchBudget;
        if (!budgetExceeded
            && state.CardSelectionScrollCount < CardSelectionMaxScrolls
            && state.CardSelectionUnchangedScrollCount < CardSelectionNoChangeLimit)
        {
            state.CardSelectionScrollCount++;
            state.CardSelectionInputVersion++;
            page.Context.LogInfo(
                $"移除优先级未命中，向下滚动搜索卡牌：第{state.CardSelectionScrollCount}/{CardSelectionMaxScrolls}次。",
                "activity");
            await ScrollCardSelectionPageAsync(page, cancellationToken).ConfigureAwait(false);
            return true;
        }

        // Only cards from the configured list may be removed. The old behaviour fell back to
        // "any base card" here, which destroyed cards the user never listed whenever OCR read
        // the deck poorly. Cancelling the removal is the only safe outcome.
        page.Context.LogInfo(
            $"移除优先级搜索结束（滚动{state.CardSelectionScrollCount}次，"
            + $"{(budgetExceeded ? "超时" : state.CardSelectionUnchangedScrollCount >= CardSelectionNoChangeLimit ? "列表已到底" : "滚动次数用尽")}），"
            + $"未命中「{string.Join("、", priority)}」，本页识别到的卡牌=[{string.Join("、", cards.Select(card => card.Name).Distinct())}]，"
            + "取消本次删卡，绝不删除列表外的卡。",
            "warning");

        var cancelOrSkip = FindCardSelectionCancelOrSkip(page);
        if (cancelOrSkip is null)
        {
            page.Context.LogInfo(
                "移除选卡未命中列表且没有找到取消/跳过按钮，保持本页等待下一帧。",
                "warning");
            return false;
        }

        await ClickTextAsync(page, cancelOrSkip, "未找到可移除卡牌，取消本次选择", cancellationToken)
            .ConfigureAwait(false);
        page.State.PendingRemovedCardCount = 0;
        page.State.PendingShopRemoval = false;
        page.State.ResetCardSelectionSearch();
        return true;
    }

    private static OcrTextLine? FindCardSelectionCancelOrSkip(ChaosModePage page)
    {
        var actionRegion = new RelativeRegion(0.495, 0.878, 0.997, 1.001);
        var buttons = FindOcrBoxes(page, actionRegion).ToArray();
        return buttons.FirstOrDefault(line => ContainsAny(page, line, "取消"))
               ?? buttons.FirstOrDefault(line => ContainsAny(page, line, "跳过"));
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

    private static async ValueTask ClickSelectedCardIndexesAsync(
        ChaosModePage page,
        IReadOnlyList<ChaosCardInfo> cards,
        IReadOnlyList<int> indexes,
        string reason,
        CancellationToken cancellationToken)
    {
        foreach (var index in indexes)
        {
            if (index < 0 || index >= cards.Count)
            {
                continue;
            }

            var card = cards[index];
            await ClickPointAsync(
                    page,
                    new RelativePoint(card.X, card.Y),
                    $"{reason}，选择卡牌「{card.Name}」",
                    cancellationToken)
                .ConfigureAwait(false);
            page.State.PendingRemovedCardCount++;
            page.State.CardSelectionClickFrameSequence = page.FrameSequence;
        }
    }

    private static async ValueTask ScrollCardSelectionPageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        page.Context.LogInfo(
            $"滚动卡牌列表：坐标({CardSelectionScrollPoint.X:0.000}, {CardSelectionScrollPoint.Y:0.000})，滚轮=-3。",
            "activity");
        await page.Context
            .ScrollRelativeAsync(CardSelectionScrollPoint, -3, cancellationToken)
            .ConfigureAwait(false);
        // Any input invalidates the cached recognition: the next frame must be OCR'd again,
        // otherwise the handler compares the pre-scroll list and thinks the deck is exhausted.
        page.State.ForceRecognitionRefresh = true;
        page.State.CardSelectionScrollFrameSequence = page.FrameSequence;
        page.MarkInputDispatched("滚动卡牌列表");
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
        page.State.CopyMemberAttemptIndex = 0;
        page.State.CopyMemberSelectionConfirmed = false;
        page.State.CopyMemberCandidateClickedAt = default;
        page.State.CopyMemberConfirmClickedAt = default;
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

        // A configured list that matches nothing means the wanted card is not on offer. The
        // user's rule is to skip this copy reward rather than copy a random card. Wait a frame
        // when the skip control is not readable yet instead of clicking blindly (its position
        // overlaps the confirm button of the previous page).
        if (priority.Count > 0)
        {
            var skip = FindCardSelectionCancelOrSkip(page);
            if (skip is null)
            {
                page.Context.LogInfo(
                    $"复制卡牌选择: 候选里没有配置的卡（{string.Join("、", priority)}），暂未找到跳过按钮，等待下一帧。",
                    "warning");
                return true;
            }

            page.Context.LogInfo(
                $"复制卡牌选择: 候选里没有配置的卡（{string.Join("、", priority)}），跳过本次复制奖励。",
                "warning");
            page.State.CopyCardClickedAt = default;
            page.State.CopyCardFallbackPoint = null;
            await ClickTextAsync(page, skip, "复制卡牌未命中目标，点击跳过", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // No list configured at all: any card is fine, so keep the fallback pick.
        var fallback = cards.FirstOrDefault(card => card.Name.Length > 0) ?? cards.FirstOrDefault();
        if (fallback is not null)
        {
            var fallbackName = fallback.Name.Length > 0 ? fallback.Name : "未知卡牌";
            page.Context.LogInfo(
                $"复制卡牌选择: 未命中任何优先级，兜底选择「{fallbackName}」，复制流程不允许跳过。",
                "warning");
            page.State.CopyCardClickedAt = DateTimeOffset.Now;
            page.State.CopyCardFallbackPoint = new RelativePoint(
                Math.Clamp(fallback.X - 0.065, 0, 1),
                Math.Clamp(fallback.Y + 0.18, 0, 1));
            await ClickPointAsync(
                    page,
                    new RelativePoint(
                        Math.Clamp(fallback.X - 0.065, 0, 1),
                        Math.Clamp(fallback.Y + 0.18, 0, 1)),
                    $"复制卡牌兜底选择「{fallbackName}」",
                    cancellationToken)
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
        if (targetMatched && clickPositions.Count > 1)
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

                if (page.State.CopyMemberHotspotConfirmAttempts < 3)
                page.State.CopyMemberConfirmFingerprint = pageFingerprint;
                {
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

                // Three hotspot confirms changed nothing, so the selection really is missing
                // and one more avatar click is justified.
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
        page.Context.LogInfo($"点击位置 ({position.X:0.000}, {position.Y:0.000})", "activity");
        await ClickPointAsync(
                page,
                position,
                "选择要复制卡牌的主战员",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The copy-card page animates its cards in. A click computed from a frame older than this
    /// can point at where a card was during the animation instead of where it is now.
    /// </summary>
    private static readonly TimeSpan CopyCardMaxFrameAge = TimeSpan.FromMilliseconds(500);

    private static bool IsCopyCardFrameFresh(ChaosModePage page)
    {
        var capturedAt = page.Observation.CapturedAt;
        return capturedAt == default
               || DateTimeOffset.Now - capturedAt <= CopyCardMaxFrameAge;
    }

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
    private static async ValueTask<bool> TryRemoveShopCardAsync(
        ChaosModePage page,
        OcrTextLine removeCardBox,
        CancellationToken cancellationToken)
    {
                // The quota comes from 移除卡牌列表: three configured cards means exactly three
        // deletions this run, and the shop must not open the removal screen again after that.
        var removalQuota = page.Context.Config
            .GetStringList("移除卡牌列表")
            .Count(name => !string.IsNullOrWhiteSpace(name));
        if (page.State.ShopRemovedCardCount >= removalQuota)
        {
            page.Context.LogInfo(
                $"本局商店已移除 {page.State.ShopRemovedCardCount} 张卡牌，配置的删牌数量为 {removalQuota}，不再进入商店删卡。",
                "activity");
            page.State.Shop = false;
            return false;
        }

if (page.State.ShopRemovedCardCount >= ChaosShopLogic.ShopRemovalLimit)
        {
            page.Context.LogInfo(
                $"本局已在商店移除{page.State.ShopRemovedCardCount}张卡牌，达到上限{ChaosShopLogic.ShopRemovalLimit}张",
                "activity");
            page.State.Shop = false;
            return false;
        }

        var currentCredit = GetCurrentCredit(page);
        var costBox = FindBoxAtPoint(page, 0.724, 0.319);
        var parsedCost = ParseRemovalCost(costBox?.Text);
        int cost;
        if (parsedCost is null)
        {
            cost = EstimateShopRemovalCost(
                page.State.ShopRemovedCardCount,
                page.State.LastShopRemovalCost);
            page.Context.LogInfo(
                $"德朗商店: 移除卡牌费用读取失败，按第{page.State.ShopRemovedCardCount + 1}次删卡估算为{cost}信用点（估算值，实际以游戏为准）",
                "warning");
        }
        else
        {
            cost = parsedCost.Value;
            page.State.LastShopRemovalCost = cost;
        }

        if (cost <= currentCredit && page.State.Shop)
        {
            page.Context.LogInfo($"德朗商店: 移除卡牌需{cost}信用点，当前{currentCredit}，点击移除", "activity");
            await ClickTextAsync(page, removeCardBox, "打开移除卡牌页面", cancellationToken)
                .ConfigureAwait(false);
            page.State.PendingShopRemoval = true;
            page.State.Shop = false;
            return true;
        }

        if (cost > currentCredit)
        {
            page.Context.LogInfo(
                $"德朗商店: 移除卡牌需{cost}信用点，当前{currentCredit}，信用点不足，跳过删卡。",
                "activity");
        }
        else
        {
            page.Context.LogInfo(
                $"德朗商店: 删卡条件满足（需{cost}，当前{currentCredit}），但商店流程已结束，本次不再删卡。",
                "activity");
        }

        page.State.Shop = false;
        return false;
    }

    /// <summary>
    /// Removal cost when the shop price is unreadable. Prefer extrapolating from the last cost
    /// actually read from the game, then fall back to the run's removal count.
    /// </summary>
    internal static int EstimateShopRemovalCost(int shopRemovedCardCount, int lastShopRemovalCost)
        => lastShopRemovalCost > 0
            ? lastShopRemovalCost + ShopRemovalCostStep
            : ShopRemovalBaseCost + (ShopRemovalCostStep * Math.Max(0, shopRemovedCardCount));

    /// <summary>
    /// "80" parses directly; separator noise ("8 0", "80信用点") falls back to digits. Only two
    /// or three digit values are accepted: a single digit is far more likely an OCR misread than
    /// a real removal price (the first removal already costs 80).
    /// </summary>
    internal static int? ParseRemovalCost(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.Where(char.IsDigit).ToArray());
        return digits.Length is 2 or 3 && int.TryParse(digits, out var cost)
            ? cost
            : null;
    }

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

    /// <summary>
    /// A card only needs meditation when it was actually flashed and the result is not the one
    /// named in 闪光优先级. An unflashed card never counts, and once every configured card has
    /// its desired flash the rest screen must not spend credits on meditation again.
    /// </summary>
    private static void UpdateMeditationStateFromSelectedFlash(
        ChaosModePage page,
        ChaosCardInfo selected,
        IReadOnlyList<string> flashPriority)
    {
        EnsureMeditationState(page);
        if (selected.Name.Length == 0)
        {
            return;
        }

        foreach (var configuredName in page.State.MeditationCards.Keys.ToArray())
        {
            var matched = selected.Name.Contains(configuredName, StringComparison.Ordinal)
                          || configuredName.Contains(selected.Name, StringComparison.Ordinal)
                          || EditDistanceWithin(selected.Name, configuredName, 1);
            if (!matched)
            {
                continue;
            }

            var satisfied = flashPriority.Any(entry =>
                !string.IsNullOrWhiteSpace(entry)
                && ChaosCardRecognition.MatchesFlashPriority(selected, entry));
            page.State.MeditationCards[configuredName] = !satisfied;
            page.Context.LogInfo(
                $"闪光结果「{selected.Name}」{(satisfied ? "已满足" : "未满足")}闪光优先级 → "
                + $"「{configuredName}」{(satisfied ? "无需" : "需要")}冥想。",
                "activity");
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

    private static int? FindNearestNumericCost(
        ChaosModePage page,
        RelativeRegion region,
        FeatureBox anchor)
    {
        var anchorX = anchor.CenterX(page.Frame.Width);
        var anchorY = anchor.CenterY(page.Frame.Height);
        return FindOcrBoxes(page, region)
            .Where(line => int.TryParse(line.Text.Trim(), out _))
            .Select(line => new
            {
                Cost = int.Parse(line.Text.Trim()),
                Distance = Math.Pow(line.Region.X + (line.Region.Width / 2d) - anchorX, 2)
                           + Math.Pow(line.Region.Y + (line.Region.Height / 2d) - anchorY, 2)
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
