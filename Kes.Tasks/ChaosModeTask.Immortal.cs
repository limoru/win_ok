using System.Text.RegularExpressions;
using Automation.Core.Configuration;
using Automation.Core.Dispatching;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 新地图「不朽的假说」的页面：Python utils_chaos.py「新版本「不朽的假说」新页面」一节
/// （PAGE_HANDLERS #9–#14），utils.py handle_rest 末尾的「派遣支援」入口，
/// 以及 handle_view_original 里没出目标闪光时的 _try_flash_again。
///
/// 与 Python 一致，这些路由不按「赛季内容」开关屏蔽：页面只会在该地图出现，
/// 选错赛季也不应该让新地图卡住。
/// </summary>
public sealed partial class ChaosModeTask
{
    [ChaosGameText]
    private static readonly GameTextEntry[] ImmortalHypothesisGameTexts =
    [
        new("请收藏", ["请收藏", "請收藏"]),
        new("决定", ["决定", "決定"]),
        new("采集行动", ["采集行动", "採集行動"]),
        new("选择保留材料", ["选择保留材料", "選擇保留材料"]),
        new("派遣支援", ["派遣支援"]),
        // 批次 W2：战斗结束后的战利品确认页（右下角按钮「保留材料」，左侧「战斗结束」）。
        new("保留材料", ["保留材料"]),
        new("战斗结束", ["战斗结束", "戰鬥結束"])
    ];

    /// <summary>
    /// Python 顺序：#4 路线选择(C# 10) → #8 点击屏幕关闭(C# 5) → #9–#14（这里）→ #15 提炼装备(C# 20)。
    /// 11–13 留给其他批次（12 = 卡住兜底），15 是 C# 专有的 vault-interior-action，
    /// 所以 #10–#14 用 14、16–19；#9 收藏料理用 9（排在路线选择之前：它只认「请收藏…料理」标题，
    /// 不会和路线选择页冲突）。
    /// 营地「派遣支援」入口是 Python handle_rest(#26) 的最后一个分支：排在 rest(110) 之后、
    /// close-button(120) 之前，rest 没事可做返回 false 时回落到这里，等价于 Python 的分支顺序；
    /// 单独成一条路由而不改 HandleRestAsync，避免和同时在补休息页的批次冲突。
    /// </summary>
    [ChaosFeatureRoutes("不朽的假说")]
    private static FrameRoute<ChaosModePage>[] ImmortalHypothesisFeatureRoutes() =>
    [
        Route("immortal-recipe-collect", 9,
                page => FindImmortalRecipeTitle(page) is not null,
                HandleImmortalRecipeCollectAsync),
        // 选项 → 确认 / 重新搜索 → 选项 → 确认 都是同一页面上的连续步骤；Python 每帧重新判断，
        // 不做“同一路由动作去重”，否则每一步都要多等几帧。
        Route("gather-action", 14, IsGatherActionPage, HandleGatherActionAsync,
                useActionBoundary: false),
        // 冷却中这条路由不匹配，事件页交给后面的处理器（Python 冷却中返回 False）。
        Route("special-marker-event", 16,
                page => FindSpecialMarker(page) is not null,
                HandleSpecialMarkerEventAsync,
                useActionBoundary: false),
        Route("keep-material-event", 17, IsKeepMaterialEventPage, HandleKeepMaterialEventAsync,
                useActionBoundary: false),
        // 批次 W2（实机 2026-12-28 23:38，Python 没有）：最终 Boss 战斗结束后的战利品确认页，
        // 左侧「战斗结束」、右下角橙色「保留材料」。排在「获得奖励」(390) 之后；点完进入「选择保留材料」页（上一条路由）。
        Route(BattleEndKeepMaterialRouteId, 391, IsBattleEndKeepMaterialPage, HandleBattleEndKeepMaterialAsync),
        Route("dispatch-support", 18, IsDispatchSupportPage, HandleDispatchSupportAsync,
                useActionBoundary: false),
        Route("flash-again-confirm", 19, IsFlashAgainConfirmDialog, HandleFlashAgainConfirmAsync),
        // 实机 2026-12-29 22:34 / 23:08：刚点了德朗商店入口、商店页还没出来的那一帧不能点「派遣支援」
        // （和 leave / close-button 一样受商店入口过渡守卫），否则商店入口被打断、白等 10 秒。
        Route("camp-dispatch-support", 118,
                page => !IsShopEntryTransitionPending(page) && FindCampDispatchSupportEntry(page) is not null,
                HandleCampDispatchSupportEntryAsync)
    ];

