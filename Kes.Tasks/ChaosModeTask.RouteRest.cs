using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

/// <summary>
/// 批次 F1b：路线选择（Python #4 handle_route_selection，utils.py:4554）与休息（Python #26 handle_rest，
/// utils.py:4875）的辅助规则。处理器本身仍在原位置：路线选择在 ChaosModeTask.cs 的
/// <c>HandleRouteSelectionActionAsync</c>，休息在 ChaosModeTask.ShopRest.cs 的 <c>HandleRestAsync</c>。
/// </summary>
public sealed partial class ChaosModeTask
{
    private const string RestSpecialFlashRouteId = "rest-special-flash";

    [ChaosGameText]
    private static readonly GameTextEntry[] RouteRestGameTexts =
    [
        new("无法接收到梦境号", ["无法接收到梦境号", "無法接收到夢境號"])
    ];

    /// <summary>
    /// Python handle_rest 的第一个分支（special_flash_luosi，utils.py:4877）。C# 单独成一条路由，排在 #25 shop(100)
    /// 之后、#26 rest(110) 之前，等价于 Python 在 handle_rest 里先看它，且不改动休息处理器的入口。
    /// 有意差异：Python 的 handle_rest 不认页面、每帧都找这三个特征；C# 只在休息页（rest 路由的页面判断成立）上找。
    /// 路由谓词每帧都要算，三个特征在半屏区域里的模板匹配实测让每帧路由判断从约 270ms 涨到约 680ms，
    /// 截图帧总线测试因帧龄超限放弃点击；休息页判断用到的特征本帧已经算过，不增加开销。
    /// </summary>
    [ChaosFeatureRoutes("路线选择与休息")]
    private static FrameRoute<ChaosModePage>[] RouteRestFeatureRoutes() =>
    [
        Route(RestSpecialFlashRouteId, 109, HasRestSpecialFlash, HandleRestSpecialFlashAsync)
    ];

    // ── 路线选择 ────────────────────────────────────────────────────────

    /// <summary>Python recognize_map_connections 的默认小地图区域（utils.py:751）。</summary>
    private static readonly FeatureSearchRegion MinimapRegion = new(0.019, 0.633, 0.380, 0.972);

    /// <summary>右侧节点的特殊标志（utils.py:4662-4667），排序值见 SelectVisibleRouteNode。</summary>
    private static readonly string[] RouteSpecialFeatureNames = ["shop", "kalei", "seal", "hard"];

    /// <summary>
    /// Python handle_route_selection (utils.py:4724-4762)：小地图规划出下一步节点后，按图标中心 y 从上到下取右侧第
    /// next_row 个节点；类型相同、且特殊标志集合（小地图标志去掉 _in_map 后缀）完全相同才按规划走，否则返回 null 走兜底。
    /// </summary>
    private static RouteNode? ChoosePlannedRouteNode(
        IReadOnlyList<RouteNode> nodes,
        ChaosMapRoutePlan? routePlan,
        ChaosModePage page)
    {
        if (routePlan?.NextRow is not int nextRow)
        {
            page.Context.LogInfo("小地图路线规划失败，改用当前节点的路线优先级兜底");
            return null;
        }

        var visibleNodes = nodes
            .OrderBy(node => RelativeCenter(node.Box, page).Y)
            .ToArray();
        var plannedIndex = nextRow - 1;
        if (plannedIndex < 0 || plannedIndex >= visibleNodes.Length)
        {
            page.Context.LogInfo(
                $"小地图规划要求进入下一列第{nextRow}个节点，但当前仅识别到{visibleNodes.Length}个节点，改用优先级兜底");
            return null;
        }

        var plannedNode = visibleNodes[plannedIndex];
        var expectedSpecials = routePlan.NextSpecialFeatures
            .Select(RemoveInMapSuffix)
            .ToHashSet(StringComparer.Ordinal);
        var actualSpecials = plannedNode.SpecialFeatures.ToHashSet(StringComparer.Ordinal);
        var typeMatches = string.Equals(plannedNode.NodeType, routePlan.NextNodeType, StringComparison.Ordinal);
        var specialsMatch = expectedSpecials.SetEquals(actualSpecials);
        page.Context.LogInfo(
            $"小地图规划路线=[{string.Join(", ", routePlan.Route)}]，"
            + $"下一列第{nextRow}个节点，"
            + $"预计={routePlan.NextNodeType}+[{string.Join(", ", expectedSpecials.Order(StringComparer.Ordinal))}]，"
            + $"当前节点识别={plannedNode.NodeType}+[{string.Join(", ", actualSpecials.Order(StringComparer.Ordinal))}]");
        if (typeMatches && specialsMatch)
        {
            page.Context.LogInfo("小地图规划与当前节点识别一致，按规划结果进入", "activity");
            return plannedNode;
        }

        page.Context.LogInfo("小地图规划与当前节点识别不一致，改用当前节点的路线优先级兜底");
        return null;
    }

    /// <summary>Python <c>str.removesuffix("_in_map")</c>。</summary>
    internal static string RemoveInMapSuffix(string name)
        => name.EndsWith("_in_map", StringComparison.Ordinal) ? name[..^"_in_map".Length] : name;

