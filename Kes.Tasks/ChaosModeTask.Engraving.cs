using System.Globalization;
using System.Text.RegularExpressions;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 装备刻印（批次 B2b）的页面侧接口：⚙「刷装备刻印」/「刻印专业模式」读取、第一层Boss后刻印数量校验、
/// 商店刻印拒绝记录与角标检测、商店删卡门槛、刻印模式下的商店刷新与推迟删卡、第二个Boss房间前的专业模式检查点。
/// 纯判断在 <see cref="ChaosEngravingLogic"/>；调用点在 HandleEquipmentInstallAsync（#19）、HandleShopAsync（#25）、
/// HandleRouteSelectionActionAsync（#4）、TryFinishOnlyFirstLayerAsync、#81 HandlePendingChaosEquipmentEscapeAsync。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>Python RUN_EXIT_FALLBACK_X/Y (utils.py:4329)：右上角「退出」的固定坐标。</summary>
    private static readonly RelativePoint RunExitFallbackPoint = new(0.959, 0.050);

    /// <summary>Python _find_run_exit_box 的 OCR 区域 (utils.py:4350)。</summary>
    private static readonly RelativeRegion RunExitRegion = new(0.900, 0.005, 0.998, 0.095);

    /// <summary>Python PRO_MODE_EXIT_RETRY_LIMIT (utils.py:4413)：连同第一次在内最多点「退出」的次数。</summary>
    private const int ProModeExitRetryLimit = 3;

    /// <summary>Python PRO_MODE_EXIT_RETRY_SECONDS (utils.py:4414)。</summary>
    private static readonly TimeSpan ProModeExitRetryInterval = TimeSpan.FromSeconds(3);

    /// <summary>刻印模式下商店刷新区域 (utils.py:5779)，与免费刷新同一块。</summary>
    private static readonly RelativeRegion ShopEngravingRefreshRegion = new(0.012, 0.892, 0.258, 0.979);

    /// <summary>⚙「刷装备刻印」（Python default_config 默认 False）。</summary>
    private static bool IsEquipmentEngravingEnabled(ChaosModePage page)
        => page.Context.GetTaskConfig(ChaosEngravingLogic.EngravingEnabledKey, false);

    /// <summary>⚙「刻印专业模式」（默认 False）。</summary>
    private static bool IsEngravingProModeEnabled(ChaosModePage page)
        => page.Context.GetTaskConfig(ChaosEngravingLogic.ProModeKey, false);

    /// <summary>⚙「装备刻印优先级」（Python _get_card_list(task, "装备刻印优先级")）。</summary>
    private static IReadOnlyList<string> EngravingKeywords(ChaosModePage page)
        => page.Context.Config.GetStringList(ChaosEngravingLogic.EngravingPriorityKey);

    /// <summary>⚙「刷装备刻印信用点下限」（default_config 300）。</summary>
    private static int EngravingCreditFloor(ChaosModePage page)
        => page.Context.GetTaskConfig(
            ChaosEngravingLogic.EngravingCreditFloorKey,
            ChaosEngravingLogic.DefaultEngravingCreditFloor);

    // Python _first_layer_engraving_check_failed (utils.py:2653)：第一层Boss打完后（pass_final_boss_count == 1）
    // 校验目标主战员 1/2/3 号位里带目标刻印的件数，少于 ⚙「第一层Boss后最少刻印数」返回 true。
    // 每局只判定一次，结果记进 FirstLayerEngravingCheck（"passed" / "failed"）；没开 ⚙「刷装备刻印」或配置为 0 时不校验。
    private static bool FirstLayerEngravingCheckFailed(ChaosModePage page)
    {
        var state = page.State;
        if (state.IsEscaped || state.PassFinalBossCount != 1)
        {
            return false;
        }

        if (state.FirstLayerEngravingCheck == ChaosEngravingLogic.FirstLayerCheckFailed)
        {
            return true;
        }

        if (state.FirstLayerEngravingCheck == ChaosEngravingLogic.FirstLayerCheckPassed)
        {
            return false;
        }

        var required = ChaosEngravingLogic.FirstLayerEngravingRequirement(
            IsEquipmentEngravingEnabled(page),
            page.Context.GetTaskConfig(ChaosEngravingLogic.FirstLayerRequirementKey, 0));
        if (required <= 0)
        {
            state.FirstLayerEngravingCheck = ChaosEngravingLogic.FirstLayerCheckPassed;
            return false;
        }

        var count = ChaosEngravingLogic.CountTargetEngravingSlots(state.EquipmentDescriptions, EngravingKeywords(page));
        if (count >= required)
        {
            state.FirstLayerEngravingCheck = ChaosEngravingLogic.FirstLayerCheckPassed;
            page.Context.LogInfo(
                $"第一层Boss后刻印数量校验: 当前 {count} 条，要求至少 {required} 条，通过",
                "activity");
            return false;
        }

        state.FirstLayerEngravingCheck = ChaosEngravingLogic.FirstLayerCheckFailed;
        page.Context.LogInfo(
            $"第一层Boss后刻印数量校验: 当前 {count} 条，要求至少 {required} 条，不达标，打完第一层Boss后退出重开",
            "activity");
        return true;
    }

    /// <summary>
    /// 只用于路由条件：和 <see cref="FirstLayerEngravingCheckFailed"/> 结论相同，但不写状态、不记日志。
    /// C# 帧总线每帧都会算所有路由条件（Python 只有前面的处理器都没接手时才走到 #81），
    /// 判定结果要等 #81 的处理器真正被调用时才缓存，避免在第一层Boss奖励装备装上之前就把结论定死。
    /// </summary>
    private static bool FirstLayerEngravingCheckWouldFail(ChaosModePage page)
    {
        var state = page.State;
        if (state.IsEscaped || state.PassFinalBossCount != 1)
        {
            return false;
        }

        if (state.FirstLayerEngravingCheck.Length > 0)
        {
            return state.FirstLayerEngravingCheck == ChaosEngravingLogic.FirstLayerCheckFailed;
        }

        var required = ChaosEngravingLogic.FirstLayerEngravingRequirement(
            IsEquipmentEngravingEnabled(page),
            page.Context.GetTaskConfig(ChaosEngravingLogic.FirstLayerRequirementKey, 0));
        return required > 0
               && ChaosEngravingLogic.CountTargetEngravingSlots(state.EquipmentDescriptions, EngravingKeywords(page)) < required;
    }

    // ------------------------------------------------------------------ 商店：刻印拒绝记录 (utils.py:5018-5055)

    /// <summary>Python _is_shop_engraving_rejected：名称归一化后在本次货架周期的拒绝记录里。</summary>
    private static bool IsShopEngravingRejected(ChaosModePage page, string itemName)
    {
        var normalized = ChaosEquipmentCatalog.Normalize(itemName);
        return normalized.Length > 0 && page.State.ShopEngravingRejectedNames.Contains(normalized);
    }

    /// <summary>Python _mark_shop_engraving_rejected。</summary>
    private static void MarkShopEngravingRejected(ChaosModePage page, string itemName)
    {
        var normalized = ChaosEquipmentCatalog.Normalize(itemName);
        if (normalized.Length > 0)
        {
            page.State.ShopEngravingRejectedNames.Add(normalized);
        }
    }

    // ------------------------------------------------------------------ 商店：删卡门槛 (utils.py:5298-5363)

    /// <summary>Python _shop_removal_block_reason：刻印专业模式拦下商店删卡的原因，空串 = 允许。</summary>
    private static string ShopRemovalBlockReason(ChaosModePage page)
        => ChaosEngravingLogic.ShopRemovalBlockReason(
            IsEquipmentEngravingEnabled(page),
            IsEngravingProModeEnabled(page),
            page.Context.GetTaskConfig(ChaosEngravingLogic.ShopRemovalCreditFloorKey, 0),
            () => GetCurrentCredit(page));

    /// <summary>Python _shop_removal_disabled_by_pro_mode (utils.py:5331)。</summary>
    private static bool ShopRemovalDisabledByProMode(ChaosModePage page)
        => ShopRemovalBlockReason(page).Length > 0;

    /// <summary>Python _shop_removal_limit (utils.py:5342)。</summary>
    private static int ShopRemovalLimit(ChaosModePage page)
        => ChaosEngravingLogic.ShopRemovalLimit(
            IsEquipmentEngravingEnabled(page),
            IsEngravingProModeEnabled(page),
            page.Context.GetTaskConfig(
                ChaosEngravingLogic.ShopRemovalLimitKey,
                ChaosEngravingLogic.ShopRemovalLimitProModeDefault));

    // ------------------------------------------------------------------ 商店：刻印角标 (utils.py:5175-5295)

    /// <summary>
    /// Python _detect_shop_engraving_badges：每个商品只在自己的格子里（由信用点图标推出）取光/暗两种模板的最高分，
    /// 多尺度 0.8-1.3，只在帧高 35%-85% 的商品区域里找；归类见 <see cref="ChaosEngravingLogic.ClassifyBadgeCells"/>。
    /// 匹配用 page.Frame 同一帧，分数 ＜ 0.80（边界下沿）的位置不影响结论，所以按 0.80 取候选。
    /// </summary>
    private static ChaosShopBadgeDetection DetectShopEngravingBadges(
        ChaosModePage page,
        IReadOnlyList<FeatureBox> creditIcons)
    {
        var matcher = page.Context.FeatureMatcher;
        if (matcher is null || creditIcons.Count == 0)
        {
            return ChaosShopBadgeDetection.Empty;
        }

        var templates = ChaosEngravingBadgeTemplates.Load(
            ChaosFeatureAssets.GetDefaultPath(),
            message => page.Context.LogInfo(message, "warning"));
        if (templates.Count == 0
            || !ChaosEngravingBadgeTemplates.EnsureRegistered(matcher, message => page.Context.LogInfo(message, "warning")))
        {
            return ChaosShopBadgeDetection.Empty;
        }

        var frameWidth = page.Frame.Width;
        var frameHeight = page.Frame.Height;
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return ChaosShopBadgeDetection.Empty;
        }

        var searchTop = (int)(ChaosEngravingLogic.BadgeSearchTop * frameHeight);
        var searchBottom = (int)(ChaosEngravingLogic.BadgeSearchBottom * frameHeight);
        var searchHeight = searchBottom - searchTop;
        var cells = creditIcons
            .Select(icon =>
            {
                var cell = ChaosEngravingLogic.ShopProductCell(icon.CenterX(frameWidth), icon.CenterY(frameHeight));
                return (Left: cell.Left * frameWidth, Top: cell.Top * frameHeight, Right: cell.Right * frameWidth, Bottom: cell.Bottom * frameHeight);
            })
            .ToArray();
        var bestByCell = cells.Select(_ => new Dictionary<string, double>(StringComparer.Ordinal)).ToArray();
        foreach (var (type, featureName) in ChaosEngravingBadgeTemplates.Features)
        {
            var template = templates.FirstOrDefault(item => item.FeatureName == featureName);
            if (template is null)
            {
                continue;
            }

            // 与 C# 模板匹配器缩放模板的取整方式一致（Math.Round）。最大比例的模板决定每个格子要截多大的搜索区域。
            var maximumScale = ChaosEngravingLogic.BadgeScales.Max();
            var largestWidth = Math.Max(1, (int)Math.Round(template.Width * maximumScale));
            var largestHeight = Math.Max(1, (int)Math.Round(template.Height * maximumScale));
            var scaleRange = new FeatureScaleRange(
                ChaosEngravingLogic.BadgeScales.Min(),
                maximumScale,
                ChaosEngravingLogic.BadgeScaleStep);
            for (var index = 0; index < cells.Length; index++)
            {
                var cell = cells[index];
                // Python 分数图里格子的行列范围（模板左上角位置）：col ∈ [x0, x1]，row ∈ [y0, y1]（帧坐标），
                // 且模板不能超出搜索区域（右边 ≤ 帧宽，下边 ≤ 搜索下沿）；超出的那部分按每个缩放比例单独过滤。
                var column0 = Math.Max(0, (int)cell.Left);
                var column1 = (int)cell.Right;
                var row0 = Math.Max(searchTop, (int)cell.Top);
                var row1 = (int)cell.Bottom;
                if (row0 > row1 || column0 > column1)
                {
                    continue;
                }

                // 6 个缩放比例一次查完（匹配器内部逐个比例做 TM_CCOEFF_NORMED），每个格子每种模板只调一次。
                var region = new RelativeRegion(
                    column0 / (double)frameWidth,
                    row0 / (double)frameHeight,
                    Math.Min(1, (column1 + largestWidth) / (double)frameWidth),
                    Math.Min(searchBottom, row1 + largestHeight) / (double)frameHeight);
                var confidence = FindFeatures(
                        page,
                        featureName,
                        region,
                        ChaosEngravingLogic.BadgeBorderlineFloor,
                        scaleRange)
                    .Where(box => box.Height <= searchHeight
                                  && box.X >= column0
                                  && box.X <= Math.Min(column1, frameWidth - box.Width)
                                  && box.Y >= row0
                                  && box.Y <= Math.Min(row1, searchBottom - box.Height))
                    .Select(box => (double?)box.Confidence)
                    .Max();
                if (confidence is not double value)
                {
                    continue;
                }

                if (bestByCell[index].TryGetValue(type, out var best) && value <= best)
                {
                    continue;
                }

                bestByCell[index][type] = value;
            }
        }

        return ChaosEngravingLogic.ClassifyBadgeCells(bestByCell);
    }

    /// <summary>Python handle_shop (utils.py:5536-5579)：角标检测结论与目标刻印类型的日志。</summary>
    private static void LogShopBadgeDetection(
        ChaosModePage page,
        ChaosShopBadgeDetection detection,
        IReadOnlySet<string> typeCandidates,
        IReadOnlyList<string> keywords,
        bool logDetails)
    {
        var threshold = ChaosEngravingLogic.BadgeThreshold.ToString("0.00", CultureInfo.InvariantCulture);
        var floor = ChaosEngravingLogic.BadgeBorderlineFloor.ToString("0.00", CultureInfo.InvariantCulture);
        if (detection.BadgeCount > 0)
        {
            var typeText = string.Join(
                "，",
                detection.EngravedIndexes.Order().Select(index =>
                    $"第{index + 1}个={(detection.BadgeTypes.TryGetValue(index, out var type) ? ChaosEngravingLogic.TypeLabel(type) : "类型不确定")}"));
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店刻印角标检测: 发现{detection.BadgeCount}个角标，关联到商品索引=[{string.Join(", ", detection.EngravedIndexes.Order().Select(index => index + 1))}]"
                + (typeText.Length > 0 ? $"（{typeText}）" : string.Empty));
        }
        else if (detection.BorderlineConfidences.Count > 0)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店刻印角标检测: 未发现达到阈值（{threshold}）的角标，但有{detection.BorderlineConfidences.Count}件落在边界区间"
                + $"（{floor}~{threshold}），这几件进详情页用描述判定，其余商品跳过");
        }
        else
        {
            LogShopDecision(page, logDetails, "德朗商店刻印角标检测: 未发现任何角标，本货架没有刻印装备，跳过全部商品");
        }

        if (typeCandidates.Count == 1)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店刻印角标检测: 目标刻印只能来自「{ChaosEngravingLogic.TypeLabel(typeCandidates.Single())}」，只点开该类型的角标装备；角标类型不确定的仍会点开详情页确认");
        }
        else if (typeCandidates.Count == 2)
        {
            LogShopDecision(page, logDetails, "德朗商店刻印角标检测: 目标刻印光/暗刻印都可能出现，不按角标类型过滤");
        }
        else if (keywords.Count > 0)
        {
            LogShopDecision(page, logDetails, "德朗商店刻印角标检测: 目标刻印关键词无法归类到光/暗刻印，不按角标类型过滤，保持点开全部角标装备");
        }
    }

    /// <summary>
    /// Python handle_shop (utils.py:5622-5697)：刻印模式下（是装备且 ⚙「刷装备刻印」开启）逐件预筛选；
    /// 返回 false 表示跳过这件商品。
    /// </summary>
    private static bool PassesShopEngravingFilter(
        ChaosModePage page,
        int index,
        string itemName,
        int price,
        int currentCredit,
        int engravingCreditFloor,
        ChaosShopBadgeDetection detection,
        IReadOnlySet<string> typeCandidates,
        IReadOnlyList<(string Name, string Description, IReadOnlyList<string> TargetNames)> slotStates,
        IReadOnlyList<string> keywords,
        bool logDetails)
    {
        var threshold = ChaosEngravingLogic.BadgeThreshold.ToString("0.00", CultureInfo.InvariantCulture);
        var floor = ChaosEngravingLogic.BadgeBorderlineFloor.ToString("0.00", CultureInfo.InvariantCulture);

        // utils.py:5625：信用点没到购买下限，购买页必然取消，这里就不点开。
        if (currentCredit < engravingCreditFloor)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店: 装备「{itemName}」价格{price}，当前信用点{currentCredit}未达到刷装备刻印下限{engravingCreditFloor}，购买必被取消，跳过该装备");
            return false;
        }

        // utils.py:5637：没有角标的装备不点开；例外是「只差目标名」的装备位，以及分数落在边界区间的。
        if (!detection.EngravedIndexes.Contains(index))
        {
            var nameOnlySlot = ChaosEngravingLogic.NameOnlyCandidateSlot(itemName, slotStates, keywords);
            if (nameOnlySlot is null)
            {
                if (!detection.BorderlineConfidences.TryGetValue(index, out var borderline))
                {
                    LogShopDecision(page, logDetails, $"德朗商店: 装备「{itemName}」未检测到刻印角标，不是刻印装备，跳过");
                    return false;
                }

                LogShopDecision(
                    page,
                    logDetails,
                    $"德朗商店: 装备「{itemName}」角标置信度={borderline.ToString("0.00", CultureInfo.InvariantCulture)} 落在边界区间"
                    + $"（{floor}~{threshold}），无法确认是否自带刻印，进详情页用描述判定");
            }
            else
            {
                LogShopDecision(
                    page,
                    logDetails,
                    $"德朗商店: 装备「{itemName}」未检测到刻印角标，但{nameOnlySlot + 1}号位刻印已达标、只差目标名，点开详情页确认");
            }
        }

        // utils.py:5669：目标刻印只可能来自一类，而角标确定是另一类 → 跳过；类型不确定的照常点开。
        if (detection.EngravedIndexes.Contains(index) && typeCandidates.Count == 1)
        {
            var allowedType = typeCandidates.Single();
            if (detection.TypeUncertainIndexes.Contains(index))
            {
                LogShopDecision(page, logDetails, $"德朗商店: 装备「{itemName}」光/暗刻印角标分数接近，无法确定角标类型，进详情页用描述判定");
            }
            else if (detection.BadgeTypes.TryGetValue(index, out var badgeType)
                     && !string.Equals(badgeType, allowedType, StringComparison.Ordinal))
            {
                LogShopDecision(
                    page,
                    logDetails,
                    $"德朗商店: 装备「{itemName}」角标是「{ChaosEngravingLogic.TypeLabel(badgeType)}」，目标刻印只可能来自「{ChaosEngravingLogic.TypeLabel(allowedType)}」，不会出目标刻印，跳过");
                return false;
            }
        }

        // utils.py:5692
        if (IsShopEngravingRejected(page, itemName))
        {
            LogShopDecision(page, logDetails, $"德朗商店: 装备「{itemName}」本次货架周期内已判定不满足刻印进展，跳过，继续检查下一个商品");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Python handle_shop (utils.py:5804-5893)：开启 ⚙「刷装备刻印」时，免费刷新之后的收尾——
    /// 剩余次数 ≤ 0 不刷新；信用点超过 ⚙「刷装备刻印信用点下限」且付得起才付费刷新；刷新不了再做推迟的删卡；
    /// 都做不了就把 Shop 清为 false 并返回 false（交给「离开」）。
    /// </summary>
    private static async ValueTask<bool> HandleEngravingShopTailAsync(
        ChaosModePage page,
        OcrTextLine? removalEntry,
        bool deferRemoveCard,
        bool logDetails,
        CancellationToken cancellationToken)
    {
        var refreshBoxes = FindOcrBoxes(page, ShopEngravingRefreshRegion)
            .Where(line => line.Text.Trim().Length > 0)
            .ToArray();
        OcrTextLine? remainingBox = null;
        (int Remaining, int Total)? remaining = null;
        foreach (var line in refreshBoxes)
        {
            var match = Regex.Match(line.Text, @"(\d+)\s*/\s*(\d+)");
            if (match.Success
                && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var left)
                && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
            {
                remainingBox = line;
                remaining = (left, total);
                break;
            }
        }

        // 费用只取整段都是数字的文字：「0/3」里的 0 不能当费用。
        var paidRefreshBox = refreshBoxes.FirstOrDefault(line => Regex.IsMatch(line.Text.Trim(), @"^\d+$"));
        if (remaining is { } counts && counts.Remaining <= 0)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店剩余刷新次数为{counts.Remaining}/{counts.Total}，刷新按钮已变灰，不刷新商店");
        }
        else if (paidRefreshBox is not null)
        {
            var refreshCost = ParseDiscountedPrice(paidRefreshBox.Text.Trim());
            var currentCredit = GetCurrentCredit(page);
            var creditFloor = EngravingCreditFloor(page);
            if (currentCredit > creditFloor
                && refreshCost is > 0
                && currentCredit >= refreshCost.Value)
            {
                // 有意差异（与未开刷装备刻印的付费刷新一致）：剩余次数被误读时 Python 会一直点灰色按钮，
                // 这里每个节点最多付费刷新 MaxShopPaidRefreshesSafety 次。
                if (page.State.ShopPaidRefreshCount >= MaxShopPaidRefreshesSafety)
                {
                    LogShopDecision(
                        page,
                        logDetails,
                        $"德朗商店本节点已付费刷新{page.State.ShopPaidRefreshCount}次，达到安全上限{MaxShopPaidRefreshesSafety}次，不再刷新");
                }
                else
                {
                    page.State.ShopPaidRefreshCount++;
                    page.State.ResetShopShelfAfterRefresh();
                    await ClickTextAsync(
                            page,
                            remainingBox ?? paidRefreshBox,
                            $"德朗商店没有符合要求的装备，刷装备刻印模式下当前信用点{currentCredit}高于下限{creditFloor}，花费{refreshCost}信用点刷新商店",
                            cancellationToken)
                        .ConfigureAwait(false);
                    page.State.ClearShopEngravingRejected();
                    return true;
                }
            }
            else
            {
                LogShopDecision(
                    page,
                    logDetails,
                    $"德朗商店没有符合要求的装备，但当前信用点{currentCredit}不满足花费刷新条件（需求下限{creditFloor}，刷新费用{refreshCost?.ToString(CultureInfo.InvariantCulture) ?? "None"}），不刷新");
            }
        }

        // utils.py:5874：刻印模式下删卡优先级最低（找刻印装备 → 免费/付费刷新 → 删卡）。
        if (deferRemoveCard
            && removalEntry is not null
            && !ShopRemovalDisabledByProMode(page)
            && await TryRemoveShopCardAsync(page, removalEntry, logDetails, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // utils.py:5886：本次商店逛完，清 shop 标记，避免营地页再次点进商店。
        page.State.Shop = false;
        LogShopDecision(page, logDetails, "德朗商店已无可执行操作，标记 node_status['shop']=False，本次商店流程结束");
        return false;
    }

    // ------------------------------------------------------------------ 刻印专业模式检查点 (utils.py:4375-4551)

    /// <summary>Python _target_equipment_snapshot (utils.py:4375)：三个装备位当前名称/描述与生效优先级的达标判定。</summary>
    private static (bool Completed, IReadOnlyList<string> Missing) TargetEquipmentSnapshot(ChaosModePage page)
    {
        var states = new List<(string Name, string Description)>(3);
        var targetNames = new List<IReadOnlyList<string>>(3);
        for (var slot = 0; slot < 3; slot++)
        {
            var (name, _) = CurrentEquipmentForSlot(page, slot);
            var description = slot < page.State.EquipmentDescriptions.Count
                ? page.State.EquipmentDescriptions[slot]
                : string.Empty;
            states.Add((name, description ?? string.Empty));
            targetNames.Add(EffectiveEquipmentPriority(page, slot));
        }

        return ChaosEngravingLogic.SlotsAllCompleted(states, targetNames, EngravingKeywords(page));
    }

    /// <summary>
    /// Python _find_run_exit_box (utils.py:4337)：右上角含「退出」/「逃脱」/「撤退」的文字；
    /// 找不到就回退固定坐标 (0.959, 0.050)（所以正常总能给出点击位置）。
    /// </summary>
    private static RelativePoint FindRunExitPoint(ChaosModePage page)
    {
        var escapeForms = GameText(page, "逃脱");
        var line = FindOcrBoxes(page, RunExitRegion).FirstOrDefault(candidate =>
            candidate.Text.Contains("退出", StringComparison.Ordinal)
            || escapeForms.Any(form => candidate.Text.Contains(form, StringComparison.Ordinal))
            || candidate.Text.Contains("撤退", StringComparison.Ordinal));
        if (line is not null)
        {
            return new RelativePoint(
                (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
                (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height);
        }

        page.Context.LogInfo(
            $"右上角未识别到「退出」文本，回退到固定坐标({RunExitFallbackPoint.X:0.000}, {RunExitFallbackPoint.Y:0.000})点击「退出」");
        return RunExitFallbackPoint;
    }

    /// <summary>点「退出」并下发逃脱指令（C# 的 escape 路由没有指令时会点「取消」）。</summary>
    private static async ValueTask ClickProModeExitAsync(
        ChaosModePage page,
        RelativePoint exitPoint,
        string message,
        CancellationToken cancellationToken)
    {
        await ClickPointAsync(page, exitPoint, message, cancellationToken).ConfigureAwait(false);
        if (!page.State.LastClickBlocked && !page.Commands.HasPendingEscape)
        {
            page.Commands.Dispatch(new EscapeCommand("刻印专业模式不达标", DateTimeOffset.UtcNow));
        }
    }

    /// <summary>
    /// Python _maybe_escape_for_engraving_pro_mode (utils.py:4466)：⚙「刻印专业模式」和 ⚙「刷装备刻印」都开启、
    /// 第二层路线页只剩关底Boss时检查目标主战员三个装备位：达标停止任务（不进Boss），不达标点「退出」逃脱重开，
    /// 找不到「退出」暂停等人工。返回 true 表示本帧路线页已处理，调用方不能再点进Boss。
    /// </summary>
    private static async ValueTask<bool> MaybeEscapeForEngravingProModeAsync(
        ChaosModePage page,
        bool isFinalBoss,
        CancellationToken cancellationToken)
    {
        if (!IsEngravingProModeEnabled(page) || !IsEquipmentEngravingEnabled(page))
        {
            return false;
        }

        var state = page.State;
        var layerIndex = state.PassFinalBossCount;
        if (!ChaosEngravingLogic.IsProModeEscapeCheckPoint(layerIndex, isFinalBoss))
        {
            return false;
        }

        var checkPoint = $"第二个Boss房间前@第{layerIndex + 1}层";
        // utils.py:4507：之前已暂停等人工，一直占住本帧。
        if (state.ProModeReviewPaused == checkPoint)
        {
            return true;
        }

        if (state.ProModeEscapeChecked == checkPoint)
        {
            return await HoldProModeCheckPointAsync(page, checkPoint, cancellationToken).ConfigureAwait(false);
        }

        state.ProModeEscapeChecked = checkPoint;
        var (completed, missing) = TargetEquipmentSnapshot(page);
        // 达标时不去找「退出」：既不点退出，也不点进入Boss。C# 的 FindRunExitPoint 总有固定坐标兜底。
        RelativePoint? exitPoint = completed ? null : FindRunExitPoint(page);
        var action = ChaosEngravingLogic.DecideProModeCheckPointAction(completed, exitPoint is not null);
        state.ProModeCheckAction = action;
        switch (action)
        {
            case ChaosProModeCheckPointAction.StopForReview:
            {
                var reason = $"刻印专业模式: 检查点[{checkPoint}]三个装备位均已达标，已刷出指定存档，停止程序";
                page.Context.LogInfo(reason, "activity");
                page.Context.RequestStop(reason);
                return true;
            }
            case ChaosProModeCheckPointAction.Escape:
                state.ProModeExitClicks = 1;
                state.ProModeExitClickedAt = ResolveOperationTimestamp(page);
                await ClickProModeExitAsync(
                        page,
                        exitPoint!.Value,
                        $"刻印专业模式: 检查点[{checkPoint}]未达标（{string.Join("；", missing)}），点击退出并逃脱，重开一局",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            default:
            {
                // PAUSE_NO_EXIT：兜底（C# 的退出位置有固定坐标，正常走不到）；暂停并占住本帧。
                state.ProModeReviewPaused = checkPoint;
                var reason = $"刻印专业模式: 检查点[{checkPoint}]未达标（{string.Join("；", missing)}），且未找到「退出」按钮，暂停程序等待人工处理";
                page.Context.LogInfo(reason, "warning");
                page.Context.RequestPause(reason);
                return true;
            }
        }
    }

    /// <summary>
    /// Python _hold_pro_mode_check_point (utils.py:4417)：同一检查点已判定过，继续占住路线页、绝不进入最终Boss。
    /// 达标（已停止）直接占住；不达标时：逃脱确认已出现就点「逃脱」；离上次点「退出」不到 3 秒等待；
    /// 否则补点「退出」（连同第一次最多 3 次）；次数用完仍未离开就暂停等人工。始终返回 true。
    /// </summary>
    private static async ValueTask<bool> HoldProModeCheckPointAsync(
        ChaosModePage page,
        string checkPoint,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        if (state.ProModeCheckAction != ChaosProModeCheckPointAction.Escape)
        {
            return true;
        }

        // utils.py:4433 handle_escape：右下角出现「逃脱」就点。C# 的 escape 路由需要逃脱指令，没有就补发。
        if (HasTextAtPoint(page, 0.952, 0.928, "逃脱") || HasTextAtPoint(page, 0.952, 0.928, "脱逃"))
        {
            if (!page.Commands.HasPendingEscape)
            {
                page.Commands.Dispatch(new EscapeCommand("刻印专业模式不达标", DateTimeOffset.UtcNow));
            }

            if (await HandleEscapeAsync(page, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        var clicks = state.ProModeExitClicks <= 0 ? 1 : state.ProModeExitClicks;
        var now = ResolveOperationTimestamp(page);
        if (now - state.ProModeExitClickedAt < ProModeExitRetryInterval)
        {
            return true;
        }

        if (clicks < ProModeExitRetryLimit)
        {
            var exitPoint = FindRunExitPoint(page);
            state.ProModeExitClicks = clicks + 1;
            state.ProModeExitClickedAt = now;
            await ClickProModeExitAsync(
                    page,
                    exitPoint,
                    $"刻印专业模式: 检查点[{checkPoint}]已点击「退出」但仍停在最终Boss前，第{clicks + 1}次补点「退出」",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        state.ProModeReviewPaused = checkPoint;
        var reason = $"刻印专业模式: 检查点[{checkPoint}]已点击「退出」{clicks}次仍未离开最终Boss前的路线页面，暂停程序等待人工处理";
        page.Context.LogInfo(reason, "warning");
        page.Context.RequestPause(reason);
        return true;
    }
}
