using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 批次 A：每帧最先执行的进度类处理器与画面卡住兜底。
/// <list type="bullet">
/// <item>#1 handle_keyword_pause、#2 handle_auto_stop：命中就结束本帧。</item>
/// <item>#5 log_credit、#6 log_node_status：只记录，不结束本帧。</item>
/// <item>#7 handle_stuck_log：卡住判定每帧做一次，兜底动作是普通路由 <see cref="StuckLogConsumerId"/>。</item>
/// </list>
/// 为什么放在帧分发之前：C# 的路由只有「认出页面」才会派发，未识别页面的帧根本到不了处理器；
/// 而这几个处理器在 Python 里对每一帧都执行，与页面无关。帧总线和直接调用两条路径都在建好
/// <see cref="ChaosModePage"/> 之后、路由之前调用 <see cref="RunFramePrelude"/>，保证每帧恰好一次。
/// </summary>
public sealed partial class ChaosModeTask
{
    private const string KeywordPauseConfigKey = "关键词暂停";
    private const string AutoStopRoundsConfigKey = "几轮后停止(0为不停止)";
    private const string StuckLogConsumerId = "stuck-log";

    private static readonly char[] KeywordSeparators = [',', '，', ';', '；'];

    /// <summary>Python handle_stuck_log：close_page 特征的搜索区域。</summary>
    private static readonly RelativeRegion StuckClosePageRegion = new(0.921, 0.003, 0.998, 0.100);

    /// <summary>Python handle_secret_enemy：特殊怪物的搜索区域。</summary>
    private static readonly RelativeRegion SecretEnemyRegion = new(0.496, 0.154, 0.967, 0.636);

    /// <summary>Python _get_current_credit：顶部资源栏里信用点数字框中心所在的范围。</summary>
    private static readonly RelativeRegion StatusCreditRegion = new(0.675, 0.025, 0.815, 0.085);

    private static readonly (double X, double Y)[] StatusCreditFallbackPoints =
    [
        (0.794, 0.054),
        (0.763, 0.054),
        (0.734, 0.053),
        (0.697, 0.054)
    ];

    private static readonly Lazy<string> StatusAppVersion = new(ResolveStatusAppVersion);

    /// <summary>
    /// 卡住检测用的当前时间，对应 Python is_frame_stuck 里的 time.time()（处理时的墙钟时间）。
    /// 不用帧的拍摄时间：测试替身常给帧编造拍摄时间（例如每帧相隔一分钟），
    /// 那样静止的测试画面会被误判为卡住。测试里可以替换这个时钟。
    /// </summary>
    internal Func<DateTimeOffset> FrameStuckClock { get; set; } = () => DateTimeOffset.UtcNow;

    [ChaosFeatureRoutes("画面卡住兜底")]
    private static FrameRoute<ChaosModePage>[] ProgressFeatureRoutes() =>
    [
        // Python #7 handle_stuck_log：排在 #4 route-selection(10) 之后、#8 以后的页面之前。
        // 不走动作边界：画面一直不动时 Python 每帧都重做一遍兜底。
        Route(StuckLogConsumerId, 12,
            page => page.State.FrameStuck.IsStuck,
            HandleStuckLogAsync,
            useActionBoundary: false)
    ];

