using System.Globalization;
using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 批次 A：赛季/零式系统入口页、存储数据收集完成、创伤中心。
/// Python #66 handle_disable_adaptation_distortion（只在「刷空档」开启时关闭适应畸变）
/// 随「刷空档」功能按用户决定删除（批次 R），路由 376 不再登记。
/// </summary>
public sealed partial class ChaosModeTask
{
    private const string StorageDataLevelConfigKey = "存储数据保存上限大于多少";
    private const string RetainArchiveConfigKey = "保留大于多少TB的存档";
    private const string PreferGoldTreatmentConfigKey = "优先使用金币治疗";

    private static readonly RelativeRegion SeasonChaosTitleRegion = new(0.075, 0.014, 0.305, 0.090);
    private static readonly RelativeRegion SeasonObserveButtonRegion = new(0.659, 0.715, 0.993, 0.851);
    private static readonly RelativeRegion SeasonStorageValueRegion = new(0.684, 0.308, 0.982, 0.754);
    private static readonly RelativeRegion SeasonCurrencyRegion = new(0.775, 0.025, 0.875, 0.085);
    private static readonly RelativeRegion SeasonObserveCostRegion = new(0.900, 0.750, 0.985, 0.845);
    private static readonly RelativeRegion ZeroSystemTitleRegion = new(0.076, 0.011, 0.291, 0.106);
    private static readonly RelativeRegion ZeroSystemEnterRegion = new(0.681, 0.850, 0.988, 0.972);
    private static readonly RelativeRegion ZeroSystemStorageValueRegion = new(0.685, 0.317, 0.980, 0.825);
    private static readonly RelativeRegion TravelTicketRegion = new(0.933, 0.904, 0.971, 0.943);

    /// <summary>Python 默认的再次观测消耗（_get_observe_cost default=10）。</summary>
    private const int DefaultSeasonObserveCost = 10;

    /// <summary>连续几次点了「再次观测」pt 和文字都没变就判定货币用尽。</summary>
    private const int SeasonObserveUnchangedLimit = 3;

    /// <summary>Python：刚点过垃圾桶 1 秒内不再点。</summary>
    private static readonly TimeSpan StorageDeleteClickCooldown = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 创伤中心第一帧点开战员后，第二帧读旅行券的有效时间。超过这个时间说明页面中途变过，
    /// 重新从「点开战员」开始，相当于 Python 下一帧重新执行整个函数。
    /// </summary>
    private static readonly TimeSpan TraumaCenterTicketReadWindow = TimeSpan.FromSeconds(5);

    /// <summary>Python _match_storage_data_value 规则 1 里固定的几种写法（简繁字形都列上）。</summary>
    private static readonly string[] StorageDataLabelForms =
        ["存储数据", "存儲數據", "存档资料", "存檔資料", "保存上限", "储存上限", "儲存上限"];

    /// <summary>删除二次确认弹窗的按钮文字（Python 判断「确认」或「确定」）。</summary>
    private static readonly string[] DeleteConfirmWords = ["确认", "確認", "确定", "確定"];

    /// <summary>垃圾桶特征和它们在模板截图（1920×1080）里的位置，搜索时上下左右各放宽 0.005。</summary>
    private static readonly (string Name, RelativeRegion Region)[] DeleteArchiveFeatures =
    [
        ("deletecards", TemplateSearchRegion(623, 845, 43, 51)),
        ("deletecards2", TemplateSearchRegion(1234, 847, 43, 53)),
        ("deletecards3", TemplateSearchRegion(1840, 847, 43, 50))
    ];

    [ChaosGameText]
    private static readonly GameTextEntry[] SeasonEntryPageGameTexts =
    [
        new("存储数据收集完成", ["存储数据收集完成", "存儲數據收集完成"], TraditionalOnly: ["存档资料收集完成", "存檔資料收集完成"]),
        new("创伤中心", ["创伤中心", "創傷中心"], TraditionalOnly: ["治疗中心", "治療中心"]),
        new("没有恢复中的战员", ["没有恢复中的战员", "沒有恢復中的戰員"], TraditionalOnly: ["无恢复中的干员", "無恢復中的幹員"]),
        new("再次观测", ["再次观测", "再次觀測"]),
        new("无法再次观测", ["无法再次观测", "無法再次觀測"])
    ];

