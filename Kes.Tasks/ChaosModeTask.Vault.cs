using Automation.Core.Configuration;
using Automation.Core.Dispatching;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    private const string VaultInteriorEventIconFeatureName = "vault_event_icon";

    /// <summary>
    /// Event icons whose artwork changes every run: matched by their white glyph only, so the
    /// varying background contributes nothing.
    /// </summary>
    private const string VaultInteriorGlyphIconFeatureName = "memory_fragment_icon";
    private const double VaultInteriorEventIconThreshold = 0.78;
    private const int VaultInteriorEventIconDedupPixels = 8;
    private const string VaultInteriorEventIconActionKind = "vault_event_icon";
    private const string VaultInteriorF1ActionKind = "f1";

    private static readonly string[] VaultInteriorTextFragments =
    [
        "塞满了宝物",
        "塞滿了寶物",
        "奢华空间",
        "奢華空間"
    ];

    // 宝库房间主区域。不能扫到底部选项条，否则宝库图标模板可能命中“离开”。
    private static readonly RelativeRegion VaultInteriorEventIconRegion =
        new(0.05, 0.08, 0.95, 0.840);

    private static bool IsVaultEntryEventOption(EventOption option)
    {
        var description = NormalizeVaultText(option.Description);
        var hasEnter = description.Contains("进入", StringComparison.Ordinal)
                       || description.Contains("進入", StringComparison.Ordinal);
        var hasVault = description.Contains("宝库", StringComparison.Ordinal)
                       || description.Contains("寶庫", StringComparison.Ordinal);
        return hasEnter && hasVault;
    }

    private static void MarkVaultEntryPending(ChaosModePage page)
    {
        page.State.VaultEntryClicked = true;
        page.State.VaultEntryFingerprint = page.Observation.Fingerprint.Value;
        page.State.ResetVaultInteriorAction();
        page.State.VaultInteriorClickedEventIcons.Clear();
    }

    private static bool ShouldHandleVaultInteriorAction(ChaosModePage page)
    {
        if (page.Context.UiProfile != UiProfile.WindowsPc)
        {
            return false;
        }

        var fingerprint = page.Observation.Fingerprint.Value;
        if (page.State.VaultInteriorActionSent
            && string.Equals(
                page.State.VaultInteriorActionFingerprint,
                fingerprint,
                StringComparison.Ordinal))
        {
            return true;
        }

        return IsVaultInteriorContext(page, fingerprint);
    }

    private static async ValueTask<bool> HandleVaultInteriorActionAsync(
        ChaosModePage page,
        CancellationToken cancellationToken)
    {
        var fingerprint = page.Observation.Fingerprint.Value;
        if (page.State.VaultInteriorActionSent
            && string.Equals(
                page.State.VaultInteriorActionFingerprint,
                fingerprint,
                StringComparison.Ordinal))
        {
            var observedFrames = page.FrameSequence - page.State.VaultInteriorActionFrameSequence;
            if (observedFrames <= GetActionRecoveryWaitFrames(page))
            {
                page.Context.LogDebug(
                    $"宝库内部已{DescribeVaultInteriorAction(page.State.VaultInteriorActionKind)}，等待页面响应。");
                return true;
            }

            page.Context.LogInfo(
                $"宝库内部{DescribeVaultInteriorAction(page.State.VaultInteriorActionKind)}后等待 {observedFrames} 帧仍无页面变化，释放当前动作并允许后续帧重新判断。",
                "warning");
            page.State.ResetVaultInteriorAction();
            return false;
        }

        if (!IsVaultInteriorContext(page, fingerprint))
        {
            return false;
        }

        var eventIcon = FindNextVaultInteriorEventIcon(page);
        if (eventIcon is not null)
        {
            MarkVaultInteriorAction(
                page,
                fingerprint,
                VaultInteriorEventIconActionKind);
            page.State.VaultInteriorClickedEventIcons.Add(
                new VaultInteriorEventIconPoint(eventIcon.X, eventIcon.Y));

            page.Context.LogInfo(
                $"宝库内部检测到未处理的事件小图标，相似度={eventIcon.Confidence:0.0000}，优先点击；当前不按 F1。",
                "activity");
            await ClickFeatureAsync(
                    page,
                    eventIcon,
                    "点击宝库内部事件小图标",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        MarkVaultInteriorAction(page, fingerprint, VaultInteriorF1ActionKind);
        page.Context.LogInfo(
            "宝库内部未找到尚未点击的事件小图标，按 F1 兜底；当前内部帧只下发一次。",
            "activity");
        await PressKeyAsync(
                page,
                InputKey.F1,
                "宝库内部按 F1 兜底",
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static void ResolveVaultInteriorResponse(ChaosModePage page)
    {
        if (!page.State.VaultInteriorActionSent)
        {
            return;
        }

        if (string.Equals(
                page.State.VaultInteriorActionFingerprint,
                page.Observation.Fingerprint.Value,
                StringComparison.Ordinal))
        {
            return;
        }

        var action = DescribeVaultInteriorAction(page.State.VaultInteriorActionKind);
        if (IsVaultInteriorRoomPage(page))
        {
            page.Context.LogInfo(
                $"宝库内部页面已响应{action}，继续判断当前宝库页面。",
                "activity");
            page.State.ResetVaultInteriorAction();
            return;
        }

        page.Context.LogInfo(
            $"宝库内部页面已响应{action}，恢复常规消费者路由。",
            "activity");
        page.State.ResetVaultFlow();
    }

    private static FeatureBox? FindNextVaultInteriorEventIcon(ChaosModePage page)
    {
        var icons = FindFeatures(
                        page,
                        VaultInteriorEventIconFeatureName,
                        VaultInteriorEventIconRegion,
                        VaultInteriorEventIconThreshold)
                    .Concat(FindFeatures(
                        page,
                        VaultInteriorGlyphIconFeatureName,
                        VaultInteriorEventIconRegion,
                        VaultInteriorEventIconThreshold))
                    .OrderByDescending(feature => feature.Confidence);
        foreach (var eventIcon in icons)
        {
            var alreadyClicked = page.State.VaultInteriorClickedEventIcons.Any(point =>
                Math.Abs(eventIcon.X - point.X) <= VaultInteriorEventIconDedupPixels
                && Math.Abs(eventIcon.Y - point.Y) <= VaultInteriorEventIconDedupPixels);
            if (!alreadyClicked)
            {
                return eventIcon;
            }
        }

        return null;
    }

    private static void MarkVaultInteriorAction(
        ChaosModePage page,
        string fingerprint,
        string actionKind)
    {
        page.State.VaultInteriorActionSent = true;
        page.State.VaultInteriorActionKind = actionKind;
        page.State.VaultInteriorActionFingerprint = fingerprint;
        page.State.VaultInteriorActionFrameSequence = page.FrameSequence;
    }

    private static string DescribeVaultInteriorAction(string actionKind)
        => string.Equals(
            actionKind,
            VaultInteriorEventIconActionKind,
            StringComparison.Ordinal)
            ? "点击事件小图标"
            : "按 F1";

    private static bool IsVaultInteriorContext(ChaosModePage page, string fingerprint)
        => IsVaultInteriorRoomPage(page)
           || (page.State.VaultEntryClicked
               && !string.Equals(
                   page.State.VaultEntryFingerprint,
                   fingerprint,
                   StringComparison.Ordinal)
               && RecognizeEventOptions(page).Any(IsVaultEndEventOption));

    private static bool IsVaultInteriorRoomPage(ChaosModePage page)
        => page.Recognized.Lines.Any(line =>
            VaultInteriorTextFragments.Any(fragment =>
                line.Text.Contains(fragment, StringComparison.Ordinal)));

    private static bool IsVaultEndEventOption(EventOption option)
    {
        var description = NormalizeVaultText(option.Description);
        return description.Contains("离开", StringComparison.Ordinal)
               && (description.Contains("事件结束", StringComparison.Ordinal)
                   || description.Contains("活动结束", StringComparison.Ordinal));
    }

    private static string NormalizeVaultText(string value)
        => value.Replace(" ", string.Empty, StringComparison.Ordinal);

    [ChaosFeatureRoutes("宝库")]
    private static FrameRoute<ChaosModePage>[] 宝库FeatureRoutes() =>
    [
        Route("vault-interior-action", 15, ShouldHandleVaultInteriorAction, HandleVaultInteriorActionAsync,
                useActionBoundary: false,
                allowFallbackWhenUnhandled: false)
    ];
}