    /// <summary>
    /// 每帧在路由之前调用一次。返回 true 表示本帧已被 #1/#2 消费（Python 返回 True），
    /// 调用方直接结束本帧。
    /// </summary>
    private bool RunFramePrelude(ChaosModePage page)
    {
        if (HandleKeywordPause(page))
        {
            return true;
        }

        if (HandleAutoStop(page))
        {
            return true;
        }

        var changed = new List<KeyValuePair<string, string>>();
        LogCredit(page, changed);
        LogNodeStatus(page, changed);
        if (changed.Count > 0)
        {
            ReportStatusPanel(page, changed);
        }

        // Python #7 的判定部分（is_frame_stuck）：每帧更新一次，兜底动作交给 stuck-log 路由。
        var wasStuck = page.State.FrameStuck.IsStuck;
        page.State.FrameStuck.Observe(page.Frame, FrameStuckClock());
        if (wasStuck != page.State.FrameStuck.IsStuck)
        {
            // 快速模式会按 OCR 指纹复用上一帧的路由结果；卡住状态变了而画面没变，
            // 不清缓存的话 stuck-log 路由要等缓存过期才会出现（或消失）。
            _routedRoutes = [];
            _routedFingerprint = string.Empty;
        }

        // Python #37 未命中分支：不在「存储数据收集完成」页面时清掉上次点垃圾桶的时间。
        if (page.State.StorageDeleteClickedAt is not null && !IsDataCollectedPage(page))
        {
            page.State.StorageDeleteClickedAt = null;
        }

        // 存档记录：离开「存储数据收集完成」页面后写出（ChaosModeTask.ArchivePage.cs），只记录不动作。
        FlushArchivePageRecordIfLeft(page);

        return false;
    }

    // Python handle_keyword_pause (utils_chaos.py:38)：任意一个 OCR 文字框包含配置的关键词就暂停。
    private static bool HandleKeywordPause(ChaosModePage page)
    {
        var keywords = ParsePauseKeywords(page.Context.GetTaskConfig(KeywordPauseConfigKey, string.Empty));
        if (keywords.Count == 0)
        {
            return false;
        }

        // Python 的配置值和 OCR 文字都已转成简体，繁体关键词也能命中简体画面（反之亦然）。
        // 按 OCR 顺序逐个文字框、每个文字框再逐个关键词，取第一个命中。
        foreach (var line in page.Recognized.Lines)
        {
            var text = ChineseScriptFolding.ToSimplified(line.Text);
            foreach (var keyword in keywords)
            {
                if (!text.Contains(keyword.Simplified, StringComparison.Ordinal))
                {
                    continue;
                }

                page.Context.LogInfo(
                    $"命中暂停关键词「{keyword.Configured}」，OCR文本「{line.Text}」，暂停工具等待手动接管",
                    "activity");
                // 恢复运行后关键词还在屏幕上，下一帧会再次暂停（与 Python 一致）。
                // 会话没有暂停接收器时（只出现在测试替身里）不拦截，以免整局停摆。
                return page.Context.RequestPause($"命中暂停关键词「{keyword.Configured}」");
            }
        }

        return false;
    }

    internal static IReadOnlyList<(string Configured, string Simplified)> ParsePauseKeywords(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split(KeywordSeparators)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .Select(part => (part, ChineseScriptFolding.ToSimplified(part)))
            .ToArray();
    }

    // Python handle_auto_stop (utils.py:1996)：total_rounds 达到「几轮后停止」就停止任务。
    private static bool HandleAutoStop(ChaosModePage page)
    {
        var stopRounds = page.Context.GetTaskConfig(AutoStopRoundsConfigKey, 0);
        if (stopRounds == 0 || page.State.TotalRounds < stopRounds)
        {
            return false;
        }

        if (page.State.AutoStopRequestAccepted is null)
        {
            var reason =
                $"已达到配置的停止轮数 {stopRounds}，当前 total_rounds={page.State.TotalRounds}，自动停止任务";
            page.Context.LogInfo(reason, "activity");
            // 只请求一次：停止是异步的，停下来之前到达的帧直接消费掉，不再做别的动作。
            page.State.AutoStopRequestAccepted = page.Context.RequestStop(reason);
        }

        return page.State.AutoStopRequestAccepted == true;
    }