    [ChaosFeatureRoutes("赛季入口与零散页面")]
    private static FrameRoute<ChaosModePage>[] SeasonEntryPageRoutes() =>
    [
        // 优先级按 Python PAGE_HANDLERS 相对顺序选取：
        // #36 mental-breakdown(200) < #37 data-collected < #38 expedition-result(210)；
        // #63 continue(370) < #64 < #65 < #67 enter(380)（#66 已随「刷空档」删除）；
        // #68 obtain-reward(390) < #70 trauma-center < #71 treating(410)。
        // 这些页面要么本来就每帧重复点击（再次观测、重新合成、垃圾桶），要么自带跨帧状态
        // （创伤中心），所以不走动作边界，防重复由各自的状态负责（与 Python 一致）。
        Route("data-collected", 205, IsDataCollectedPage, HandleDataCollectedAsync,
            useActionBoundary: false),
        Route("season-chaos-initial", 372, IsSeasonChaosInitialPage, HandleSeasonChaosInitialPageAsync,
            useActionBoundary: false),
        Route("zero-system-initial", 374, IsZeroSystemInitialPage, HandleZeroSystemInitialPageAsync,
            useActionBoundary: false),
        Route("trauma-center", 400, IsTraumaCenterPage, HandleTraumaCenterAsync,
            useActionBoundary: false)
    ];

    // ------------------------- #64 赛季卡厄思初始页面 -------------------------

    private static bool IsSeasonChaosInitialPage(ChaosModePage page)
        => RegionText(page, SeasonChaosTitleRegion).Contains("卡厄思", StringComparison.Ordinal)
           && FindSeasonObserveButton(page) is not null;

    private static OcrTextLine? FindSeasonObserveButton(ChaosModePage page)
        => FindOcrBoxes(page, SeasonObserveButtonRegion)
            .FirstOrDefault(line => ContainsAny(page, line, "再次观测"));

