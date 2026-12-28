using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

/// <summary>
/// 凝结于雪上的约定 · 铭刻记忆：Python 五个记忆处理器的判断节点。
/// 页面流程（阶段机、确认、主战员选择）仍在 <c>ChaosModeTask.SnowSeason.cs</c>；
/// 这里放 Python 的区域、关键字、按钮颜色判断，以及前往记忆之末 / 刷新用尽逃脱两条独立路由。
/// </summary>
public sealed partial class ChaosModeTask
{
    [ChaosGameText]
    private static readonly GameTextEntry[] SnowMemoryGameTexts =
    [
        // Python _get_game_text("记忆之末")；繁中服为「记忆的尽头」（zh_tw.py:22）。
        new("记忆之末", ["记忆之末", "記憶之末"], TraditionalOnly: ["记忆的尽头", "記憶的盡頭"]),
        // Python 字面量「记忆加工」；繁中服的「加工记忆」就是「记忆加工」（zh_tw.py:23）。
        new("记忆加工", ["记忆加工", "記憶加工"]),
        // Python 字面量「精密加工」「记忆雕琢」「雕琢记忆」；繁中服的「精密加工记忆」就是「记忆雕琢」（zh_tw.py:21）。
        new("精密加工", ["精密加工"]),
        new("记忆雕琢", ["记忆雕琢", "記憶雕琢"]),
        new("雕琢记忆", ["雕琢记忆", "雕琢記憶"]),
        // 繁中服「选择铭刻的记忆」为「选择刻印的记忆」（zh_tw.py:20）；中心词表只登记了字形变体。
        new("选择刻印的记忆", ["选择刻印的记忆", "選擇刻印的記憶"]),
    ];

    // Python handle_memory_card_select (utils_chaos.py:230)：标题区域。
    private static readonly RelativeRegion SnowMemorySelectTitleRegion = new(0.341, 0.011, 0.670, 0.171);

    // Python find_target_card (utils.py:474)：target 钉子标记搜索区域与点击偏移。
    private static readonly RelativeRegion SnowMemoryTargetRegion = new(0.090, 0.179, 0.927, 0.342);
    private const double SnowMemoryTargetClickOffsetX = -0.0975;
    private const double SnowMemoryTargetClickOffsetY = 0.2460;

    // Python _find_memory_refresh_actions (utils_chaos.py:198)：底部三列「重新搜索」所在区域。
    private static readonly RelativeRegion SnowMemoryRefreshRegion = new(0.109, 0.779, 0.880, 0.874);

    // Python handle_memory_card_select / handle_pending_memory_escape：右上角菜单按钮。
    private static readonly RelativePoint SnowMemoryEscapeMenuPoint = new(0.959, 0.053);

    /// <summary>Python 3 次检测（utils_chaos.py:243、143）：当前帧 + 再等 2 帧。</summary>
    private const int SnowMemoryLoadAttempts = 3;

    private const string SnowMemoryLoadWaitKey = "snow-memory-load-wait";
    private const string MemoryProcessRetryKey = "memory-process-retry";

    // Python handle_memory_process (utils_chaos.py:82-182)
    private static readonly RelativeRegion MemoryProcessTitleRegion = new(0.400, 0.070, 0.600, 0.175);
    private static readonly FeatureSearchRegion MemoryProcessCardRegion = new(0.095, 0.204, 0.887, 0.450);
    private static readonly RelativeRegion MemoryProcessConfirmRegion = new(0.780, 0.880, 0.995, 0.985);
    private static readonly RelativeRegion MemoryProcessConfirmColorRegion = new(0.800, 0.910, 0.980, 0.960);
    private static readonly RelativePoint MemoryProcessDismissPoint = new(0.500, 0.900);
    private static readonly RelativePoint MemoryProcessSkipPoint = new(0.762, 0.935);
    private static readonly RelativePoint MemoryProcessConfirmFallbackPoint = new(0.885, 0.935);

    // Python handle_precision_memory_process (utils_chaos.py:1374-1461)
    private static readonly RelativeRegion PrecisionMemoryTitleRegion = new(0.400, 0.080, 0.600, 0.170);
    private static readonly FeatureSearchRegion PrecisionMemoryCardRegion = new(0.366, 0.233, 0.639, 0.500);
    private static readonly RelativeRegion PrecisionMemoryProcessButtonRegion = new(0.020, 0.708, 0.315, 0.867);
    private static readonly RelativeRegion PrecisionMemoryButtonRegion = new(0.700, 0.730, 0.995, 0.870);

    /// <summary>
    /// C# 识别兜底：特征认不出中间的记忆卡时，按这个区域的 OCR 文字比对词条
    /// （去掉 y≈0.13 的标题横幅和底部按钮）。
    /// </summary>
    private static readonly RelativeRegion PrecisionMemoryCardTextRegion = new(0.366, 0.200, 0.639, 0.700);

    // Python handle_go_to_memory_end (utils_chaos.py:1323-1348)
    private static readonly RelativeRegion MemoryEndButtonRegion = new(0.740, 0.850, 0.995, 0.980);
    private static readonly RelativePoint MemoryEndFallbackPoint = new(0.881, 0.908);

    private sealed record MemoryCardText(string Name, string Description, RelativePoint ClickPoint);

    private sealed record MemoryActionButton(RelativePoint Point, bool Active, string Source);