    // Python log_credit (utils.py:2022)：读到信用点（＞0）就写进信息面板，只记录不拦截。
    private static void LogCredit(ChaosModePage page, List<KeyValuePair<string, string>> changed)
    {
        var credit = ReadStatusCredit(page);
        if (credit > 0)
        {
            SetStatusIfChanged(page, changed, "当前信用点", credit.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Python _get_current_credit (utils.py:331) 的整帧版本：先在顶部资源栏范围内找纯数字框，
    /// 取最右边那个；找不到再看 4 个固定点，取最大值；都没有返回 0。
    /// 这里只用本帧整屏 OCR，不像商店的 GetCurrentCredit 那样补做小区域 OCR 或打警告——
    /// 它每帧都跑，大多数页面本来就没有信用点。
    /// </summary>
    internal static int ReadStatusCredit(
        IReadOnlyList<OcrTextLine> lines,
        int frameWidth,
        int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return 0;
        }

        var best = (CenterX: double.MinValue, Value: 0);
        foreach (var line in lines)
        {
            if (!StatusCreditRegion.Contains(line, frameWidth, frameHeight)
                || !TryParseCreditDigits(line.Text, out var value))
            {
                continue;
            }

            var centerX = (line.Region.X + (line.Region.Width / 2d)) / frameWidth;
            if (centerX > best.CenterX)
            {
                best = (centerX, value);
            }
        }

        if (best.CenterX > double.MinValue)
        {
            return best.Value;
        }

        var credit = 0;
        foreach (var (x, y) in StatusCreditFallbackPoints)
        {
            var box = FindSmallestBoxAtPoint(lines, frameWidth, frameHeight, x, y);
            if (box is not null && TryParseCreditDigits(box.Text, out var value) && value > credit)
            {
                credit = value;
            }
        }

        return credit;
    }

    private static int ReadStatusCredit(ChaosModePage page)
        => ReadStatusCredit(page.Recognized.Lines, page.Frame.Width, page.Frame.Height);

    private static bool TryParseCreditDigits(string text, out int value)
    {
        var cleaned = text.Trim().Replace(",", string.Empty, StringComparison.Ordinal);
        value = 0;
        return cleaned.Length > 0
               && cleaned.All(char.IsDigit)
               && int.TryParse(cleaned, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static OcrTextLine? FindSmallestBoxAtPoint(
        IReadOnlyList<OcrTextLine> lines,
        int frameWidth,
        int frameHeight,
        double relativeX,
        double relativeY)
    {
        var pixelX = relativeX * frameWidth;
        var pixelY = relativeY * frameHeight;
        OcrTextLine? best = null;
        foreach (var line in lines)
        {
            var region = line.Region;
            if (pixelX < region.X
                || pixelX > region.X + region.Width
                || pixelY < region.Y
                || pixelY > region.Y + region.Height)
            {
                continue;
            }

            if (best is null
                || (long)region.Width * region.Height < (long)best.Region.Width * best.Region.Height)
            {
                best = line;
            }
        }

        return best;
    }

    // Python log_node_status (utils.py:2040)：把本局状态写进信息面板，值变了才写，只记录不拦截。
    private static void LogNodeStatus(ChaosModePage page, List<KeyValuePair<string, string>> changed)
    {
        var state = page.State;
        SetStatusIfChanged(page, changed, "版本号", StatusAppVersion.Value);
        SetStatusIfChanged(page, changed, "游戏语言", ResolveStatusGameLanguage(page));
        SetStatusIfChanged(
            page,
            changed,
            "所处层数，节点，类型",
            $"第{state.PassFinalBossCount + 1}层，第{state.NodeCount}节点，{state.NodeType}");
        SetStatusIfChanged(page, changed, "是否到达关底boss", PythonBool(state.ReachFinalBoss));
        SetStatusIfChanged(page, changed, "是否进入关底boss战斗", PythonBool(state.FinalBossBattle));
        SetStatusIfChanged(page, changed, "是否已逃脱", PythonBool(state.IsEscaped));
        SetStatusIfChanged(page, changed, "是否已获得特定闪光", PythonBool(state.GetSpecificFlash));
        SetStatusIfChanged(page, changed, "获取刷存档主战员头像", PythonBool(state.SaveTargetMember));
        SetStatusIfChanged(
            page,
            changed,
            "本局已移除卡牌",
            state.RemovedCardCount.ToString(CultureInfo.InvariantCulture));
        SetStatusIfChanged(
            page,
            changed,
            "本局已获得中立牌",
            state.NeutralCardCount.ToString(CultureInfo.InvariantCulture));
        SetStatusIfChanged(
            page,
            changed,
            "装备信息",
            string.Join(
                "，",
                Enumerable.Range(0, 3).Select(slot =>
                {
                    var name = slot < state.EquipmentNames.Count ? state.EquipmentNames[slot] : string.Empty;
                    return $"{slot + 1}号位：{(string.IsNullOrEmpty(name) ? "空" : name)}";
                })));

        foreach (var (cardName, pending) in ResolveStatusMeditationState(page))
        {
            SetStatusIfChanged(page, changed, $"冥想：{cardName}", PythonBool(pending));
        }

        var total = state.TotalRounds;
        var success = state.SuccessRounds;
        SetStatusIfChanged(
            page,
            changed,
            "当前胜率",
            total > 0
                ? $"{success}/{total} ({FloorDivide(success * 100, total)}%)"
                : $"{success}/{total} NaN");

        // Python 每帧都清空面板里的「Log」，不比较也不写日志。
        state.StatusPanel.Set("Log", string.Empty);
    }

    /// <summary>
    /// 冥想状态。Python reset_* 之后按配置重建（全是 False）；C# 在用到时才从配置补齐
    /// （EnsureMeditationState），所以还是空的时候按配置显示 False，与 Python 面板一致。
    /// </summary>
    private static IEnumerable<KeyValuePair<string, bool>> ResolveStatusMeditationState(ChaosModePage page)
    {
        if (page.State.MeditationCards.Count > 0)
        {
            return page.State.MeditationCards.ToArray();
        }

        return page.Context.Config.GetStringList("需要冥想的卡牌")
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Select(name => new KeyValuePair<string, bool>(name, false))
            .ToArray();
    }

    private static void SetStatusIfChanged(
        ChaosModePage page,
        List<KeyValuePair<string, string>> changed,
        string key,
        string value)
    {
        if (page.State.StatusPanel.SetIfChanged(key, value))
        {
            changed.Add(new KeyValuePair<string, string>(key, value));
        }
    }

    /// <summary>
    /// C# 没有 Python 那种键值信息面板。面板内容保存在 <see cref="ChaosRunState.StatusPanel"/>；
    /// 有变化时写一行日志（对应 info_set 顺带写的日志），并把摘要报告给会话的活动状态，
    /// 界面上的「当前活动」会显示层数/节点和胜率。
    /// </summary>
    private void ReportStatusPanel(ChaosModePage page, IReadOnlyList<KeyValuePair<string, string>> changed)
    {
        page.Context.LogInfo(
            "状态更新：" + string.Join("；", changed.Select(entry => $"{entry.Key}={entry.Value}")),
            "activity");
        if (page.Context.Activity is not { } activity)
        {
            return;
        }

        var panel = page.State.StatusPanel;
        var stopRounds = page.Context.GetTaskConfig(AutoStopRoundsConfigKey, 0);
        var detail = string.Join(
            " · ",
            new[]
            {
                $"胜率 {panel["当前胜率"]}",
                panel["当前信用点"] is { } credit ? $"信用点 {credit}" : null,
                panel["装备信息"]
            }.Where(part => !string.IsNullOrEmpty(part)));
        activity.Report(new SessionActivity(
            SessionActivityKind.Progress,
            ModuleId,
            DisplayName,
            "chaos-status",
            panel["所处层数，节点，类型"] ?? string.Empty,
            detail,
            stopRounds > 0 ? page.State.TotalRounds : null,
            stopRounds > 0 ? stopRounds : null,
            DateTimeOffset.Now));
    }

    private static string ResolveStatusGameLanguage(ChaosModePage page)
    {
        var language = page.Context.GetTaskConfig(GameLanguageKey, "简体中文")?.Trim();
        return string.IsNullOrEmpty(language) ? "简体中文" : language;
    }

    private static string ResolveStatusAppVersion()
    {
        try
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(ChaosModeTask).Assembly;
            var version = assembly
                              .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                              ?.InformationalVersion
                          ?? assembly.GetName().Version?.ToString();
            version = version?.Trim();
            var metadata = version?.IndexOf('+', StringComparison.Ordinal) ?? -1;
            if (metadata > 0)
            {
                version = version![..metadata];
            }

            return string.IsNullOrEmpty(version) ? "dev" : version;
        }
        catch (Exception)
        {
            // Python：读版本号时出异常就写「dev」。
            return "dev";
        }
    }

    /// <summary>Python 把布尔值直接格式化成 True/False。</summary>
    private static string PythonBool(bool value) => value ? "True" : "False";

    /// <summary>Python 的 // 是向下取整。</summary>
    private static int FloorDivide(int dividend, int divisor)
        => (int)Math.Floor((double)dividend / divisor);

    // Python handle_stuck_log (utils.py:1956)：画面连续 10 秒几乎不变时依次尝试关闭页、
    // 战斗中特殊怪物、随机点卡牌或未知页面。只有点了关闭页才结束本帧。
    private static async ValueTask<bool> HandleStuckLogAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var tracker = page.State.FrameStuck;
        if (!tracker.IsStuck)
        {
            return false;
        }

        var stuckSeconds = tracker.StuckSeconds;
        var closePage = FindFeatureOne(page, "close_page", StuckClosePageRegion);
        if (closePage is not null)
        {
            page.Context.LogInfo(
                $"画面卡住已持续{stuckSeconds}秒，检测到close_page特征，点击关闭页面",
                "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(
                        closePage.CenterX(page.Frame.Width),
                        closePage.CenterY(page.Frame.Height)),
                    "画面卡住兜底：关闭页面",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        // 下面几步做完都继续往下走，最后返回 false 交给后面的路由（与 Python 一致）。
        await TryDragHandCardToSecretEnemyAsync(page, cancellationToken).ConfigureAwait(false);
        var cards = page.Classification.Cards;
        if (cards.Count > 0)
        {
            var chosen = cards[Random.Shared.Next(cards.Count)];
            page.Context.LogInfo($"画面卡住兜底: 随机点击卡牌「{chosen.Name}」", "activity");
            await ClickPointAsync(
                    page,
                    new RelativePoint(chosen.X, chosen.Y),
                    $"画面卡住兜底：随机选择卡牌「{chosen.Name}」",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await TryHandleUnknownPageAsync(page, cancellationToken).ConfigureAwait(false);
        }

        // 原 Python 的「随机点屏幕」兜底已注释掉，这里同样不做。
        page.Context.LogInfo($"画面卡住，已持续{stuckSeconds}秒", "warning");
        return false;
    }

    // Python utils_sortie.handle_secret_enemy (utils_sortie.py:409)：战斗页面发现特殊怪物时，
    // 随机拖一张手牌到怪物中心。无论拖没拖都返回 false。
    private static async ValueTask<bool> TryDragHandCardToSecretEnemyAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var handCount = FindBoxAtPoint(page, 0.513, 0.975);
        if (handCount is null
            || !Regex.IsMatch(handCount.Text, @"\d+/\d+", RegexOptions.CultureInvariant))
        {
            return false;
        }

        var enemy = FindFeatureOne(page, "secret_enemy", SecretEnemyRegion, 0.7);
        if (enemy is null)
        {
            return false;
        }

        var enemyPoint = new RelativePoint(
            enemy.CenterX(page.Frame.Width),
            enemy.CenterY(page.Frame.Height));
        var cardPoint = new RelativePoint(
            RandomBetween(0.202, 0.795),
            RandomBetween(0.726, 0.911));
        page.Context.LogInfo(
            $"发现特殊怪物，从({cardPoint.X:0.000}, {cardPoint.Y:0.000})拖动手牌到"
            + $"怪物中心({enemyPoint.X:0.000}, {enemyPoint.Y:0.000})，相似度={enemy.Confidence:0.0000}",
            "activity");
        await page.Context
            .SwipeRelativeAsync(cardPoint, enemyPoint, TimeSpan.FromMilliseconds(500), cancellationToken)
            .ConfigureAwait(false);
        page.State.ForceRecognitionRefresh = true;
        page.State.LastActionFrameSequence = page.FrameSequence;
        page.MarkInputDispatched("画面卡住兜底：拖动手牌到特殊怪物");
        return false;
    }

    // Python handle_unknown_page (utils.py:6596)：右下角「确认」是灰的，说明还要先在页面上选点什么，
    // 随机点页面中间一点。
    private static async ValueTask<bool> TryHandleUnknownPageAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var confirm = FindBoxAtPoint(page, 0.916, 0.931);
        if (confirm is null
            || !MatchesAny(page, confirm, "确认")
            || IsButtonActive(page.Frame, confirm))
        {
            return false;
        }

        // 实机 12-31 11:56：卡在复制主战员页 10 秒后这里随机点，正好点中了刷存档主战员——点中别人就复制错了。
        // 选主战员的页面不随机点，交给 copy-member 路由。
        var prompt = FindBoxAtPoint(page, 0.502, 0.932);
        if (prompt is not null && ContainsAny(page, prompt, "选择要复制卡牌的主战员"))
        {
            page.Context.LogDebug("未知页面兜底：复制主战员选择页不随机点击（可能选错主战员）。");
            return false;
        }

        page.Context.LogInfo("检测到待确认的未知页面，确认按钮不可点击，随机点击页面区域", "activity");
        await ClickPointAsync(
                page,
                new RelativePoint(RandomBetween(0.043, 0.972), RandomBetween(0.149, 0.843)),
                "未知页面兜底：随机点页面区域",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static double RandomBetween(double minimum, double maximum)
        => minimum + (Random.Shared.NextDouble() * (maximum - minimum));
}

/// <summary>
/// 繁体 → 简体字形折叠，对应 Python 的 OpenCC t2s（逐字转换部分）。用 Windows 自带的
/// LCMapStringEx(LCMAP_SIMPLIFIED_CHINESE)，不需要额外词库；非 Windows 或调用失败时原样返回。
/// 只用于用户随意填写的关键词（「关键词暂停」）；固定的游戏词条仍走 GameText。
/// </summary>
internal static class ChineseScriptFolding
{
    private const uint LcmapSimplifiedChinese = 0x02000000;

    public static string ToSimplified(string? text)
    {
        if (string.IsNullOrEmpty(text) || !OperatingSystem.IsWindows() || !text.Any(IsCjk))
        {
            return text ?? string.Empty;
        }

        try
        {
            var required = LCMapStringEx(
                "zh-CN",
                LcmapSimplifiedChinese,
                text,
                text.Length,
                null,
                0,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);
            if (required <= 0)
            {
                return text;
            }

            var buffer = new char[required];
            var written = LCMapStringEx(
                "zh-CN",
                LcmapSimplifiedChinese,
                text,
                text.Length,
                buffer,
                buffer.Length,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);
            return written > 0 ? new string(buffer, 0, written) : text;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return text;
        }
    }

    private static bool IsCjk(char character) => character is >= '\u3400' and <= '\u9fff';

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int LCMapStringEx(
        string lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        [Out] char[]? lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);
}