    // Python handle_season_chaos_initial_page (utils_chaos.py:404)：存储数据保存上限（pt）不够就
    // 反复点「再次观测」，够了交给后面的「进入」；带货币用尽与连续 3 次无变化保护。
    private static async ValueTask<bool> HandleSeasonChaosInitialPageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!RegionText(page, SeasonChaosTitleRegion).Contains("卡厄思", StringComparison.Ordinal))
        {
            return false;
        }

        var observeButton = FindSeasonObserveButton(page);
        if (observeButton is null)
        {
            return false;
        }

        var state = page.State;
        LogPerScreen(page, "season-chaos-initial", "检测到赛季卡厄思初始页面");
        var valueText = RegionText(page, SeasonStorageValueRegion);
        var level = MatchStorageDataLevel(page, valueText);
        if (level is null)
        {
            LogPerScreen(page, "season-chaos-value", $"未识别到存储数据价值层级，区域文本=「{valueText}」");
            return false;
        }

        var requiredLevel = page.Context.GetTaskConfig(StorageDataLevelConfigKey, 120);
        LogPerScreen(
            page,
            "season-chaos-value",
            $"当前存储数据保存上限={level.Value}pt，要求大于等于{requiredLevel}pt");
        if (level.Value >= requiredLevel)
        {
            state.ResetSeasonObserveState();
            return false;
        }

        if (state.SeasonObserveExhausted)
        {
            LogPerScreen(page, "season-chaos-exhausted", "已判定当前赛季货币不足以继续再次观测，跳过刷新直接进入");
            return false;
        }

        // 1. 屏幕上弹出「XX不足，无法再次观测」提示。
        if (page.Recognized.Lines.Any(line =>
                ContainsAny(page, line, "无法再次观测")
                || (line.Text.Contains("不足", StringComparison.Ordinal)
                    && (line.Text.Contains("观测", StringComparison.Ordinal)
                        || line.Text.Contains("觀測", StringComparison.Ordinal)))))
        {
            page.Context.LogInfo("检测到「无法再次观测」弹窗提示，赛季货币不足，停止刷新直接进入", "activity");
            state.SeasonObserveExhausted = true;
            return false;
        }

        // 2. 右上角赛季货币不够付一次再次观测。
        var observeCost = ReadSeasonObserveCost(page);
        var seasonCurrency = ReadSeasonChaosCurrency(page);
        if (seasonCurrency is { } currency)
        {
            LogPerScreen(
                page,
                "season-chaos-currency",
                $"赛季卡厄思初始页面：当前赛季货币={currency}，再次观测消耗={observeCost}");
            if (currency < observeCost)
            {
                page.Context.LogInfo(
                    $"当前赛季货币({currency})少于再次观测所需({observeCost})，停止刷新直接进入",
                    "activity");
                state.SeasonObserveExhausted = true;
                return false;
            }
        }

        // 3. 防卡死：连续刷新前后 pt 与区域文字都没变。
        var signature = string.Create(CultureInfo.InvariantCulture, $"{level.Value}|{valueText}");
        var unchangedBefore = state.SeasonObserveUnchangedCount;
        if (state.SeasonObserveClicked)
        {
            if (string.Equals(signature, state.SeasonObserveLastSignature, StringComparison.Ordinal))
            {
                state.SeasonObserveUnchangedCount++;
                page.Context.LogInfo(
                    $"再次观测后pt与词条未发生变化（连续{state.SeasonObserveUnchangedCount}次）",
                    "activity");
                if (state.SeasonObserveUnchangedCount >= SeasonObserveUnchangedLimit)
                {
                    page.Context.LogInfo(
                        "连续3次点击再次观测后pt与词条均无变化，判定赛季货币不足或无法刷新，停止刷新直接进入",
                        "activity");
                    state.SeasonObserveExhausted = true;
                    return false;
                }
            }
            else
            {
                state.SeasonObserveUnchangedCount = 0;
            }
        }

        await ClickTextAsync(page, observeButton, "存储数据保存上限不足，再次观测", cancellationToken)
            .ConfigureAwait(false);
        if (state.LastClickBlocked)
        {
            // C# 的点击可能被新鲜度检查拦下（Python 的点击总会发出）。没点出去就不算一次观测：
            // 计数恢复原样，下一帧对同一次点击重新比较，避免把拦下的点击算成「没变化」。
            state.SeasonObserveUnchangedCount = unchangedBefore;
            return true;
        }

        state.SeasonObserveLastSignature = signature;
        state.SeasonObserveClicked = true;
        return true;
    }

    /// <summary>
    /// Python _match_storage_data_value (utils_chaos.py:353)：规则 1「存储数据/存档资料/保存上限/
    /// 储存上限」后面隔着非数字跟一串数字；规则 2「数字 + pt」。
    /// </summary>
    internal static int? MatchStorageDataLevel(IEnumerable<string> storageDataTexts, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var labels = storageDataTexts
            .Concat(StorageDataLabelForms)
            .Where(label => label.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Select(Regex.Escape);
        var labelled = Regex.Match(
            text,
            $"(?:{string.Join("|", labels)})[^0-9]*?([0-9]+)",
            RegexOptions.CultureInvariant);
        if (labelled.Success && int.TryParse(labelled.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var level))
        {
            return level;
        }

        var points = Regex.Match(text, @"([0-9]+)\s*[pP][tT]", RegexOptions.CultureInvariant);
        return points.Success
               && int.TryParse(points.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out level)
            ? level
            : null;
    }

    private static int? MatchStorageDataLevel(ChaosModePage page, string text)
        => MatchStorageDataLevel(GameText(page, "存储数据"), text);

    // Python _get_season_chaos_currency (utils_chaos.py:365)：右上角赛季货币，忽略 4/4 这类入场券，
    // 有多个就取最靠右的。
    private static int? ReadSeasonChaosCurrency(ChaosModePage page)
    {
        int? best = null;
        var bestX = double.MinValue;
        foreach (var line in page.Recognized.Lines)
        {
            if (!SeasonCurrencyRegion.Contains(line, page.Frame.Width, page.Frame.Height))
            {
                continue;
            }

            var raw = line.Text.Trim();
            if (raw.Contains('/', StringComparison.Ordinal) || raw.Contains('+', StringComparison.Ordinal))
            {
                continue;
            }

            if (!TryParsePlainNumber(raw, out var value))
            {
                continue;
            }

            var centerX = (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width;
            if (centerX > bestX)
            {
                bestX = centerX;
                best = value;
            }
        }

        return best;
    }

    // Python _get_observe_cost (utils_chaos.py:384)：再次观测按钮右侧的消耗，读不到按 10。
    private static int ReadSeasonObserveCost(ChaosModePage page)
    {
        foreach (var line in page.Recognized.Lines)
        {
            if (SeasonObserveCostRegion.Contains(line, page.Frame.Width, page.Frame.Height)
                && TryParsePlainNumber(line.Text.Trim(), out var cost))
            {
                return cost;
            }
        }

        return DefaultSeasonObserveCost;
    }

    /// <summary>Python：去掉逗号和空白后全是数字。</summary>
    private static bool TryParsePlainNumber(string text, out int value)
    {
        var cleaned = Regex.Replace(text, @"[,\s]", string.Empty);
        value = 0;
        return cleaned.Length > 0
               && cleaned.All(char.IsDigit)
               && int.TryParse(cleaned, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    // ------------------------- #65 零式系统初始页面 -------------------------

    private static bool IsZeroSystemInitialPage(ChaosModePage page)
        => RegionContainsGameText(page, ZeroSystemTitleRegion, "零式系统")
           && RegionContainsGameText(page, ZeroSystemEnterRegion, "进入");

    // Python handle_zero_system_initial_page (utils_chaos.py:488)：pt 不够（或读不出来）就点右上角
    // 重新合成；够了交给后面的「进入」。这里没有赛季页那样的防卡死保护（与 Python 一致）。
    private static async ValueTask<bool> HandleZeroSystemInitialPageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsZeroSystemInitialPage(page))
        {
            return false;
        }

        LogPerScreen(page, "zero-system-initial", "检测到零式系统初始页面");
        var valueText = RegionText(page, ZeroSystemStorageValueRegion);
        var level = MatchStorageDataLevel(page, valueText);
        var requiredLevel = page.Context.GetTaskConfig(StorageDataLevelConfigKey, 120);
        if (level is { } current)
        {
            LogPerScreen(
                page,
                "zero-system-value",
                $"零式系统当前存储数据保存上限={current}，要求大于等于{requiredLevel}");
            if (current >= requiredLevel)
            {
                return false;
            }
        }
        else
        {
            LogPerScreen(page, "zero-system-value", $"零式系统未识别到存储数据保存上限，区域文本=「{valueText}」");
        }

        await ClickPointAsync(
                page,
                new RelativePoint(0.968, 0.153),
                "存储数据保存上限未达要求，进入重新合成",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ------------------------- #37 存储数据收集完成 -------------------------

    private static bool IsDataCollectedPage(ChaosModePage page)
        => FindBoxAtPoint(page, 0.505, 0.111) is { } title
           && ContainsAny(page, title, "存储数据收集完成");

    // Python handle_data_collected (utils_chaos.py:1157)：价值不高于阈值的存档逐个点垃圾桶删掉；
    // 删完或不用删时返回 false，交给后面的通用按钮（下一步等）。
    // 「不在这个页面就清掉 storage_delete_clicked」那一支在 RunFramePrelude 里每帧执行。
    private static async ValueTask<bool> HandleDataCollectedAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsDataCollectedPage(page))
        {
            page.State.StorageDeleteClickedAt = null;
            return false;
        }

        // ⚙「存档保留条件」：装备满足 / 卡牌满足时不看存档价值（见 ChaosModeTask.ArchiveRetention.cs）。
        var retentionMode = ArchiveRetentionMode(page);
        var retainThreshold = page.Context.GetTaskConfig(RetainArchiveConfigKey, 62000);
        if (retentionMode == ChaosArchiveRetentionMode.ArchiveValue && retainThreshold <= 0)
        {
            if (!HasDeleteConfirmText(page))
            {
                // 存档记录（ChaosModeTask.ArchivePage.cs）：只记录，不改变「全部保留」。
                var keepAll = ObserveArchiveValueModePage(page, FindArchiveSlots(page), retainThreshold);
                keepAll.MarkUndecided(ChaosArchiveColumnAction.Keep, "保留大于多少TB的存档设置为0，保留全部存档");
            }

            LogPerScreen(page, "data-collected", "保留大于多少TB的存档设置为0，保留全部存档");
            return false;
        }

        // 二次确认弹窗已经出现：交给通用确认按钮。
        if (HasDeleteConfirmText(page))
        {
            return false;
        }

        var now = ResolveOperationTimestamp(page);
        if (page.State.StorageDeleteClickedAt is { } lastClick
            && now - lastClick < StorageDeleteClickCooldown)
        {
            // 刚点过垃圾桶，等确认弹窗出现，避免同一个存档被连点。
            return true;
        }

        if (retentionMode != ChaosArchiveRetentionMode.ArchiveValue)
        {
            return await HandleDataCollectedByRunResultAsync(page, retentionMode, now, cancellationToken)
                .ConfigureAwait(false);
        }

        // 存档记录（ChaosModeTask.ArchivePage.cs）只记录每一列和去留，下面的删除判断与原来相同。
        var slots = FindArchiveSlots(page);
        var visit = ObserveArchiveValueModePage(page, slots, retainThreshold);
        // 存档记录按固定列号记：第 column 个特征（deletecards / deletecards2 / deletecards3）就是第 column+1 列。
        for (var column = 0; column < DeleteArchiveFeatures.Length; column++)
        {
            var (featureName, region) = DeleteArchiveFeatures[column];
            foreach (var feature in FindFeatures(page, featureName, region))
            {
                var centerX = feature.CenterX(page.Frame.Width);
                var centerY = feature.CenterY(page.Frame.Height);
                var archiveValue = ReadArchiveValue(page, centerX, centerY);
                if (archiveValue is null)
                {
                    visit.NoteUndecided(column, "读不到存档价值，跳过删除以避免误删");
                    page.Context.LogInfo($"{featureName}未识别到存档价值，跳过删除以避免误删", "activity");
                    continue;
                }

                if (archiveValue.Value > retainThreshold)
                {
                    visit.MarkKeep(column, $"存档价值高于保留阈值{retainThreshold}TB");
                    page.Context.LogInfo(
                        $"{featureName}对应存档价值{archiveValue.Value}TB高于保留阈值{retainThreshold}TB，跳过删除",
                        "activity");
                    continue;
                }

                page.Context.LogInfo(
                    $"{featureName}对应存档价值{archiveValue.Value}TB不高于阈值{retainThreshold}TB，点击垃圾桶",
                    "activity");
                await ClickPointAsync(
                        page,
                        new RelativePoint(centerX, centerY),
                        "删除低价值存档",
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!page.State.LastClickBlocked)
                {
                    page.State.StorageDeleteClickedAt = now;
                    visit.MarkDelete(column, $"存档价值不高于保留阈值{retainThreshold}TB");
                }

                return true;
            }
        }

        LogPerScreen(page, "data-collected", "检测到存储数据收集完成，由通用按钮处理");
        return false;
    }

    // Python _archive_value_at (utils_chaos.py:1148)：垃圾桶左上方的存档价值（TB）。
    private static int? ReadArchiveValue(ChaosModePage page, double centerX, double centerY)
    {
        var valueBox = FindBoxAtPoint(page, centerX - 0.107, centerY - 0.025);
        if (valueBox is null)
        {
            return null;
        }

        var match = Regex.Match(
            valueBox.Text.Replace(",", string.Empty, StringComparison.Ordinal),
            "[0-9]+",
            RegexOptions.CultureInvariant);
        return match.Success
               && int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>
    /// Python find_feature(horizontal_variance=0.005, vertical_variance=0.005)：在模板截图里
    /// 记录的位置附近找，四边各放宽 0.005。
    /// </summary>
    private static RelativeRegion TemplateSearchRegion(int x, int y, int width, int height)
    {
        const double sourceWidth = 1920;
        const double sourceHeight = 1080;
        const double variance = 0.005;
        return new RelativeRegion(
            Math.Clamp((x / sourceWidth) - variance, 0, 1),
            Math.Clamp((y / sourceHeight) - variance, 0, 1),
            Math.Clamp(((x + width) / sourceWidth) + variance, 0, 1),
            Math.Clamp(((y + height) / sourceHeight) + variance, 0, 1));
    }

    // ------------------------- #70 创伤中心 -------------------------

    private static bool IsTraumaCenterPage(ChaosModePage page)
        => FindBoxAtPoint(page, 0.125, 0.049) is { } title
           && ContainsAny(page, title, "创伤中心");

    // Python handle_trauma_center (utils_chaos.py:1264)：没有恢复中的战员就返回；否则点开战员，
    // 看右下角旅行券数量，按配置选金币治疗或旅行券治疗。
    // Python 在同一帧里「点战员 → 等 0.5 秒 → 重新截图 OCR 旅行券」；稳定模式一次决策只用一张截图，
    // 所以拆成两帧：本帧点战员并记下时间，下一帧（点击后重新截的图）读旅行券再选治疗方式。
    private static async ValueTask<bool> HandleTraumaCenterAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        if (!IsTraumaCenterPage(page))
        {
            return false;
        }

        var state = page.State;
        var now = ResolveOperationTimestamp(page);
        var awaitingTicket = state.TraumaCenterMemberClickedAt is { } clickedAt
                             && now >= clickedAt
                             && now - clickedAt <= TraumaCenterTicketReadWindow;
        state.TraumaCenterMemberClickedAt = null;
        if (!awaitingTicket)
        {
            page.Context.LogInfo("检测到创伤中心，采取策略，优先使用旅行券", "activity");
            if (FindTextAnywhere(page, GameText(page, "没有恢复中的战员")) is not null)
            {
                await ClickPointAsync(
                        page,
                        new RelativePoint(0.044, 0.046),
                        "创伤中心没有恢复中的战员，返回",
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            await ClickPointAsync(
                    page,
                    new RelativePoint(0.420, 0.339),
                    "创伤中心选择恢复中的战员",
                    cancellationToken)
                .ConfigureAwait(false);
            if (!state.LastClickBlocked)
            {
                state.TraumaCenterMemberClickedAt = now;
            }

            return true;
        }

        var ticket = ReadTravelTicketLine(page);
        if (ticket is null)
        {
            // Python：OCR 没有结果时这次不点治疗，返回 True。
            page.Context.LogInfo("创伤中心未识别到旅行券数量，本次不选择治疗方式", "activity");
            return true;
        }

        var firstCharacter = ticket.Text.Length > 0 ? ticket.Text[0] : '\0';
        if (!char.IsAsciiDigit(firstCharacter))
        {
            // 有意差异：Python 直接 int(第一个字符)，不是数字时抛 ValueError 结束本帧；
            // 这里改成记一条警告、本帧不点治疗，下一帧重新开始，结果相同但不抛异常。
            page.Context.LogInfo($"创伤中心旅行券数量「{ticket.Text}」第一个字符不是数字，本次不选择治疗方式", "warning");
            return true;
        }

        var hasTicket = firstCharacter - '0' > 0;
        if (page.Context.GetTaskConfig(PreferGoldTreatmentConfigKey, true))
        {
            page.Context.LogInfo("优先使用金币治疗配置为True，点击金币治疗", "activity");
            await ClickPointAsync(page, new RelativePoint(0.702, 0.924), "创伤中心金币治疗", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        await ClickPointAsync(
                page,
                hasTicket ? new RelativePoint(0.798, 0.924) : new RelativePoint(0.702, 0.924),
                hasTicket ? "创伤中心旅行券治疗" : "创伤中心没有旅行券，金币治疗",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Python task.ocr(0.933, 0.904, 0.971, 0.943) 的第一个结果。先看本帧整屏 OCR 落在这块区域的文字，
    /// 整屏读不出这个小数字时再对同一帧裁剪放大识别（RecognizeSmallRegion），不另拍新画面。
    /// </summary>
    private static OcrTextLine? ReadTravelTicketLine(ChaosModePage page)
    {
        IReadOnlyList<OcrTextLine> lines = FindOcrBoxes(page, TravelTicketRegion);
        if (!lines.Any(line => line.Text.Trim().Length > 0))
        {
            lines = RecognizeSmallRegion(page, TravelTicketRegion, scale: 2);
        }

        return lines
            .Where(line => line.Text.Trim().Length > 0)
            .OrderBy(line => line.Region.Y)
            .ThenBy(line => line.Region.X)
            .Select(line => new OcrTextLine(line.Text.Trim(), line.Score, line.Region))
            .FirstOrDefault();
    }

    /// <summary>同一屏幕状态只写一次的日志（Python 靠 RepeatLogFoldMixin 折叠连续重复的行）。</summary>
    private static void LogPerScreen(ChaosModePage page, string channel, string message)
    {
        var stateKey = page.Observation is null ? string.Empty : page.Observation.StateKey.Value;
        if (page.State.ShouldLogState(channel, $"{stateKey}|{message}"))
        {
            page.Context.LogInfo(message, "activity");
        }
        else
        {
            page.Context.LogDebug(message);
        }
    }
}