    // ---------------------------------------------------------------- 关键字

    /// <summary>
    /// Python _get_memory_process_keywords (utils_chaos.py:52)：优先读「加工记忆词条」，
    /// 为空时改读「指定记忆卡牌」（C# 对应键「选择铭刻的记忆」）；按中英文逗号、分号拆开并去掉所有空白。
    /// </summary>
    private static IReadOnlyList<string> GetMemoryProcessKeywords(ChaosModePage page)
    {
        var raw = ReadMemoryKeywordItems(page, ChaosModeConfigSchema.SnowMemoryProcessKeywordsKey);
        if (raw.All(string.IsNullOrWhiteSpace))
        {
            raw = ReadMemoryKeywordItems(page, ChaosModeConfigSchema.SnowMemoryPriorityKey);
        }

        return SplitMemoryKeywords(raw);
    }

    /// <summary>
    /// 列表配置；导入的旧方案里也可能是一整段字符串（Python 的写法，可能是 string 或 JSON 字符串）。
    /// 其他类型当成空（Python k8）。
    /// </summary>
    private static IReadOnlyList<string> ReadMemoryKeywordItems(ChaosModePage page, string key)
    {
        var list = page.Context.Config.GetStringList(key);
        if (list.Count > 0)
        {
            return list;
        }

        var text = page.Context.GetTaskConfig(key, string.Empty);
        return string.IsNullOrWhiteSpace(text) ? [] : [text];
    }

    internal static IReadOnlyList<string> SplitMemoryKeywords(IEnumerable<string> items)
        => items
            .SelectMany(item => Regex.Split(item ?? string.Empty, "[,，;；]+"))
            .Select(StripWhitespace)
            .Where(keyword => keyword.Length > 0)
            .ToArray();

    /// <summary>
    /// Python _card_matches_memory_keywords (utils_chaos.py:71)：卡名 +「：:」+ 描述 去掉空白后，
    /// 按顺序找第一个是其子序列的关键字。
    /// </summary>
    internal static string? MatchMemoryKeyword(string name, string description, IReadOnlyList<string> keywords)
    {
        var combined = StripWhitespace($"{name}：:{description}");
        return keywords.FirstOrDefault(keyword =>
            keyword.Length > 0 && ChaosCardRecognition.IsSubsequence(keyword, combined));
    }

    private static string StripWhitespace(string value)
        => Regex.Replace(value ?? string.Empty, @"\s+", string.Empty);

    private static bool IsSnowMemoryProcessEnabled(ChaosModePage page)
        => page.Context.GetTaskConfig(ChaosModeConfigSchema.SnowMemoryProcessKey, false);

    // ---------------------------------------------------------------- 卡牌识别

    /// <summary>Python recognize_cards：按卡牌类型特征识别名称与描述。</summary>
    private static IReadOnlyList<MemoryCardText> RecognizeMemoryCards(
        ChaosModePage page,
        FeatureSearchRegion region)
        => page.Context.FeatureMatcher is null
            ? []
            : ChaosCardRecognition.Recognize(
                    page.Frame,
                    page.Recognized,
                    page.Context.FeatureMatcher,
                    region)
                .Select(card => new MemoryCardText(
                    card.Name,
                    card.Description,
                    new RelativePoint(card.X, card.Y).Clamp()))
                .ToArray();

