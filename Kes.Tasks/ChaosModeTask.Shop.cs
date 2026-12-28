using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 德朗商店（Python handle_shop, utils.py:5402）的辅助步骤：付费刷新、删卡费用小区域重读、删卡计数。
/// 处理器本身在 <c>ChaosModeTask.ShopRest.cs</c> 的 <c>HandleShopAsync</c>。
/// </summary>
public sealed partial class ChaosModeTask
{
    /// <summary>未开启刷装备刻印时的剩余刷新次数区域 (utils.py:5900)。</summary>
    private static readonly RelativeRegion ShopRefreshCountRegion = new(0.045, 0.912, 0.115, 0.952);

    /// <summary>未开启刷装备刻印时的付费刷新价格区域 (utils.py:5930)。</summary>
    private static readonly RelativeRegion ShopRefreshPriceRegion = new(0.160, 0.915, 0.220, 0.950);

    /// <summary>删卡费用 (0.724, 0.319) 周围的小区域，只用于整帧读不出时的原尺寸重识别。</summary>
    private static readonly RelativeRegion ShopRemovalCostRegion = new(0.680, 0.290, 0.770, 0.350);

    /// <summary>
    /// Python handle_shop 未开启刷装备刻印时的付费刷新 (utils.py:5895-5956)。点了刷新返回 true；
    /// 返回 false 时由 HandleShopAsync 收尾（交给后面的「离开」）。
    /// </summary>
    private static async ValueTask<bool> TryPaidRefreshShopAsync(
        ChaosModePage page,
        int currentCredit,
        bool logDetails,
        CancellationToken cancellationToken)
    {
        // utils.py:5897-5908：剩余次数文字按 x 从左到右拼起来，匹配「数字/数字」。
        var countText = string.Concat(
            FindOcrBoxes(page, ShopRefreshCountRegion)
                .OrderBy(line => line.Region.X)
                .Select(line => line.Text.Trim()));
        if (!ChaosShopLogic.TryParseRefreshCount(countText, out var remaining, out _))
        {
            LogShopDecision(page, logDetails, $"德朗商店未识别到刷新次数（识别值「{countText}」），不付费刷新");
            return false;
        }

        // utils.py:5910
        if (remaining <= 0)
        {
            LogShopDecision(page, logDetails, $"德朗商店付费刷新次数已用完（{countText}），不再刷新");
            return false;
        }

        // utils.py:5916-5926：Python「商店刷新信用点阈值」= C#「商店付费刷新信用点下限」，不是整数时按默认 300。
        var threshold = page.Context.GetTaskConfig(
            ChaosShopLogic.PaidRefreshCreditThresholdKey,
            ChaosShopLogic.DefaultPaidRefreshCreditThreshold);
        // 有意差异：C# 原有约定 0 = 只用免费刷新（Python 填 0 表示信用点大于 0 就付费刷新）。
        if (threshold <= 0)
        {
            LogShopDecision(page, logDetails, "「商店付费刷新信用点下限」为 0，只使用免费刷新，不付费刷新");
            return false;
        }

        if (currentCredit <= threshold)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店免费刷新已用完，当前信用点{currentCredit}未超过阈值{threshold}，不付费刷新");
            return false;
        }

        // 有意差异：剩余次数被误读时 Python 会一直点灰色按钮，这里每个节点最多付费刷新 20 次。
        if (page.State.ShopPaidRefreshCount >= MaxShopPaidRefreshesSafety)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店本节点已付费刷新{page.State.ShopPaidRefreshCount}次，达到安全上限{MaxShopPaidRefreshesSafety}次，不再刷新");
            return false;
        }

        // utils.py:5928-5937：价格区域里第一个去掉空白后整段都是数字的文字。
        OcrTextLine? priceLine = null;
        int? refreshPrice = null;
        foreach (var line in FindOcrBoxes(page, ShopRefreshPriceRegion))
        {
            refreshPrice = ChaosShopLogic.ParseAllDigits(line.Text.Trim());
            if (refreshPrice is not null)
            {
                priceLine = line;
                break;
            }
        }

        if (priceLine is null || refreshPrice is null)
        {
            LogShopDecision(page, logDetails, "德朗商店免费刷新已用完，未识别到刷新价格，不付费刷新");
            return false;
        }

        // utils.py:5940
        if (refreshPrice.Value > currentCredit)
        {
            LogShopDecision(
                page,
                logDetails,
                $"德朗商店付费刷新需{refreshPrice}信用点，当前{currentCredit}，不足，不刷新");
            return false;
        }

        // utils.py:5951-5956
        page.State.ShopPaidRefreshCount++;
        page.State.ResetShopShelfAfterRefresh();
        await ClickTextAsync(
                page,
                priceLine,
                $"德朗商店免费刷新已用完，当前信用点{currentCredit}超过阈值{threshold}，付费刷新需{refreshPrice}信用点，点击刷新",
                cancellationToken)
            .ConfigureAwait(false);
        // utils.py:5955 _clear_shop_engraving_rejected：货架刷新后清空刻印拒绝记录。
        page.State.ClearShopEngravingRejected();
        return true;
    }

    /// <summary>
    /// 有意差异：删卡费用整帧读不出纯数字时，对同一帧 (0.724, 0.319) 周围原尺寸重识别一次
    /// （BRIEF 允许的小数字兜底）；仍按 Python 规则取包含该点、整段是数字的文字。
    /// </summary>
    private static int? ReadShopRemovalCostFromSmallRegion(ChaosModePage page)
    {
        var zoomed = RecognizeSmallRegion(page, ShopRemovalCostRegion, scale: 2);
        if (zoomed.Count == 0)
        {
            return null;
        }

        var line = ChaosShopLogic.FindLineAtPoint(zoomed, page.Frame.Width, page.Frame.Height, 0.724, 0.319);
        var cost = ChaosShopLogic.ParseAllDigits(line?.Text.Trim());
        if (cost is not null)
        {
            page.Context.LogDebug($"[shop] 删卡费用整帧未识别，小区域识别成功：{cost}。");
        }

        return cost;
    }

    // Python _consume_pending_shop_removal + _record_removed_cards (utils.py:380、393)，
    // 以及调用方随后的 task._pending_removed_card_count = 0（utils.py:3939、3970）。
    private static void RecordRemovedCards(ChaosModePage page, int count)
    {
        var fromShop = page.State.PendingShopRemoval;
        page.State.PendingShopRemoval = false;
        var removed = Math.Max(1, count);
        page.State.RemovedCardCount += removed;
        var message = $"本局移除卡牌数量增加{removed}，当前共{page.State.RemovedCardCount}张";
        if (fromShop)
        {
            page.State.ShopRemovedCardCount += removed;
            message += $"（其中商店删卡{page.State.ShopRemovedCardCount}张）";
        }

        page.Context.LogInfo(message, "activity");
        // 批次 R：删的是列表里的卡就记到卡名下（ChaosModeTask.CardRemoval.cs），之后清掉待确认的卡名。
        CreditRemovedListCards(page, removed);
        page.State.ClearPendingRemoval();
    }

    /// <summary>商店的判断日志：页面状态变化后的第一帧写 info，同一画面后续帧只写 debug。</summary>
    private static void LogShopDecision(ChaosModePage page, bool logDetails, string message)
    {
        if (logDetails)
        {
            page.Context.LogInfo(message, "activity");
        }
        else
        {
            page.Context.LogDebug(message);
        }
    }
}