    // ── 模板搜索区域 ───────────────────────────────────────────────────────
    // Python find_one 不传 box 时只在 coco 标注位置附近找（config.py default_*_variance = 0.002）。
    // C# 不传区域就是整屏，所以这里按 coco 标注框外扩 0.02 限定，与 Python 的“标注位置附近”一致。
    private static readonly RelativeRegion RecipeDecideButtonRegion = new(0.783, 0.876, 0.999, 0.987);
    private static readonly RelativeRegion KeepMaterialDecideButtonRegion = new(0.791, 0.884, 0.996, 0.979);
    private static readonly RelativeRegion KeepMaterialAutoSelectRegion = new(0.436, 0.881, 0.621, 0.982);
    private static readonly RelativeRegion DispatchConfirmSelectedRegion = new(0.785, 0.881, 0.997, 0.980);
    private static readonly RelativeRegion FlashAgainConfirmRegion = new(0.485, 0.561, 0.839, 0.701);
    private static readonly RelativeRegion FlashAgainButtonRegion = new(0.789, 0.867, 0.948, 0.992);

    /// <summary>Python handle_rest：dispatch_support_entry 在 box_of_screen(0.75, 0.84, 1.0, 0.99) 内找。</summary>
    private static readonly RelativeRegion CampDispatchEntryRegion = new(0.75, 0.84, 1.0, 0.99);

    private static readonly RelativeRegion ImmortalFullScreenRegion = new(0, 0, 1, 1);
    private static readonly RelativeRegion GatherActionTitleRegion = new(0.34, 0.06, 0.66, 0.18);
    private static readonly RelativeRegion KeepMaterialTitleRegion = new(0.30, 0.06, 0.70, 0.18);

    /// <summary>Python SPECIAL_MARKER_THRESHOLD：图标位置实测 0.87–1.00，其他位置最高 0.56。</summary>
    internal const double SpecialMarkerThreshold = 0.7;

    /// <summary>Python SPECIAL_MARKER_COOLDOWN_SECONDS。</summary>
    internal static readonly TimeSpan SpecialMarkerCooldown = TimeSpan.FromSeconds(1.5);

    private static readonly string[] SpecialMarkerFeatureNames = ["special_marker", "special_marker_2"];

    /// <summary>
    /// 有意差异（Python 缺陷 3）：flash_again_confirm 只是弹窗右下的橙色「确认」，Python 把它排在
    /// 提炼装备、中心确认之前，任何同位置的橙色确认都会被它点掉。C# 只在刚点过「再次闪光」
    /// 的这段时间内，或弹窗文字带「信用…闪光」时才认这个模板。
    /// </summary>
    internal static readonly TimeSpan FlashAgainConfirmWindow = TimeSpan.FromSeconds(10);

    /// <summary>派遣支援每列「重新搜索」的次数上限；计数文字读不出“x/N”时按 N=2（实机截图为 2/2）。</summary>
    internal const int DispatchResearchDefaultLimit = 2;

    private static readonly Regex ImmortalKeywordSeparator = new(@"[,，、;；\n]+", RegexOptions.CultureInvariant);
    private static readonly Regex ImmortalWhitespace = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex DispatchResearchCountPattern = new(@"^(\d+)[/／](\d+)", RegexOptions.CultureInvariant);
    private static readonly Regex PureDigits = new(@"^\d+$", RegexOptions.CultureInvariant);

    // ── #9 收藏料理 ───────────────────────────────────────────────────────

    // Python find_text(task, r"请收藏.*料理")：整屏任意一行文字里「请收藏」之后出现「料理」。
    private static OcrTextLine? FindImmortalRecipeTitle(ChaosModePage page)
    {
        var prefixes = GameText(page, "请收藏");
        return page.Recognized.Lines.FirstOrDefault(line => prefixes.Any(prefix =>
        {
            var index = line.Text.IndexOf(prefix, StringComparison.Ordinal);
            return index >= 0
                   && line.Text.IndexOf("料理", index + prefix.Length, StringComparison.Ordinal) >= 0;
        }));
    }