    /// <summary>
    /// 加工记忆三选一的候选卡：先用 Python 的特征识别；特征一张都没认出时（C# 识别兜底）
    /// 用三列 OCR 候选的标题 + 描述。
    /// </summary>
    private static IReadOnlyList<MemoryCardText> ReadMemoryProcessCards(ChaosModePage page)
    {
        var cards = RecognizeMemoryCards(page, MemoryProcessCardRegion);
        if (cards.Count > 0)
        {
            return cards.Take(SnowMemorySlotLimit).ToArray();
        }

        return ReadSnowMemoryCandidates(page, includeRefreshButtons: false)
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.OcrText))
            .Select(candidate => new MemoryCardText(candidate.OcrText, candidate.Description, candidate.ClickPoint))
            .Take(SnowMemorySlotLimit)
            .ToArray();
    }

    // ---------------------------------------------------------------- 颜色判断

    /// <summary>
    /// Python _precision_button_active (utils_chaos.py:1352)：按钮文字框向外扩
    /// max(4px, 宽×0.015) / max(4px, 高×0.012)，平均颜色 红 − 蓝 ＞ 30 视为橙色可用。
    /// </summary>
    private static bool IsPrecisionButtonActive(BgraFrame frame, int x, int y, int width, int height)
    {
        var padX = Math.Max(4, (int)(frame.Width * 0.015));
        var padY = Math.Max(4, (int)(frame.Height * 0.012));
        var left = Math.Max(0, x - padX);
        var top = Math.Max(0, y - padY);
        var right = Math.Min(frame.Width, x + width + padX);
        var bottom = Math.Min(frame.Height, y + height + padY);
        return MeanRedMinusBlue(frame, left, top, right, bottom) is { } difference && difference > 30;
    }

    /// <summary>
    /// Python is_memory_confirm_orange (utils_chaos.py:107)：区域 (0.800, 0.910)-(0.980, 0.960)
    /// 平均颜色 红 − 蓝 ＞ 40。
    /// </summary>
    private static bool IsMemoryProcessConfirmOrange(ChaosModePage page)
    {
        var frame = page.Frame;
        var region = MemoryProcessConfirmColorRegion;
        return MeanRedMinusBlue(
                   frame,
                   (int)(region.Left * frame.Width),
                   (int)(region.Top * frame.Height),
                   (int)(region.Right * frame.Width),
                   (int)(region.Bottom * frame.Height)) is { } difference
               && difference > 40;
    }

    /// <summary>区域为空时返回 null（Python patch.size == 0 → 不可用）。</summary>
    private static double? MeanRedMinusBlue(BgraFrame frame, int left, int top, int right, int bottom)
    {
        left = Math.Clamp(left, 0, frame.Width);
        right = Math.Clamp(right, 0, frame.Width);
        top = Math.Clamp(top, 0, frame.Height);
        bottom = Math.Clamp(bottom, 0, frame.Height);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        long blue = 0;
        long red = 0;
        for (var row = top; row < bottom; row++)
        {
            var offset = (row * frame.Stride) + (left * 4);
            for (var column = left; column < right; column++)
            {
                blue += frame.Pixels[offset];
                red += frame.Pixels[offset + 2];
                offset += 4;
            }
        }

        var count = (double)(right - left) * (bottom - top);
        return (red - blue) / count;
    }

    private static bool IsLineButtonActive(ChaosModePage page, OcrTextLine line)
        => IsPrecisionButtonActive(page.Frame, line.Region.X, line.Region.Y, line.Region.Width, line.Region.Height);

    private static bool IsFeatureButtonActive(ChaosModePage page, FeatureBox box)
        => IsPrecisionButtonActive(page.Frame, box.X, box.Y, box.Width, box.Height);

    // ---------------------------------------------------------------- #21 加工记忆三选一

    private static bool ContainsMemoryProcessTerm(ChaosModePage page, string text)
        => ContainsSnowText(page, text, "加工记忆") || ContainsSnowText(page, text, "记忆加工");

    private static bool ContainsPrecisionTitleTerm(ChaosModePage page, string text)
        => ContainsSnowText(page, text, "精密加工记忆")
           || ContainsSnowText(page, text, "精密加工")
           || ContainsSnowText(page, text, "记忆雕琢");

    private static bool ContainsPrecisionButtonTerm(ChaosModePage page, string text)
        => ContainsSnowText(page, text, "精密加工记忆") || ContainsSnowText(page, text, "记忆雕琢");

    /// <summary>
    /// Python handle_memory_process (utils_chaos.py:82-87)：标题区域含「加工记忆 / 记忆加工」
    /// 且不含「精密加工 / 记忆雕琢」。C# 防护：记忆雕琢页面的「精密加工记忆」按钮可见时不算。
    /// </summary>
    private static bool IsMemoryProcessPickerTitlePage(ChaosModePage page)
    {
        var title = RegionText(page, MemoryProcessTitleRegion).Replace(" ", string.Empty, StringComparison.Ordinal);
        if (title.Length == 0 || ContainsPrecisionTitleTerm(page, title) || !ContainsMemoryProcessTerm(page, title))
        {
            return false;
        }

        return FindPrecisionMemoryButtonLine(page, MemoryActionTextRegion) is null;
    }

    /// <summary>Python find_confirm_btn (utils_chaos.py:96)：右下角含「确认」的文字框。</summary>
    private static OcrTextLine? FindMemoryProcessConfirmLine(ChaosModePage page)
        => page.Recognized.Lines.FirstOrDefault(line =>
            MemoryProcessConfirmRegion.Contains(line, page.Frame.Width, page.Frame.Height)
            && ContainsAny(page, line, "确认"));

    /// <summary>
    /// Python handle_memory_process (utils_chaos.py:117-137)：
    /// 没有确认按钮且卡 ≤ 1 张 = 新词条单卡展示，点 (0.5, 0.9) 返回；
    /// 确认按钮已变橙 = 已选中卡，点确认。
    /// </summary>
    private static async ValueTask<bool> TryHandleMemoryProcessResultAsync(
        ChaosModePage page,
        SnowSeasonPhase phaseBeforeFrame,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        var confirm = FindMemoryProcessConfirmLine(page);
        if (confirm is null)
        {
            // C# 防护：刚点「记忆加工」进来（PrecisionCardChoice）时卡面还在淡入；刚点了卡
            // （PrecisionEventSelected）时确认按钮还没出来。这两种情况少于 2 张卡也不当成单卡展示，
            // 交给后面的候选识别 / 确认等待。Python 在点击后固定等 1.5 / 0.8 秒再判断。
            if (phaseBeforeFrame is SnowSeasonPhase.PrecisionCardChoice or SnowSeasonPhase.PrecisionEventSelected)
            {
                return false;
            }

            var featureCards = RecognizeMemoryCards(page, MemoryProcessCardRegion).Count;
            var ocrCards = ReadSnowMemoryCandidates(page, includeRefreshButtons: false).Count;
            if (featureCards > 1 || ocrCards > 1)
            {
                return false;
            }

            page.Context.LogInfo("记忆加工页面：检测到新词条单卡展示界面，点击返回记忆雕琢界面。", "activity");
            state.SnowSeasonPhase = SnowSeasonPhase.None;
            state.SnowSeasonConfirmFrameSequence = 0;
            MarkSnowInput(state);
            await ClickPointAsync(page, MemoryProcessDismissPoint, "关闭新词条展示", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (state.SnowSeasonPhase is SnowSeasonPhase.PrecisionEventSelected or SnowSeasonPhase.PrecisionCardConfirmed
            || !IsMemoryProcessConfirmOrange(page))
        {
            return false;
        }

        page.Context.LogInfo("记忆加工页面：确认按钮已变黄激活，点击确认转换词条。", "activity");
        await ClickTextAsync(page, confirm, "确认转换加工记忆词条", cancellationToken)
            .ConfigureAwait(false);
        if (!state.LastClickBlocked)
        {
            state.SnowSeasonPhase = SnowSeasonPhase.PrecisionCardConfirmed;
            MarkSnowInput(state);
        }

        return true;
    }

    /// <summary>
    /// Python handle_memory_process (utils_chaos.py:139-182)：选命中加工记忆词条的卡，否则点跳过。
    /// 没有任何词条时也点跳过（与 Python 一致，不按位置选）。
    /// </summary>
    private static async ValueTask<bool> TryHandleMemoryProcessSelectionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        var keywords = GetMemoryProcessKeywords(page);
        var cards = ReadMemoryProcessCards(page);
        MemoryCardText? chosen = null;
        string? matchedKeyword = null;
        foreach (var card in cards)
        {
            matchedKeyword = MatchMemoryKeyword(card.Name, card.Description, keywords);
            if (matchedKeyword is not null)
            {
                chosen = card;
                break;
            }
        }

        if (chosen is null && cards.Count < SnowMemorySlotLimit)
        {
            var attempt = state.IncrementRecognitionMiss(MemoryProcessRetryKey);
            if (attempt < SnowMemoryLoadAttempts)
            {
                page.Context.LogInfo(
                    $"记忆加工页面：识别到 {cards.Count} 张卡且未命中词条，等待下一帧重新识别（{attempt}/{SnowMemoryLoadAttempts}）。",
                    "activity");
                return true;
            }
        }

        state.ResetRecognitionMiss(MemoryProcessRetryKey);
        if (chosen is null)
        {
            page.Context.LogInfo(
                keywords.Count == 0
                    ? "记忆加工页面：没有加工记忆词条，点击跳过返回记忆雕琢界面。"
                    : $"记忆加工页面：未匹配到目标加工记忆词条（{string.Join("、", keywords)}），点击跳过返回记忆雕琢界面。",
                "activity");
            state.SnowSeasonPhase = SnowSeasonPhase.None;
            MarkSnowInput(state);
            await ClickPointAsync(page, MemoryProcessSkipPoint, "跳过加工记忆", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        page.Context.LogInfo(
            $"记忆加工页面：命中加工记忆词条「{matchedKeyword}」，点击选择「{chosen.Name}」。",
            "activity");
        await ClickPointAsync(page, chosen.ClickPoint, $"选择加工记忆「{chosen.Name}」", cancellationToken)
            .ConfigureAwait(false);
        if (!state.LastClickBlocked)
        {
            state.SnowSelectedMemoryName = chosen.Name;
            state.SnowCardSelectionWaitLogged = false;
            state.SnowSeasonPhase = SnowSeasonPhase.PrecisionEventSelected;
            MarkSnowInput(state);
        }

        return true;
    }

    // ---------------------------------------------------------------- #34 记忆雕琢

    /// <summary>
    /// Python handle_precision_memory_process (utils_chaos.py:1388-1404)：⚙「加工记忆」开启、有词条、
    /// 本节点还没加工过时，看中间这张卡是否已命中词条；命中就记 memory_process_done，不用加工。
    /// 「加工记忆」开启但「加工记忆词条」和「选择铭刻的记忆」都为空时不加工（与 Python 一致）。
    /// </summary>
    private static bool DecideMemoryProcess(ChaosModePage page)
    {
        if (!IsSnowMemoryProcessEnabled(page))
        {
            return false;
        }

        var keywords = GetMemoryProcessKeywords(page);
        if (keywords.Count == 0)
        {
            page.Context.LogDebug("加工记忆已开启，但没有加工记忆词条，不做记忆加工，直接进行记忆雕琢。");
            return false;
        }

        var texts = RecognizeMemoryCards(page, PrecisionMemoryCardRegion)
            .Select(card => (card.Name, card.Description))
            .ToList();
        if (texts.Count == 0)
        {
            // C# 识别兜底：特征没认出卡时用中间区域的 OCR 文字。
            var centerText = RegionText(page, PrecisionMemoryCardTextRegion);
            if (centerText.Length > 0)
            {
                texts.Add((centerText, string.Empty));
            }
        }

        foreach (var (name, description) in texts)
        {
            if (MatchMemoryKeyword(name, description, keywords) is { } keyword)
            {
                page.Context.LogInfo(
                    $"当前记忆卡牌已命中加工记忆词条「{keyword}」，无需记忆加工，直接进行记忆雕琢。",
                    "activity");
                page.State.MemoryProcessDone = true;
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 「记忆加工」按钮：C# 模板优先；然后 Python 左下区域 (0.020, 0.708)-(0.315, 0.867) 的 OCR；
    /// 最后 C# 底部按钮带的 OCR（排除「精密加工记忆」）。Active = Python _precision_button_active。
    /// </summary>
    private static MemoryActionButton? FindMemoryProcessButton(ChaosModePage page)
    {
        var feature = FindFeatureOne(
            page,
            MemoryProcessFeatureName,
            MemoryActionRegion,
            MemoryActionThreshold,
            MemoryActionScales);
        if (feature is not null)
        {
            return new MemoryActionButton(
                new RelativePoint(feature.CenterX(page.Frame.Width), feature.CenterY(page.Frame.Height)),
                IsFeatureButtonActive(page, feature),
                "模板匹配");
        }

        var line = page.Recognized.Lines.FirstOrDefault(candidate =>
                       PrecisionMemoryProcessButtonRegion.Contains(candidate, page.Frame.Width, page.Frame.Height)
                       && ContainsMemoryProcessTerm(page, candidate.Text)
                       && !ContainsPrecisionButtonTerm(page, candidate.Text))
                   ?? page.Recognized.Lines
                       .Where(candidate =>
                           MemoryActionTextRegion.Contains(candidate, page.Frame.Width, page.Frame.Height)
                           && ContainsMemoryProcessTerm(page, candidate.Text)
                           && !ContainsPrecisionButtonTerm(page, candidate.Text))
                       .OrderByDescending(candidate => candidate.Score)
                       .FirstOrDefault();
        return line is null
            ? null
            : new MemoryActionButton(LineCenter(page, line), IsLineButtonActive(page, line), "OCR");
    }

    /// <summary>
    /// 「精密加工记忆」按钮：C# 模板优先；然后 Python 右下区域 R = (0.700, 0.730)-(0.995, 0.870)；
    /// 最后 C# 底部按钮带。
    /// </summary>
    private static MemoryActionButton? FindPrecisionMemoryButton(ChaosModePage page)
    {
        var feature = FindFeatureOne(
            page,
            MemoryFineProcessFeatureName,
            MemoryActionRegion,
            MemoryActionThreshold,
            MemoryActionScales);
        if (feature is not null)
        {
            return new MemoryActionButton(
                new RelativePoint(feature.CenterX(page.Frame.Width), feature.CenterY(page.Frame.Height)),
                IsFeatureButtonActive(page, feature),
                "模板匹配");
        }

        var line = FindPrecisionMemoryButtonLine(page, PrecisionMemoryButtonRegion)
                   ?? FindPrecisionMemoryButtonLine(page, MemoryActionTextRegion);
        return line is null
            ? null
            : new MemoryActionButton(LineCenter(page, line), IsLineButtonActive(page, line), "OCR");
    }

    private static OcrTextLine? FindPrecisionMemoryButtonLine(ChaosModePage page, RelativeRegion region)
        => page.Recognized.Lines
            .Where(line =>
                region.Contains(line, page.Frame.Width, page.Frame.Height)
                && ContainsPrecisionButtonTerm(page, line.Text))
            .OrderByDescending(line => line.Score)
            .FirstOrDefault();

    /// <summary>
    /// Python utils_chaos.py:1431-1440：雕琢按钮区域里出现「完成」= 精密加工已完成，交给「离开」。
    /// C# 也看底部按钮带的右半边（与按钮的 OCR 兜底区域一致）。
    /// </summary>
    private static OcrTextLine? FindPrecisionMemoryDoneLine(ChaosModePage page)
        => page.Recognized.Lines.FirstOrDefault(line =>
            ContainsAny(page, line, "完成")
            && (PrecisionMemoryButtonRegion.Contains(line, page.Frame.Width, page.Frame.Height)
                || (MemoryActionTextRegion with { Left = 0.5 }).Contains(line, page.Frame.Width, page.Frame.Height)));

    /// <summary>Python handle_precision_memory_process a2 (utils_chaos.py:1374-1377)：标题区域判断。</summary>
    private static bool HasPrecisionMemoryTitle(ChaosModePage page)
        => ContainsPrecisionTitleTerm(
            page,
            RegionText(page, PrecisionMemoryTitleRegion).Replace(" ", string.Empty, StringComparison.Ordinal));

    private static RelativePoint LineCenter(ChaosModePage page, OcrTextLine line)
        => new RelativePoint(
            (line.Region.X + (line.Region.Width / 2d)) / page.Frame.Width,
            (line.Region.Y + (line.Region.Height / 2d)) / page.Frame.Height).Clamp();

    // ---------------------------------------------------------------- #53 选择铭刻的记忆

    /// <summary>Python handle_memory_card_select (utils_chaos.py:230-232)：标题区域含「选择铭刻的记忆」。</summary>
    private static bool HasSnowMemorySelectTitle(ChaosModePage page)
    {
        var title = RegionText(page, SnowMemorySelectTitleRegion);
        return ContainsSnowText(page, title, "选择铭刻的记忆")
               || ContainsSnowText(page, title, "选择刻印的记忆");
    }

    private static OcrTextLine? FindSnowMemorySelectTitleLine(ChaosModePage page)
        => FindSnowLine(page, "选择铭刻的记忆") ?? FindSnowLine(page, "选择刻印的记忆");

    /// <summary>Python _find_memory_refresh_actions (utils_chaos.py:189-205)：刷新关键字。</summary>
    private static bool IsSnowMemoryRefreshText(ChaosModePage page, string text)
        => ContainsSnowText(page, text, "重新搜索")
           || ContainsSnowText(page, text, "刷新")
           // 繁中服「刷新」为「重新整理」（zh_tw.py:44）。
           || (IsTraditionalClient(page) && text.Contains("重新整理", StringComparison.Ordinal));

    private static bool IsTraditionalClient(ChaosModePage page)
        => string.Equals(
            page.Context.GetTaskConfig(GameLanguageKey, "简体中文"),
            TraditionalChinese,
            StringComparison.Ordinal);

    /// <summary>
    /// Python handle_memory_card_select (utils_chaos.py:246-255)：带 target 钉子标记的卡最优先，
    /// 点 target 中心 (x − 0.0975, y + 0.2460)，并清掉 memory_escape_pending / _memory_escape_tried_esc。
    /// </summary>
    private static async ValueTask<bool> TrySelectSnowMemoryTargetAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var target = FindFeatureOne(page, "target", SnowMemoryTargetRegion);
        if (target is null)
        {
            return false;
        }

        var state = page.State;
        ClearMemoryEscape(page);
        var point = new RelativePoint(
            target.CenterX(page.Frame.Width) + SnowMemoryTargetClickOffsetX,
            target.CenterY(page.Frame.Height) + SnowMemoryTargetClickOffsetY).Clamp();
        page.Context.LogInfo(
            $"记忆卡牌选择页面：检测到 target 卡牌（相似度={target.Confidence:0.0000}），优先选择。",
            "activity");
        await ClickPointAsync(page, point, "选择 target 铭刻记忆", cancellationToken)
            .ConfigureAwait(false);
        if (state.LastClickBlocked)
        {
            return true;
        }

        state.ResetRecognitionMiss(SnowMemoryLoadWaitKey);
        state.SnowSelectedMemoryName = "target";
        state.SnowCardSelectionWaitLogged = false;
        state.SnowSeasonPhase = SnowSeasonPhase.PlanCardSelected;
        MarkSnowInput(state);
        return true;
    }

    /// <summary>
    /// Python handle_memory_card_select (utils_chaos.py:270-277)：卡 ≥ 3 张且（刷新按钮 ≥ 3 个或三列都用尽）
    /// 才算加载完；否则最多再等 2 帧。C# 只在「没有可刷新的列」这一刻才等，不挡刷新点击。
    /// </summary>
    private static bool ShouldWaitForSnowMemoryLoad(
        ChaosModePage page,
        IReadOnlyList<SnowMemoryCandidate> candidates,
        IReadOnlyList<SnowMemoryCandidate> refreshCandidates)
    {
        var allExhausted = candidates.Count(candidate => candidate.RefreshRemaining == 0) >= SnowMemorySlotLimit;
        var loaded = candidates.Count >= SnowMemorySlotLimit
                     && (refreshCandidates.Count >= SnowMemorySlotLimit || allExhausted);
        if (loaded)
        {
            page.State.ResetRecognitionMiss(SnowMemoryLoadWaitKey);
            return false;
        }

        var attempt = page.State.IncrementRecognitionMiss(SnowMemoryLoadWaitKey);
        if (attempt >= SnowMemoryLoadAttempts)
        {
            page.State.ResetRecognitionMiss(SnowMemoryLoadWaitKey);
            return false;
        }

        page.Context.LogInfo(
            $"记忆卡牌选择页面：等待卡面与刷新按钮加载（第{attempt}次重试，当前卡面={candidates.Count}，刷新按钮={refreshCandidates.Count}）。",
            "activity");
        return true;
    }

    /// <summary>
    /// Python handle_memory_card_select (utils_chaos.py:293-311)：刷新用尽仍未命中目标 →
    /// memory_escape_pending = True；第一次点右上角试着直接呼出菜单，之后返回 false 交给随机选卡关弹窗。
    /// 与 Python 一致：「选择铭刻的记忆」留空时也退出本局重来。
    /// </summary>
    private static async ValueTask<bool> TryBeginSnowMemoryEscapeAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        state.MemoryEscapePending = true;
        if (state.MemoryEscapeTriedEsc)
        {
            page.Context.LogInfo(
                "记忆卡牌选择页面：弹窗内无法直接呼出菜单，先随机选择一张记忆关闭弹窗，随后退出本局重来。",
                "activity");
            return false;
        }

        state.MemoryEscapeTriedEsc = true;
        EnsureMemoryEscapeCommand(page);
        page.Context.LogInfo(
            "记忆卡牌选择页面：三列刷新次数已全部用完且未命中目标记忆卡牌，点击右上角尝试退出本局重来。",
            "activity");
        await ClickPointAsync(page, SnowMemoryEscapeMenuPoint, "点击右上角菜单尝试退出本局", cancellationToken)
            .ConfigureAwait(false);
        if (state.LastClickBlocked)
        {
            state.MemoryEscapeTriedEsc = false;
            return true;
        }

        MarkSnowInput(state);
        return true;
    }

    /// <summary>
    /// C# 的「逃脱」处理器只在命令总线有逃脱指令时点逃脱（否则点取消）。Python handle_escape 没有这个前提，
    /// 所以记忆逃脱在点菜单时补发一条指令；已有待处理指令时不重复发。
    /// </summary>
    private static void EnsureMemoryEscapeCommand(ChaosModePage page)
    {
        if (page.Commands.HasPendingEscape)
        {
            return;
        }

        page.Commands.Dispatch(new EscapeCommand("铭刻记忆刷新用尽未命中目标", DateTimeOffset.UtcNow));
        page.State.MemoryEscapeCommandDispatched = true;
    }

    /// <summary>
    /// Python 选到 target / 指定记忆卡牌时把 memory_escape_pending、_memory_escape_tried_esc 清回 False
    /// （utils_chaos.py:250、261）。C# 另外撤回自己发过、还没被逃脱路由用掉的逃脱指令，
    /// 免得之后在别的页面误点「逃脱」。
    /// </summary>
    private static void ClearMemoryEscape(ChaosModePage page)
    {
        var state = page.State;
        if (state.MemoryEscapeCommandDispatched && page.Commands.HasPendingEscape)
        {
            page.Commands.TryConsumeEscape(out _);
            page.Context.LogInfo("已选到目标记忆卡牌，撤回尚未执行的记忆逃脱指令。", "activity");
        }

        state.MemoryEscapePending = false;
        state.MemoryEscapeTriedEsc = false;
        state.MemoryEscapeCommandDispatched = false;
    }

    /// <summary>
    /// C# 防护（snow-season 路由优先级 4）：回到路线选择页面时，上一个节点的铭刻 / 加工记忆流程一定已经结束。
    /// 残留的 PlanCardSelected / PlanMemberChoice 会让之后任何带橙色底部「确认」的页面被当成记忆确认 /
    /// 主战员选择页（在别的页面上点主战员位置），所以在路线页清掉阶段。Python 没有阶段机，记忆页面都按标题认。
    /// </summary>
    private static void ClearSnowPhaseOnRoutePage(ChaosModePage page)
    {
        var state = page.State;
        if (state.SnowSeasonPhase == SnowSeasonPhase.None || !IsRouteSelectionPage(page))
        {
            return;
        }

        page.Context.LogDebug($"回到路线选择页面，清除残留的雪季阶段 {state.SnowSeasonPhase}。");
        state.SnowSeasonPhase = SnowSeasonPhase.None;
        state.SnowSeasonConfirmFrameSequence = 0;
        state.SnowCardSelectionWaitFrames = 0;
        state.SnowCardSelectionWaitLogged = false;
    }

    /// <summary>状态类日志：同一画面只写一次（Python 每次都写）。</summary>
    private static void LogSnowMemoryOnce(ChaosModePage page, string channel, string message)
    {
        if (page.State.ShouldLogState($"snow-memory-{channel}", page.Observation.StateKey.Value))
        {
            page.Context.LogInfo(message, "activity");
        }
    }

    /// <summary>
    /// Python #8 handle_close_page 排在所有记忆处理器前面：画面上有「点击屏幕」提示（雪季自己处理的
    /// 「点击屏幕可关闭」卡牌结果页除外）或 C# 的「点击空白」遮罩时，记忆页面让给 close-page 路由。
    /// </summary>
    private static bool ShouldYieldSnowMemoryPageToClosePage(ChaosModePage page)
        => FindTextAnywhere(page, GameText(page, "点击空白")) is not null
           || (FindTextAnywhere(page, GameText(page, "点击屏幕")) is not null
               && FindSnowResultSplashLine(page) is null);

    // ---------------------------------------------------------------- #80 刷新用尽后点菜单逃脱

    /// <summary>Python _get_current_hp_percent 的「读得到」判断（不写日志，供路由判断用）。</summary>
    private static bool HasReadableHp(ChaosModePage page)
    {
        var hpBox = FindBoxAtPoint(page, 0.209, 0.040);
        if (hpBox is null)
        {
            return false;
        }

        var match = Regex.Match(hpBox.Text, @"(\d+)/(\d+)");
        return match.Success
               && int.TryParse(match.Groups[2].Value, out var maxHp)
               && maxHp > 0;
    }

    /// <summary>Python handle_escape 的页面判断 (utils.py:6111)：(0.952, 0.928) 处含「逃脱 / 脱逃」。</summary>
    private static bool HasEscapeMenuButton(ChaosModePage page)
        => FindBoxAtPoint(page, 0.952, 0.928) is { } box
           && (ContainsAny(page, box, "逃脱") || ContainsAny(page, box, "脱逃"));

    /// <summary>Python handle_route_selection 的 memory_escape_pending 分支（utils.py:4574）。</summary>
    private static bool IsMemoryEscapeRoutePage(ChaosModePage page)
        => page.State.MemoryEscapePending && !page.State.IsEscaped && IsRouteSelectionPage(page);

    /// <summary>
    /// Python handle_pending_memory_escape (utils_chaos.py:332) 会点菜单的情况：待逃脱、本局没逃脱过、
    /// 顶部生命值可读。另外排除逃脱菜单本身（Python #79 handle_escape 排在前面）和中央确认弹窗
    /// （Python #16 handle_center_confirm 排在前面），这样路由提前也不会抢这两种页面。
    /// </summary>
    private static bool IsMemoryEscapeActionable(ChaosModePage page)
        => page.State.MemoryEscapePending
           && !page.State.IsEscaped
           && HasReadableHp(page)
           && !HasEscapeMenuButton(page)
           && FindCenterConfirmation(page) is null;

    /// <summary>Python handle_pending_memory_escape 的命中条件（a3 已逃脱时由处理器清标记）。</summary>
    private static bool IsPendingMemoryEscapePage(ChaosModePage page)
        => (page.State.MemoryEscapePending && page.State.IsEscaped) || IsMemoryEscapeActionable(page);

    /// <summary>
    /// 事件页面上的记忆逃脱：Python #80 排在 #83 handle_event_task 之前，C# 的 event-task 路由在 40，
    /// 所以单独一条 39 的路由，只认事件页面。
    /// </summary>
    private static bool IsPendingMemoryEscapeEventPage(ChaosModePage page)
        => IsMemoryEscapeActionable(page) && IsEventTaskPage(page);

    /// <summary>
    /// Python handle_pending_memory_escape (utils_chaos.py:332)，以及 handle_route_selection 里
    /// 「memory_escape_pending 时点右上角菜单」的分支（utils.py:4574，路线页不看生命值）。
    /// 菜单里的「逃脱」由 escape 路由（Python handle_escape）点击。
    /// </summary>
    private static async ValueTask<bool> HandlePendingMemoryEscapeAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var state = page.State;
        // a2 (utils_chaos.py:337)
        if (!state.MemoryEscapePending)
        {
            return false;
        }

        // a3 (utils_chaos.py:339)：已逃脱。Python handle_escape 点「逃脱」时同时清 _memory_escape_tried_esc；
        // C# 的逃脱处理器不认识记忆标记，在这里补清（逃脱指令已被逃脱处理器用掉）。
        if (state.IsEscaped)
        {
            state.MemoryEscapePending = false;
            state.MemoryEscapeTriedEsc = false;
            state.MemoryEscapeCommandDispatched = false;
            return false;
        }

        var onRoutePage = IsRouteSelectionPage(page);
        // a6 (utils_chaos.py:344)：顶部生命值读不到 = 还在弹窗里，等回到常规界面。
        // 路线页面（Python #4 分支）不看生命值。
        if (!onRoutePage && GetCurrentHpPercent(page) is null)
        {
            return false;
        }

        EnsureMemoryEscapeCommand(page);
        page.Context.LogInfo(
            onRoutePage
                ? "路线选择页面：因未刷到指定记忆卡牌，点击右上角菜单按钮执行退出重来。"
                : "未刷到指定记忆卡牌，触发退出战斗重来：点击右上角菜单按钮。",
            "activity");
        await ClickPointAsync(page, SnowMemoryEscapeMenuPoint, "点击右上角菜单执行记忆逃脱", cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // ---------------------------------------------------------------- #62 前往记忆之末

    /// <summary>Python handle_go_to_memory_end a1 (utils_chaos.py:1325-1333)：区域内含「记忆之末」的文字框。</summary>
    private static OcrTextLine? FindMemoryEndButtonLine(ChaosModePage page)
        => page.Recognized.Lines.FirstOrDefault(line =>
            MemoryEndButtonRegion.Contains(line, page.Frame.Width, page.Frame.Height)
            && ContainsSnowText(page, line.Text, "记忆之末"));

    /// <summary>Python handle_go_to_memory_end a4 (utils_chaos.py:1342)：区域文字拼起来去空格后含「记忆之末」。</summary>
    private static bool HasMemoryEndRegionText(ChaosModePage page)
        => ContainsSnowText(
            page,
            RegionText(page, MemoryEndButtonRegion).Replace(" ", string.Empty, StringComparison.Ordinal),
            "记忆之末");

    [ChaosFeatureRoutes("雪季记忆")]
    private static FrameRoute<ChaosModePage>[] 雪季记忆FeatureRoutes() =>
    [
        // Python #4 handle_route_selection 的 memory_escape_pending 分支：必须排在 route-selection(10) 之前，
        // 否则路线页会直接选下一个节点。和 route-selection 一样排在 close-page(5) 之后。
        // 用 8：9 是批次 D 的 immortal-recipe-collect（Python #9，本来就在 #4 之后）。
        Route("memory-escape-route-page", 8, IsMemoryEscapeRoutePage, HandlePendingMemoryEscapeAsync,
            featureId: ChaosFeatureFlags.SnowSeason),
        // Python #80 在事件页面上：#80 排在 #83 handle_event_task 之前，而 C# event-task 在 40。
        Route("pending-memory-escape-event", 39, IsPendingMemoryEscapeEventPage, HandlePendingMemoryEscapeAsync,
            featureId: ChaosFeatureFlags.SnowSeason),
        // Python #62：排在 #60 chaos-reward-settlement(365)、#61 chaos-reward-claim(366) 之后，
        // #63 continue(370) 之前。原来放在 snow-season(4) 里，会抢在领取奖励 / 只打第一层退出之前点掉。
        // 赛季门槛是 C# 的做法（雪季内容只在选了这个赛季时处理），Python 不看赛季。
        Route("memory-end", 368,
            page => IsSnowboundPromiseSeason(page) && IsSnowMemoryEndPage(page),
            HandleSnowMemoryEndAsync,
            featureId: ChaosFeatureFlags.SnowSeason),
        // Python #80：排在 #78 conquer-difficulty(480) 之后、#82 skip(490) / #84 held-cards(500) 之前。
        // #79 escape 在 C# 是 510，但这条路由不认带「逃脱」按钮的页面（IsMemoryEscapeActionable），
        // 所以不会抢逃脱菜单。
        Route("pending-memory-escape", 486, IsPendingMemoryEscapePage, HandlePendingMemoryEscapeAsync,
            featureId: ChaosFeatureFlags.SnowSeason)
    ];
}
