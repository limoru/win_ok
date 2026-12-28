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