    // ── 休息 ────────────────────────────────────────────────────────────

    /// <summary>Python _find_rest_feature 的搜索区域（utils.py:4855）。</summary>
    private static readonly RelativeRegion RestFeatureRegion = new(0.157, 0.503, 0.467, 0.863);

    /// <summary>Python handle_rest 的冥想区域（utils.py:4895）。</summary>
    private static readonly RelativeRegion RestMeditationRegion = new(0.671, 0.433, 0.945, 0.801);

    /// <summary>Python _wait_for_rest_confirm 的 OCR 区域（utils.py:4865）。</summary>
    private static readonly RelativeRegion RestConfirmRegion = new(0.170, 0.554, 0.855, 0.769);

    private static readonly Regex RestConfirmPattern = new("确认|確認|确定|確定", RegexOptions.CultureInvariant);

    /// <summary>Python handle_rest 的特殊闪光区域与特征（utils.py:4877-4880）。</summary>
    private static readonly RelativeRegion RestSpecialFlashRegion = new(0.219, 0.208, 0.786, 0.814);

    private static readonly string[] RestSpecialFlashFeatures =
        ["special_flash_luosi", "special_flash_luosi2", "special_flash_luosi3"];

    /// <summary>三个特殊闪光特征里相似度最高的一个（Python find_one 传特征名列表）。</summary>
    private static FeatureBox? FindRestSpecialFlash(ChaosModePage page)
        => RestSpecialFlashFeatures
            .SelectMany(name => FindFeatures(page, name, RestSpecialFlashRegion))
            .OrderByDescending(box => box.Confidence)
            .FirstOrDefault();

    private static bool HasRestSpecialFlash(ChaosModePage page)
        => IsRestOrMeditationPage(page) && FindRestSpecialFlash(page) is not null;

    // Python handle_rest (utils.py:4877-4888)：找到特殊闪光就点它的中心，返回 True。
    private static async ValueTask<bool> HandleRestSpecialFlashAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var special = FindRestSpecialFlash(page);
        if (special is null)
        {
            return false;
        }

        var center = RelativeCenter(special, page);
        page.Context.LogInfo(
            $"检测到特殊闪光「{special.FeatureName}」（置信度 {special.Confidence:P2}），点击",
            "activity");
        // 实机 2026-12-29：休息页的特殊闪光图标会闪，被拦 8 次、8 秒内全部重点成功，按动画页面处理。
        await ClickPointAsync(
                page,
                new RelativePoint(center.X, center.Y),
                "休息页面：点击特殊闪光",
                cancellationToken,
                animatedPage: true)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Python _find_rest_feature (utils.py:4853)：区域内相似度最高的 rest 图标，命中时记下相似度。</summary>
    private static FeatureBox? FindRestFeature(ChaosModePage page)
    {
        var rest = FindFeatureOne(page, "rest", RestFeatureRegion);
        if (rest is not null)
        {
            page.Context.LogDebug($"检测到rest特征，匹配置信度: {rest.Confidence:P2}");
        }

        return rest;
    }

    /// <summary>Python <c>"免费" in free_text</c>：区域拼接文字里含该词条（简繁字形都算）。</summary>
    private static bool ContainsGameText(ChaosModePage page, string text, string simplified)
        => GameText(page, simplified).Any(expected => text.Contains(expected, StringComparison.Ordinal));

    /// <summary>
    /// Python handle_rest (utils.py:4949-4953)：休息和冥想都能选时，读到血量且 ＜ 50% 选休息；
    /// 血量读不到（Python 返回 False）或 ≥ 50% 选冥想。
    /// </summary>
    internal static bool ChooseRestWhenBothAvailable(int? hpPercent)
        => hpPercent is int hp && hp < 50;

    /// <summary>Python <c>re.fullmatch(r"\d+", ...)</c>，只认 ASCII 数字（不接受正负号）。</summary>
    internal static bool IsAsciiDigits(string text)
        => text.Length > 0 && text.All(character => character is >= '0' and <= '9');

    /// <summary>Python _wait_for_rest_confirm (utils.py:4864)：确认区域里出现「确认/確認/确定/確定」。</summary>
    private static bool HasRestConfirmButton(ChaosModePage page)
        => FindOcrBoxes(page, RestConfirmRegion)
            .Any(line => RestConfirmPattern.IsMatch(line.Text));

    /// <summary>
    /// Python handle_rest (utils.py:4965-4967、4979-4981)：点了休息/冥想之后看到确认按钮，
    /// 写 flash_or_rest = False（本节点不再休息或冥想）。Python 在点击后阻塞等 2 秒；C# 不阻塞，
    /// 由 HandlePendingRestConfirmation 在点击后的每一帧调用，等待时长沿用 RestConfirmationTimeout。
    /// </summary>
    private static void MarkRestConsumedWhenConfirmVisible(ChaosModePage page)
    {
        if (!page.State.FlashOrRest || !HasRestConfirmButton(page))
        {
            return;
        }

        page.State.FlashOrRest = false;
        page.State.RestConsumedThisNode = true;
        page.Context.LogInfo("休息/冥想确认按钮已出现，本节点不再休息或冥想（flash_or_rest=False）", "activity");
    }
}