    // Python handle_immortal_recipe_collect (utils_chaos.py:1551)
    private static async ValueTask<bool> HandleImmortalRecipeCollectAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (FindImmortalRecipeTitle(page) is null)
        {
            return false;
        }

        const string label = "请收藏想要制作的料理页面：直接点击决定";
        var decideFeature = FindFeatureOne(page, "recipe_decide_button", RecipeDecideButtonRegion);
        if (decideFeature is not null)
        {
            await ClickFeatureAsync(page, decideFeature, label, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var decideText = FindTextAnywhere(page, GameText(page, "决定"));
        if (decideText is null)
        {
            if (page.State.ShouldLogState("immortal-recipe-no-decide", page.Observation.StateKey.Value))
            {
                page.Context.LogInfo("请收藏想要制作的料理页面：未找到「决定」按钮", "warning");
            }

            return false;
        }

        await ClickTextAsync(page, decideText, label, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // ── #10 采集行动 ──────────────────────────────────────────────────────

    private static bool IsGatherActionPage(ChaosModePage page)
        => RegionContainsGameText(page, GatherActionTitleRegion, "采集行动");

    // Python handle_gather_action (utils_chaos.py:1568)
    private static async ValueTask<bool> HandleGatherActionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsGatherActionPage(page))
        {
            return false;
        }

        var confirm = FindImmortalBottomRightConfirm(page);
        if (confirm is not null && IsButtonActive(page.Frame, confirm))
        {
            await ClickTextAsync(page, confirm, "采集行动：确认按钮已激活，点击确认", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var options = page.Recognized.Lines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text)
                           && new RelativeRegion(0.10, 0.64, 0.90, 0.73)
                               .Contains(line, page.Frame.Width, page.Frame.Height))
            .ToArray();
        if (options.Length == 0)
        {
            return false;
        }

        var keywords = ReadImmortalKeywords(page.Context.Config, ChaosModeConfigSchema.GatherActionOptionsKey);
        var (chosen, keyword) = ChooseImmortalOption(options, keywords);
        string label;
        if (chosen is null)
        {
            chosen = options[Random.Shared.Next(options.Length)];
            label = $"采集行动：未命中配置选项，随机选择「{chosen.Text}」";
        }
        else
        {
            label = $"采集行动：命中配置选项「{keyword}」→「{chosen.Text}」";
        }

        await ClickTextAsync(page, chosen, label, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // ── #11 特殊标记 ──────────────────────────────────────────────────────

    private static bool IsSpecialMarkerCoolingDown(ChaosModePage page)
        => page.State.SpecialMarkerClickedAt != default
           && ResolveOperationTimestamp(page) - page.State.SpecialMarkerClickedAt < SpecialMarkerCooldown;

    // Python 先查冷却再找图标：冷却中连模板都不搜。与 Python 一样不按地图/赛季屏蔽，
    // 每帧（冷却外）都整屏搜两个模板；C# 共用模板匹配器整屏搜索较慢，实测见批次 D 报告。
    private static FeatureBox? FindSpecialMarker(ChaosModePage page)
    {
        if (IsSpecialMarkerCoolingDown(page))
        {
            return null;
        }

        foreach (var featureName in SpecialMarkerFeatureNames)
        {
            var marker = FindFeatureOne(page, featureName, ImmortalFullScreenRegion, SpecialMarkerThreshold);
            if (marker is not null)
            {
                return marker;
            }
        }

        return null;
    }

    // Python handle_special_marker_event (utils_chaos.py:1623)
    private static async ValueTask<bool> HandleSpecialMarkerEventAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var marker = FindSpecialMarker(page);
        if (marker is null)
        {
            return false;
        }

        page.State.SpecialMarkerClickedAt = ResolveOperationTimestamp(page);
        await ClickFeatureAsync(page, marker, "事件阶段检测到特殊标记，点击一下", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ── #12 选择保留材料 ──────────────────────────────────────────────────

    private static bool IsKeepMaterialEventPage(ChaosModePage page)
    {
        var title = RegionText(page, KeepMaterialTitleRegion).Replace(" ", string.Empty, StringComparison.Ordinal);
        return GameText(page, "选择保留材料")
            .Any(expected => title.Contains(expected, StringComparison.Ordinal));
    }

    // Python handle_keep_material_event (utils_chaos.py:1651)
    private static async ValueTask<bool> HandleKeepMaterialEventAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsKeepMaterialEventPage(page))
        {
            return false;
        }

        var decideFeature = FindFeatureOne(page, "keep_material_decide_button", KeepMaterialDecideButtonRegion);
        if (decideFeature is not null)
        {
            await ClickFeatureAsync(page, decideFeature, "选择保留材料：点击决定", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var decideText = page.Recognized.Lines.FirstOrDefault(line =>
            ContainsAny(page, line, "决定")
            && RelativeCenterX(page, line) > 0.8
            && RelativeCenterY(page, line) > 0.85
            && IsButtonActive(page.Frame, line));
        if (decideText is not null)
        {
            await ClickTextAsync(page, decideText, "选择保留材料：决定按钮已激活，点击决定", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var autoSelect = FindFeatureOne(page, "keep_material_auto_select", KeepMaterialAutoSelectRegion);
        if (autoSelect is null)
        {
            return false;
        }

        await ClickFeatureAsync(page, autoSelect, "选择保留材料：点击自动选择", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ── 战斗结束 / 保留材料（批次 W2，Python 没有） ───────────────────────────

    internal const string BattleEndKeepMaterialRouteId = "battle-end-keep-material";

    /// <summary>右下角橙色按钮「保留材料」：实机 OCR 中心 (0.929, 0.916)。</summary>
    private static readonly RelativeRegion BattleEndKeepMaterialButtonRegion = new(0.82, 0.86, 1.0, 0.98);

    /// <summary>左侧竖排「战斗结束」：实机 OCR 拆成「战斗」(0.032, 0.454)、「结束」(0.031, 0.478) 两行。</summary>
    private static readonly RelativeRegion BattleEndTitleRegion = new(0.0, 0.36, 0.10, 0.58);

    private static OcrTextLine? FindBattleEndKeepMaterialButton(ChaosModePage page)
        => FindOcrBoxes(page, BattleEndKeepMaterialButtonRegion)
            .FirstOrDefault(line => ContainsAny(page, line, "保留材料"));

    /// <summary>左侧标题区的文字按从上到下拼接（OCR 行的顺序不保证），去掉空白。</summary>
    private static bool HasBattleEndTitle(ChaosModePage page)
    {
        var text = string.Concat(FindOcrBoxes(page, BattleEndTitleRegion)
                .OrderBy(line => line.Region.Y)
                .ThenBy(line => line.Region.X)
                .Select(line => line.Text))
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        return GameText(page, "战斗结束").Any(expected => text.Contains(expected, StringComparison.Ordinal));
    }

    /// <summary>
    /// 实机 2026-12-28 23:38（截图 issues/capture-20261228-234109.png）：最终 Boss 战斗结束后的战利品确认页。
    /// 左侧「战斗结束」，右侧战利品列表（卡牌复制 / 装备 / 生命之露，各带 ✓），右下角橙色按钮「保留材料」。
    /// 「选择保留材料」路由要求标题「选择保留材料」，这一页没有标题，原来没有任何路由命中，空转 2 分半。
    /// 两个条件都要满足（右下角「保留材料」+ 左侧「战斗结束」），避免误命中别的页面。
    /// </summary>
    private static bool IsBattleEndKeepMaterialPage(ChaosModePage page)
        => FindBattleEndKeepMaterialButton(page) is not null
           && (HasBattleEndTitle(page) || HasBattleEndLootList(page))
           && !IsKeepMaterialEventPage(page);

    /// <summary>右侧战利品列表一栏（「卡牌复制」(0.890, 0.207)、「装备」、「生命之露」(0.878, 0.438)）。</summary>
    private static readonly RelativeRegion BattleEndLootListRegion = new(0.80, 0.15, 1.0, 0.60);

    private static readonly string[] BattleEndLootWords = ["复制", "複製", "装备", "裝備", "生命之", "材料"];

    /// <summary>
    /// 实机 2026-12-29 23:13：最终 Boss 的这一页 OCR 漏了左侧「战斗结束」（7 行里只有「保留材料」和右侧「朱牌复制」），
    /// 路由不命中、空转 52 秒。左侧标题没认出时，右侧战利品列表里有战利品文字也算（「卡牌复制」常被认成「朱牌复制」）。
    /// </summary>
    private static bool HasBattleEndLootList(ChaosModePage page)
        => FindOcrBoxes(page, BattleEndLootListRegion)
            .Any(line => BattleEndLootWords.Any(word => line.Text.Contains(word, StringComparison.Ordinal)));

    private static async ValueTask<bool> HandleBattleEndKeepMaterialAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var button = FindBattleEndKeepMaterialButton(page);
        if (button is null || !(HasBattleEndTitle(page) || HasBattleEndLootList(page)))
        {
            return false;
        }

        // 点 OCR 到的文字框中心；下一页是「选择保留材料」（keep-material-event：自动选择 → 决定）。
        await ClickTextAsync(page, button, "检测到战斗结束的保留材料页面，点击「保留材料」", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ── #13 派遣支援 ──────────────────────────────────────────────────────

    // 底部居中的「派遣支援」标题；营地页右下角的同名按钮（x ≥ 0.7）不算。
    private static bool IsDispatchSupportPage(ChaosModePage page)
        => page.Recognized.Lines.Any(line =>
            ContainsAny(page, line, "派遣支援")
            && RelativeCenterX(page, line) is >= 0.30 and <= 0.70
            && RelativeCenterY(page, line) >= 0.85);

    // Python handle_dispatch_support (utils_chaos.py:1682)
    private static async ValueTask<bool> HandleDispatchSupportAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsDispatchSupportPage(page))
        {
            return false;
        }

        var selectedConfirm = FindFeatureOne(page, "dispatch_confirm_selected", DispatchConfirmSelectedRegion);
        if (selectedConfirm is not null)
        {
            page.State.ResetDispatchResearchClicks();
            await ClickFeatureAsync(page, selectedConfirm, "派遣支援：已选好选项，点击确认", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var confirm = FindImmortalBottomRightConfirm(page);
        if (confirm is not null && IsButtonActive(page.Frame, confirm))
        {
            page.State.ResetDispatchResearchClicks();
            await ClickTextAsync(page, confirm, "派遣支援：确认按钮已激活，点击确认", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var options = page.Recognized.Lines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text)
                           && RelativeCenterX(page, line) is >= 0.04 and <= 0.96
                           && RelativeCenterY(page, line) is >= 0.10 and <= 0.20
                           && (double)line.Region.Width / page.Frame.Width >= 0.05)
            .OrderBy(line => line.Region.X)
            .ToArray();
        if (options.Length == 0)
        {
            return false;
        }

        var keywords = ReadImmortalKeywords(page.Context.Config, ChaosModeConfigSchema.DispatchSupportOptionsKey);
        if (keywords.Count == 0)
        {
            // 「派遣支援选项」为空：直接在当前页面三选一里选一个，不点「重新搜索」。
            var any = options[Random.Shared.Next(options.Length)];
            await ClickTextAsync(
                    page,
                    any,
                    $"派遣支援选项为空，直接选择「{any.Text}」（不刷新）",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var (chosen, keyword) = ChooseImmortalOption(options, keywords);
        if (chosen is not null)
        {
            await ClickTextAsync(
                    page,
                    chosen,
                    $"派遣支援：命中配置选项「{keyword}」→「{chosen.Text}」",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // 没有指定文字：逐列点击还有次数的「重新搜索」，全部用完仍没有则随机选一个。
        var researchButtons = page.Recognized.Lines
            .Where(line => ContainsAny(page, line, "重新搜索")
                           && RelativeCenterY(page, line) is >= 0.75 and <= 0.87)
            .OrderBy(line => line.Region.X)
            .ToArray();
        foreach (var research in researchButtons)
        {
            var column = DispatchResearchColumn(RelativeCenterX(page, research));
            var count = ReadDispatchResearchCount(page, research);
            var limit = count.Limit ?? DispatchResearchDefaultLimit;
            var clicks = page.State.GetDispatchResearchClicks(column);
            // 有意差异（Python 缺陷 1）：不再用 dispatch_research_empty 模板判断“已用完”——
            // 它对 2/2 的按钮也有 0.970 的相似度，左栏的重新搜索永远点不到。改为只看同一行的计数文字：
            // 读到「x/N」就只信它；读不出或格式不全（如 2/2 误读成 212）时，再加上本页每列已点次数的
            // 上限，避免对着用完的按钮无限点击。
            var exhausted = count.Limit is not null
                ? count.Exhausted == true
                : count.Exhausted == true || clicks >= limit;
            page.Context.LogDebug(
                $"派遣支援：第{column + 1}列「重新搜索」计数=「{count.Evidence}」，本页已点{clicks}/{limit}次，{(exhausted ? "已用完" : "可用")}。");
            if (exhausted)
            {
                continue;
            }

            await ClickTextAsync(
                    page,
                    research,
                    $"派遣支援：未命中配置选项，点击第{column + 1}列「重新搜索」",
                    cancellationToken)
                .ConfigureAwait(false);
            if (!page.State.LastClickBlocked)
            {
                page.State.IncrementDispatchResearchClicks(column);
            }

            return true;
        }

        var random = options[Random.Shared.Next(options.Length)];
        await ClickTextAsync(
                page,
                random,
                $"派遣支援：重新搜索已用完，随机选择「{random.Text}」",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static int DispatchResearchColumn(double centerX)
        => Math.Clamp((int)(centerX * 3), 0, 2);

    internal readonly record struct DispatchResearchCount(bool? Exhausted, int? Limit, string Evidence);

    /// <summary>
    /// Python：同一行（|Δy| ≤ 0.04）、按钮右侧 (x, x + 0.25] 内第一个含数字的文字，以 0 开头即用完。
    /// 整帧读不到时用同一帧裁剪放大再读一次（很小的数字整帧 OCR 容易漏）。
    /// </summary>
    private static DispatchResearchCount ReadDispatchResearchCount(ChaosModePage page, OcrTextLine research)
    {
        var centerX = RelativeCenterX(page, research);
        var centerY = RelativeCenterY(page, research);
        var countLine = page.Recognized.Lines.FirstOrDefault(line =>
            Math.Abs(RelativeCenterY(page, line) - centerY) <= 0.04
            && RelativeCenterX(page, line) > centerX
            && RelativeCenterX(page, line) <= centerX + 0.25
            && line.Text.Any(char.IsDigit));
        if (countLine is not null)
        {
            return ParseDispatchResearchCount(countLine.Text);
        }

        // OCR 把按钮整行识别成一行（「重新搜索 2/2」）时，计数就在按钮文字里。
        foreach (var keyword in GameText(page, "重新搜索"))
        {
            var index = research.Text.IndexOf(keyword, StringComparison.Ordinal);
            if (index >= 0 && research.Text[(index + keyword.Length)..].Any(char.IsDigit))
            {
                return ParseDispatchResearchCount(research.Text[(index + keyword.Length)..]);
            }
        }

        var zoomRegion = new RelativeRegion(
            Math.Clamp(centerX, 0, 1),
            Math.Clamp(centerY - 0.04, 0, 1),
            Math.Clamp(centerX + 0.25, 0, 1),
            Math.Clamp(centerY + 0.04, 0, 1));
        var zoomed = RecognizeSmallRegion(page, zoomRegion, scale: 2)
            .FirstOrDefault(line => line.Text.Any(char.IsDigit));
        return zoomed is null
            ? new DispatchResearchCount(null, null, "<未识别>")
            : ParseDispatchResearchCount(zoomed.Text);
    }

    /// <summary>
    /// 「0/2」→ 用完；「1/2」「212」（2/2 误读）→ 可用。OCR 偶尔把 0 读成 O/o/〇，按 0 处理。
    /// </summary>
    internal static DispatchResearchCount ParseDispatchResearchCount(string text)
    {
        var cleaned = ImmortalWhitespace.Replace(text ?? string.Empty, string.Empty);
        if (cleaned.Length > 0 && cleaned[0] is 'O' or 'o' or '〇' or 'Ｏ' or '０')
        {
            cleaned = "0" + cleaned[1..];
        }

        var match = DispatchResearchCountPattern.Match(cleaned);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, out var remaining)
            && int.TryParse(match.Groups[2].Value, out var limit)
            && limit > 0)
        {
            return new DispatchResearchCount(remaining == 0, limit, cleaned);
        }

        return new DispatchResearchCount(cleaned.StartsWith('0'), null, cleaned);
    }

    // ── #14 再次闪光确认弹窗 ──────────────────────────────────────────────

    private static bool IsFlashAgainConfirmDialog(ChaosModePage page)
        => FindFeatureOne(page, "flash_again_confirm", FlashAgainConfirmRegion) is not null
           && HasFlashAgainContext(page);

    private static bool HasFlashAgainContext(ChaosModePage page)
    {
        var clickedAt = page.State.FlashAgainClickedAt;
        if (clickedAt != default
            && ResolveOperationTimestamp(page) - clickedAt <= FlashAgainConfirmWindow)
        {
            return true;
        }

        // 弹窗文字「确定要消耗信用点更新闪光效果吗？」。
        return page.Recognized.Lines.Any(line =>
            line.Text.Contains("信用", StringComparison.Ordinal)
            && ContainsAny(page, line, "闪光"));
    }

    // Python handle_flash_again_confirm (utils_chaos.py:1791)
    private static async ValueTask<bool> HandleFlashAgainConfirmAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var confirm = FindFeatureOne(page, "flash_again_confirm", FlashAgainConfirmRegion);
        if (confirm is null || !HasFlashAgainContext(page))
        {
            return false;
        }

        page.State.FlashAgainClickedAt = default;
        await ClickFeatureAsync(page, confirm, "再次闪光确认弹窗：点击确认", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ── 卡牌闪光页的「再次闪光」（handle_view_original 调用）────────────────

    /// <summary>
    /// Python _try_flash_again (utils.py:5960)：没有出现目标闪光时尝试「再次闪光」——免费优先；
    /// 其次信用点 ＞ ⚙「多少信用点以上冥想」并且够付本次花费时花信用点。点了返回 true。
    /// </summary>
    private static async ValueTask<bool> TryFlashAgainAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var free = FindFeatureOne(page, "flash_again_free_button", FlashAgainButtonRegion);
        if (free is not null)
        {
            page.State.FlashAgainClickedAt = ResolveOperationTimestamp(page);
            // 批次 W1：闪光效果页是动画页面，豁免画面变化校验（ClickPointAsync animatedPage）。
            await ClickAnimatedFlashPageFeatureAsync(page, free, "没有出现目标闪光，检测到免费再次闪光，点击「免费」", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var paid = FindFeatureOne(page, "flash_again_paid_button", FlashAgainButtonRegion);
        if (paid is null)
        {
            return false;
        }

        var credit = GetCurrentCredit(page);
        // 读不到或不是整数时按 schema 默认值 300（Python int() 失败时按 300）。
        var threshold = page.Context.GetTaskConfig("多少信用点以上冥想", 300);
        var cost = ReadFlashAgainCost(page);
        if (credit <= threshold)
        {
            page.Context.LogInfo(
                $"没有出现目标闪光，当前信用点{credit}未超过再次闪光门槛{threshold}，不再闪光",
                "activity");
            return false;
        }

        if (cost is { } price && credit < price)
        {
            page.Context.LogInfo(
                $"没有出现目标闪光，再次闪光需要{price}信用点，当前{credit}，不足",
                "activity");
            return false;
        }

        page.State.FlashAgainClickedAt = ResolveOperationTimestamp(page);
        await ClickAnimatedFlashPageFeatureAsync(
                page,
                paid,
                $"没有出现目标闪光，点击「再次闪光」消耗信用点（当前{credit}，门槛{threshold}）",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>闪光效果页上点一个特征按钮（「免费」/「再次闪光」）：动画页面，豁免画面变化校验。</summary>
    private static ValueTask ClickAnimatedFlashPageFeatureAsync(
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
            cancellationToken,
            animatedPage: true);

    // Python：第一个去空白后全是数字、中心 x ＞ 0.7 且 y ＞ 0.85 的文字。整帧读不到时裁剪放大再读一次。
    private static int? ReadFlashAgainCost(ChaosModePage page)
    {
        static int? FirstCost(ChaosModePage page, IEnumerable<OcrTextLine> lines)
        {
            foreach (var line in lines)
            {
                var text = line.Text.Trim();
                if (!PureDigits.IsMatch(text)
                    || RelativeCenterX(page, line) <= 0.7
                    || RelativeCenterY(page, line) <= 0.85)
                {
                    continue;
                }

                return int.TryParse(text, out var value) ? value : null;
            }

            return null;
        }

        return FirstCost(page, page.Recognized.Lines)
               ?? FirstCost(page, RecognizeSmallRegion(page, FlashAgainButtonRegion, scale: 2));
    }

    // ── 营地（休息/商店）页的「派遣支援」入口 ──────────────────────────────

    // Python handle_rest (utils.py:4995)：休息/冥想/德朗商店都处理完后，右下角
    // （文字中心 x ≥ 0.7 且 y ≥ 0.85）整段清理标点后等于「派遣支援」的文字；没有再找模板。
    private static RelativePoint? FindCampDispatchSupportEntry(ChaosModePage page)
    {
        var line = page.Recognized.Lines.FirstOrDefault(candidate =>
            MatchesAny(page, candidate, "派遣支援")
            && RelativeCenterX(page, candidate) >= 0.7
            && RelativeCenterY(page, candidate) >= 0.85);
        if (line is not null)
        {
            return new RelativePoint(RelativeCenterX(page, line), RelativeCenterY(page, line));
        }

        var feature = FindFeatureOne(page, "dispatch_support_entry", CampDispatchEntryRegion);
        return feature is null
            ? null
            : new RelativePoint(feature.CenterX(page.Frame.Width), feature.CenterY(page.Frame.Height));
    }

    private static async ValueTask<bool> HandleCampDispatchSupportEntryAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (FindCampDispatchSupportEntry(page) is not { } point)
        {
            return false;
        }

        await ClickPointAsync(page, point, "休息/商店界面：逻辑已处理完，点击「派遣支援」", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ── 共用 ──────────────────────────────────────────────────────────────

    // Python：逐个文字找 _clean_match(name, "确认") 且中心 x ＞ 0.7、y ＞ 0.85 的第一个。
    private static OcrTextLine? FindImmortalBottomRightConfirm(ChaosModePage page)
        => page.Recognized.Lines.FirstOrDefault(line =>
            MatchesAny(page, line, "确认")
            && RelativeCenterX(page, line) > 0.7
            && RelativeCenterY(page, line) > 0.85);

    /// <summary>
    /// Python 外层按关键词顺序、内层按选项顺序：关键词（去空白）是选项文字（去空白）的子序列即命中。
    /// </summary>
    private static (OcrTextLine? Option, string? Keyword) ChooseImmortalOption(
        IReadOnlyList<OcrTextLine> options,
        IReadOnlyList<string> keywords)
    {
        foreach (var keyword in keywords)
        {
            var normalizedKeyword = ImmortalWhitespace.Replace(keyword, string.Empty);
            if (normalizedKeyword.Length == 0)
            {
                continue;
            }

            foreach (var option in options)
            {
                if (ChaosCardRecognition.IsSubsequence(
                        normalizedKeyword,
                        ImmortalWhitespace.Replace(option.Text, string.Empty)))
                {
                    return (option, keyword);
                }
            }
        }

        return (null, null);
    }

    /// <summary>
    /// Python _config_keywords (utils_chaos.py:1537)：列表配置取去空白后的非空项；
    /// 文本配置按中英文逗号、顿号、分号、换行切分。
    /// </summary>
    internal static IReadOnlyList<string> ReadImmortalKeywords(TaskConfigReader config, string key)
    {
        if (config.TryGetStringList(key, out var list))
        {
            return list
                .Select(item => (item ?? string.Empty).Trim())
                .Where(item => item.Length > 0)
                .ToArray();
        }

        return SplitImmortalKeywords(config.Get(key, string.Empty));
    }

    internal static IReadOnlyList<string> SplitImmortalKeywords(string? text)
        => ImmortalKeywordSeparator
            .Split(text ?? string.Empty)
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .ToArray();

    private static double RelativeCenterX(ChaosModePage page, OcrTextLine line)
        => page.Frame.Width <= 0 ? 0 : (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width;

    private static double RelativeCenterY(ChaosModePage page, OcrTextLine line)
        => page.Frame.Height <= 0 ? 0 : (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height;
}
