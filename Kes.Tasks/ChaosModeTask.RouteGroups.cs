namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>
    /// A menu action whose next page is known. Only rules verified against the branch log
    /// belong here; everything else stays unrestricted.
    /// </summary>
    private sealed record RouteGroupRule(
        string ActionKeyword,
        string[] AllowedRoutes,
        int FrameLimit = 2);

    private static readonly RouteGroupRule[] RouteGroupRules =
    [
        // 12 rests on the rest screen produced shared-confirmation 11 times.
        new("点击休息", ["shared-confirmation", "rest"]),

        // Confirmed in game: 点击冥想 → 中间确认弹窗 → 确认 → 冥想的闪光选择画面.
        // The window is wider because the confirmation click sits between the two pages.
        new("点击冥想", ["shared-confirmation", "reflash", "select-card"], FrameLimit: 4),

        // Confirmed in game: 商店购买装备 → 分配页面 → 点击购买.
        new("点击查看", ["card-assign", "equipment"]),

        // 实机 2026-12-29 23:08 / 23:13：复制主战员确认后先闪过一个「获得奖励」过渡页，再自动进复制选卡页。
        // 23:13 obtain-reward 在过渡页上点了两次「领取」，复制选卡页被跳过；这几帧只等复制选卡页。
        new("复制主战员确认", ["copy-card-choice", "copy-member"], FrameLimit: 5),

        // 安装装备确认之后只会回到上一层或进入下一流程，不会再出现另一个装备选择页。
        new(
            "安装装备确认",
            ["equipment", "obtain-reward", "settlement", "shop", "route-selection", "boss-equipment-reward"],
            FrameLimit: 3)
    ];

    /// <summary>Routes that stay available while a group is armed (safety valves).</summary>
    private static readonly string[] RouteGroupAlwaysAllowed = ["close-page", "close-button"];

    private static void ArmRouteGroup(ChaosModePage page, string actionMessage)
    {
        foreach (var rule in RouteGroupRules)
        {
            if (!actionMessage.Contains(rule.ActionKeyword, StringComparison.Ordinal))
            {
                continue;
            }

            page.State.RouteGroupAllowedRoutes = [.. rule.AllowedRoutes];
            page.State.RouteGroupArmedFrameSequence = page.FrameSequence;
            page.State.RouteGroupKeyword = rule.ActionKeyword;
            page.State.RouteGroupFrameLimit = rule.FrameLimit;
            page.Context.LogDebug(
                $"[route-group] 动作「{rule.ActionKeyword}」已登记，接下来 {rule.FrameLimit} 帧只允许 "
                + $"{(rule.AllowedRoutes.Length == 0 ? "全部" : string.Join("、", rule.AllowedRoutes))}。");
            return;
        }
    }

    /// <summary>
    /// 战利品页点「获得」之前，用列表内容预测下一步：出现「未发现的闪光」说明会进闪光页，
    /// 出现「装备」说明会进装备页，出现「卡牌复制/记忆残片」说明会进复制页。
    /// </summary>
    private static void ArmLootRouteGroup(ChaosModePage page)
    {
        var rows = page.Recognized.Lines
            .Where(line => line.Region.X >= page.Frame.Width * 0.78
                           && line.Region.Y >= page.Frame.Height * 0.18
                           && line.Region.Y <= page.Frame.Height * 0.68)
            .Select(line => line.Text)
            .ToArray();
        if (rows.Length == 0)
        {
            return;
        }

        var allowed = new List<string>
        {
            "route-selection",
            "obtain-reward",
            "settlement",
            "battle-auto-check",
            // 批次 W2（实机 2026-12-28 23:38）：最终 Boss 的战利品领取后会出现「战斗结束 / 保留材料」页，
            // 接着是「选择保留材料」页；两页都不在下面按列表内容预测的路由里，不放行就会被挡掉。
            BattleEndKeepMaterialRouteId,
            "keep-material-event"
        };
        if (rows.Any(text => text.Contains("闪光", StringComparison.Ordinal)
                             || text.Contains("閃光", StringComparison.Ordinal)))
        {
            allowed.AddRange(["flash", "reflash", "select-card", "flash-effect"]);
        }

        if (rows.Any(text => text.Contains("装备", StringComparison.Ordinal)
                             || text.Contains("裝備", StringComparison.Ordinal)))
        {
            allowed.AddRange(["equipment", "boss-equipment-reward", "card-assign"]);
        }

        if (rows.Any(text => text.Contains("卡牌复制", StringComparison.Ordinal)
                             || text.Contains("記憶殘片", StringComparison.Ordinal)
                             || text.Contains("记忆残片", StringComparison.Ordinal)))
        {
            allowed.AddRange(["copy-card-choice", "copy-member"]);
        }

        page.State.RouteGroupAllowedRoutes = allowed;
        page.State.RouteGroupArmedFrameSequence = page.FrameSequence;
        page.State.RouteGroupKeyword = "获得战利品";
        page.State.RouteGroupFrameLimit = 3;
        page.Context.LogDebug(
            $"[route-group] 战利品页内容=[{string.Join("、", rows)}]，"
            + $"获得后 3 帧只允许 {(allowed.Count == 0 ? "全部" : string.Join("、", allowed))}。");
    }

    private static bool IsRouteAllowedByRouteGroup(ChaosModePage page, string routeId)
    {
        var state = page.State;
        if (state.RouteGroupAllowedRoutes.Count == 0)
        {
            return true;
        }

        if (page.FrameSequence - state.RouteGroupArmedFrameSequence > state.RouteGroupFrameLimit)
        {
            state.RouteGroupAllowedRoutes = [];
            state.RouteGroupKeyword = string.Empty;
            return true;
        }

        if (state.RouteGroupAllowedRoutes.Contains(routeId, StringComparer.Ordinal)
            || RouteGroupAlwaysAllowed.Contains(routeId, StringComparer.Ordinal))
        {
            return true;
        }

        page.Context.LogInfo(
            $"[route-group] 路由组外：{routeId}（动作={state.RouteGroupKeyword}），本帧不执行。",
            "analysis");
        return false;
    }
}
