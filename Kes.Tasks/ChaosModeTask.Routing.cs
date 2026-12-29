using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Vision;
using Kes.Tasks.Configuration;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>
    /// All routes: feature contributions (discovered by <see cref="ChaosFeatureRoutesAttribute"/>)
    /// plus the legacy table below. The router sorts by priority, so concatenation order does not
    /// matter as long as priorities stay unique per feature.
    /// </summary>
    private static FrameRoute<ChaosModePage>[] CreateFrameRoutes()
        => [.. CollectFeatureRoutes(), .. LegacyFrameRoutes()];

    /// <summary>
    /// Invokes every <see cref="ChaosFeatureRoutesAttribute"/> method and flattens the result.
    /// Reflection keeps the registry open: a new feature only adds its own file and a method.
    /// </summary>
    private static FrameRoute<ChaosModePage>[] CollectFeatureRoutes()
    {
        var routes = new List<FrameRoute<ChaosModePage>>();
        var methods = typeof(ChaosModeTask)
            .GetMethods(
                System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttributes(
                typeof(ChaosFeatureRoutesAttribute),
                inherit: false).Length > 0)
            .OrderBy(method => method.MetadataToken)
            .ToArray();
        foreach (var method in methods)
        {
            if (method.Invoke(null, null) is FrameRoute<ChaosModePage>[] contributed)
            {
                routes.AddRange(contributed);
            }
        }

        return routes.ToArray();
    }

    /// <summary>
    /// 路由顺序规则：具体页面（卡牌奖励、选卡、装备、雪季…）优先级高；只有"通用兜底"才排在
    /// 最后（shared-confirmation 600、confirm 601）。这样任何通用按钮判定都不会抢走专用页面，
    /// 专用页面处理不了时才会落到兜底/错误处理。
    /// </summary>
    private static FrameRoute<ChaosModePage>[] LegacyFrameRoutes() =>
    [
        Route(ClosePageConsumerId, 5,
            page => (FindTextAnywhere(page, GameText(page, "点击屏幕")) is not null
                     && !IsSnowSeasonPage(page))
                    // 精密加工记忆 may end on a "点击空白退出" overlay, including during the
                    // snow season, so that variant is matched regardless of the season.
                    || FindTextAnywhere(page, GameText(page, "点击空白")) is not null,
            HandleClosePageAsync,
            allowFallbackWhenUnhandled: false,
            actionRetryAfterFrames: GetActionRetryAfterFrames,
            isPriorityOverlay: true),
        
        Route("route-selection", 10, IsRouteSelectionPage, HandleRouteSelectionActionAsync),
        
        Route("refine-equipment-credit", 20,
            page => HasContainedTextAtPoint(page, 0.598, 0.635, "以信用点接收"),
            HandleRefineEquipmentCreditAsync),
        Route("validation-card-prompt", 30,
            page => page.Recognized.Lines.Any(line =>
                line.Text.Contains("不使用战利品验证卡", StringComparison.Ordinal)
                || line.Text.Contains("不使用戰利品驗證卡", StringComparison.Ordinal)),
            HandleValidationCardPromptAsync),
        Route("event-task", 40, IsEventTaskPage, HandleEventTaskAsync,
            actionRetryAfterFrames: GetActionRetryAfterFrames),
        Route("shared-confirmation", 50,
            page => FindCenterConfirmation(page) is not null,
            HandleSharedConfirmationAsync,
            useActionBoundary: false),
        Route("confirm", 601, ShouldHandleConfirmButton, HandleConfirmAsync,
            allowFallbackWhenUnhandled: true,
            actionRetryAfterFrames: GetActionRetryAfterFrames),
        Route("main-member-flash", 52, IsMainMemberFlashPage, HandleMainMemberFlashAsync,
            useActionBoundary: false),
        
        
        
        Route("convert", 90,
            page => HasTextAtPoint(page, 0.945, 0.918, "转换"),
            HandleConvertAsync),
        
        Route(RestConsumerId, 110, IsRestOrMeditationPage, HandleRestAsync,
            allowFallbackWhenUnhandled: true),
        
        
        Route("three-choice-remove", 140, IsThreeChoiceRemovePage, HandleThreeChoiceCardRemoveAsync,
            allowFallbackWhenUnhandled: true),
        
        Route("reflash", 160,
            page => HasTextAtPoint(page, 0.945, 0.918, "重新闪光"),
            HandleReflashAsync),
        Route("grant-flash", 170,
            page => HasExactTextAtPoint(page, 0.945, 0.918, "赋予闪光"),
            HandleGrantFlashAsync),
        Route("copy", 180,
            page => HasExactTextAtPoint(page, 0.945, 0.918, "复制"),
            HandleCopyAsync),
        // 批次 W2（实机 2026-12-28 23:55、2026-12-29 00:12）：刚点了德朗商店入口、商店页还没出来时，
        // 过渡帧上 rest 谓词不命中、右下角仍是「离开」，点下去正好落在商店页的「离开」上，入口被打掉，
        // 之后白等 10 秒超时。和 skip 一样，商店入口过渡期间不认这个按钮。
        Route("leave", 190,
            page => !IsShopEntryTransitionPending(page)
                    && HasTextAtPoint(page, 0.945, 0.918, "离开"),
            HandleLeaveAsync),
        Route("mental-breakdown", 200,
            page => HasContainedTextAtPoint(page, 0.496, 0.186, "精神崩溃发生"),
            HandleMentalBreakdownAsync),
        Route("expedition-result", 210, IsExpeditionResultPage, HandleExpeditionResultAsync),
        Route("next-step", 220, IsNextStepPage, HandleNextStepAsync),
        Route("craft", 230,
            page => HasExactTextAtPoint(page, 0.938, 0.903, "合成"),
            HandleCraftAsync),
        Route("select", 240,
            page => HasExactTextAtPoint(page, 0.945, 0.918, "选择"),
            HandleSelectAsync),
        Route("go-to-chaos-core", 250,
            page => HasTextAtPoint(page, 0.945, 0.918, "前往卡厄思核心"),
            HandleGoToChaosCoreAsync),
        Route("equipment-recast", 260,
            page => HasContainedTextAtPoint(page, 0.501, 0.128, "装备重铸"),
            HandleEquipmentRecastAsync),
        Route("minimizemap", 270,
            page => FindFeatureOne(page, "minimizemap") is not null,
            HandleMinimizemapAsync),
        Route("weakness-info", 280,
            page => HasContainedTextAtPoint(page, 0.387, 0.107, "弱点"),
            HandleWeaknessInfoAsync),
        Route("non-battle", 285, IsNonBattlePage, HandleNonBattlePageAsync),
        Route("battle-crash", 290, IsBattleCrashPage, HandleBattleCrashAsync),
        Route("battle-auto-check", 295, IsBattleAutoCheckPage, HandleBattleAutoCheckAsync,
            useActionBoundary: false),
        Route("settlement", 300,
            page => HasTextAtPoint(page, 0.941, 0.917, "结算"),
            HandleSettlementAsync),
        Route("destiny-choice", 310, HasDestinyPrompt, HandleDestinyChoiceAsync),
        
        
        
        
        Route("convert-card", 350,
            page => HasContainedTextAtPoint(page, 0.226, 0.046, "转换的卡牌"),
            HandleConvertCardAsync),
        Route("discovery-select", 355, IsDiscoverySelectPage, HandleDiscoverySelectAsync),
        Route("negotiation", 360,
            page => HasTextAtPoint(page, 0.498, 0.683, "失败"),
            HandleNegotiationAsync),
        Route("chaos-reward-settlement", 365,
            page => HasContainedTextAtPoint(page, 0.552, 0.067, "结算"),
            HandleChaosRewardSettlementAsync),
        Route("chaos-reward-claim", 366,
            page => HasContainedTextAtPoint(page, 0.568, 0.711, "获得"),
            HandleChaosRewardClaimAsync),
        Route("continue", 370,
            page => HasTextInRegion(page, new RelativeRegion(0.459, 0.858, 0.992, 0.988), "继续"),
            HandleContinueAsync),
        Route("enter", 380,
            page => HasTextInRegion(page, new RelativeRegion(0.017, 0.771, 0.996, 0.992), "进入"),
            HandleEnterAsync),
        
        Route("flash-effect", 364, IsFlashEffectPage, HandleFlashEffectAsync, allowFallbackWhenUnhandled: true),
        Route("treating", 410,
            page => FindTextAnywhere(page, GameText(page, "选择哪种方法进行治疗")) is not null,
            HandleTreatingAsync),
        Route("treat-approve", 420,
            page => FindTextAnywhere(page, GameText(page, "点击批准")) is not null,
            HandleTreatApproveAsync),
        Route("zero-system-home", 430, IsZeroSystemHomePage, HandleZeroSystemHomeAsync),
        Route("codex-search", 440,
            page => HasTextAtPoint(page, 0.5, 0.438, "法典"),
            HandleCodexSearchAsync),
        Route("expedition-unlock", 450,
            page => HasContainedTextAtPoint(page, 0.5, 0.151, "解锁的探险记录"),
            HandleExpeditionUnlockAsync),
        Route("memory-elimination", 460,
            page => HasContainedTextAtPoint(page, 0.589, 0.703, "记忆消除"),
            HandleMemoryEliminationAsync),
        Route("chaos-craft", 470, IsChaosCraftPage, HandleChaosCraftAsync),
        Route("conquer-difficulty", 480,
            page => HasContainedTextAtPoint(page, 0.502, 0.572, "征服新难度"),
            HandleConquerDifficultyAsync),
        
        Route("held-cards", 500,
            page => HasTextAtPoint(page, 0.5, 0.056, "持有卡牌"),
            HandleHeldCardsPageAsync),
        Route("escape", 510, ShouldHandleEscapePage, HandleEscapeAsync),
        Route("stage-end-data-details", 520, IsStageEndDataDetailsPage, HandleStageEndDataDetailsAsync)
    ];

    /// <summary>Route id + priority, used by the tests that forbid priority collisions.</summary>
    internal static IReadOnlyList<(string Id, int Priority)> GetFrameRoutePriorities()
        => CreateFrameRoutes()
            .Select(route => (route.Id, route.Priority))
            .ToArray();

    internal static IReadOnlyList<(string Id, bool AllowFallbackWhenUnhandled)> GetFrameRouteFallbackContracts()
        => CreateFrameRoutes()
            .Select(route => (route.Id, route.AllowFallbackWhenUnhandled))
            .ToArray();

    private static FrameRoute<ChaosModePage> Route(
        string id,
        int priority,
        Func<ChaosModePage, bool> matches,
        Func<ChaosModePage, CancellationToken, ValueTask<bool>> handler,
        bool useActionBoundary = true,
        // 对应 Python PAGE_HANDLERS：处理器返回 False 后继续尝试后续页面处理器。
        bool allowFallbackWhenUnhandled = true,
        bool expectsCenterConfirmation = false,
        Func<ChaosModePage, int>? actionRetryAfterFrames = null,
        bool isPriorityOverlay = false,
        Func<ChaosModePage, int>? actionMaxAttempts = null,
        string? featureId = null)
        => new(
            id,
            priority,
            page => IsRouteAllowedByRouteGroup(page, id)
                    && (featureId is null || IsFeatureEnabled(page, featureId))
                    && matches(page),
            handler,
            useActionBoundary,
            allowFallbackWhenUnhandled,
            expectsCenterConfirmation,
            actionRetryAfterFrames ?? GetActionRecoveryWaitFrames,
            isPriorityOverlay,
            PageActionMaxAttempts,
            actionMaxAttempts ?? GetActionMaxAttempts);

    private static int GetActionRetryAfterFrames(ChaosModePage page)
        => Math.Clamp(
            page.Context.GetTaskConfig(
                ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey,
                2),
            1,
            10);

    private static int GetActionRecoveryWaitFrames(ChaosModePage page)
        => Math.Clamp(
            page.Context.GetTaskConfig(
                ChaosModeConfigSchema.ActionRecoveryWaitFramesKey,
                5),
            2,
            20);

    private static int GetActionMaxAttempts(ChaosModePage page)
        => Math.Clamp(
            page.Context.GetTaskConfig(
                ChaosModeConfigSchema.ActionMaxAttemptsKey,
                5),
            2,
            10);

    private static bool HasExactTextAtPoint(
        ChaosModePage page,
        double x,
        double y,
        string expected)
    {
        var line = FindBoxAtPoint(page, x, y);
        return line is not null
               && string.Equals(line.Text.Trim(), expected, StringComparison.Ordinal);
    }

    private static bool HasTextAtPoint(
        ChaosModePage page,
        double x,
        double y,
        string expected)
        => FindBoxAtPoint(page, x, y) is { } line && MatchesAny(page, line, expected);

    private static bool HasExactGameTextAtPoint(
        ChaosModePage page,
        double x,
        double y,
        string expected)
        => FindBoxAtPoint(page, x, y) is { } line
           && GameText(page, expected).Any(text => string.Equals(line.Text.Trim(), text, StringComparison.Ordinal));
    private static bool HasContainedTextAtPoint(
        ChaosModePage page,
        double x,
        double y,
        string expected)
        => FindBoxAtPoint(page, x, y) is { } line && ContainsAny(page, line, expected);

    private static bool ShouldHandleConfirmButton(ChaosModePage page)
    {
        // 主战员选择是有状态流程，选择与确认必须由同一消费者闭环处理。
        if (IsCopyMemberPage(page)
            || IsMainMemberFlashPage(page)
            || HasContainedTextAtPoint(page, 0.863, 0.133, "请选择要接受卡牌的主战员"))
        {
            return false;
        }

        var line = FindText(
            page,
            new RelativeRegion(0.267, 0.867, 0.991, 0.979),
            GameText(page, "确认"));
        if (line is null)
        {
            return false;
        }

        // 选卡类页面有自己的处理器（card-reward / select-card）：它们的确认按钮在"还没选卡"
        // 时是灰的，confirm 路由抢过去就只会一直"确认按钮未激活，跳过点击"。
        if (IsCardRewardPage(page) || IsSelectCardPage(page))
        {
            return false;
        }

        return IsButtonActive(page.Frame, line)
               || !HasTextAtPoint(page, 0.499, 0.126, "装备");
    }

    private static bool HasTextInRegion(
        ChaosModePage page,
        RelativeRegion region,
        string expected)
        => FindText(page, region, GameText(page, expected)) is not null;

    private static bool IsCardRewardPage(ChaosModePage page)
    {
        // The assignment variant ("请选择要接受卡牌的主战员") shares the 卡牌奖励 title but has
        // no choice to make: the card is already awarded and only a member pick is left. It is
        // owned by card-assign; letting card-reward match it made the bot hunt for a 跳过
        // button for several rounds.
        if (HasContainedTextAtPoint(page, 0.863, 0.133, "请选择要接受卡牌的主战员"))
        {
            return false;
        }

        var title = RegionText(page, new RelativeRegion(0.345, 0.012, 0.642, 0.141));
        return title.Contains("卡牌奖励", StringComparison.Ordinal)
               || title.Contains("获得卡牌", StringComparison.Ordinal);
    }

    private static bool IsEventTaskPage(ChaosModePage page)
    {
        var bottom = FindBoxAtPoint(page, 0.516, 0.971);
        if (bottom is not null && Regex.IsMatch(bottom.Text, @"\d+/\d+"))
        {
            return false;
        }

        // Python handle_event_task (utils.py:4071-4091)：任务奖励图标在 (0.434, 0.292)-(0.979, 0.688) 内找。
        // 谓词每帧都算，这里只用原来的 taskreward 一个模板；task_reward2 / taskreward3 / treasure2 / treasure3
        // 由处理器在本路由内检查，只有这些图标、没有选项的页面由排在后面的 event-task-reward-icon 处理。
        return RecognizeEventOptions(page).Count > 0
               || FindFeatureOne(page, "taskreward", EventTaskRewardRegion) is not null;
    }

    private static bool IsEquipmentPage(ChaosModePage page)
    {
        // 批次 W1（实机 2026-12-28 23:35:39）：顶部有「请选择N张…卡牌」提示的是选卡页，卡牌类型文字
        // （「强化」）会命中装备词典，装备路由不能认领。
        if (IsCardSelectionPromptPage(page))
        {
            return false;
        }

        // The title sits at y~0.155 in some layouts; a single-point check missed it and the
        // frame fell through to the generic 确认 route, which then refused to click a grey
        // button forever. Search the whole title band instead.
        var hasTitle = HasTextAtPoint(page, 0.499, 0.126, "装备")
                       || HasTextInRegion(
                           page,
                           new RelativeRegion(0.34, 0.10, 0.66, 0.20),
                           "装备");
        var hasInstallLayout = IsEquipmentInstallPage(page);
        // 装备消费者只能认领有明确装备页面证据的帧。
        // 装备页从选人到确认都由同一个消费者处理，避免旧帧确认证据跨路由误点。
        return hasTitle || hasInstallLayout;
    }

    private static bool IsBossEquipmentRewardPage(ChaosModePage page)
    {
        // The equipment reward overlay appears before the normal equipment choice page.
        // Its right-side category label is not an equipment page title.
        var hasRewardSummary = HasContainedTextAtPoint(page, 0.866, 0.208, "\u672A\u53D1\u73B0\u7684\u95EA\u5149");
        var hasEquipmentCategory = FindOcrBoxes(
                page,
                new RelativeRegion(0.820, 0.180, 0.970, 0.550))
            .Any(line => line.Text.Contains("\u88C5\u5907", StringComparison.Ordinal));
        var hasClaimButton = HasTextAtPoint(page, 0.932, 0.916, "\u83B7\u5F97");
        var hasSkipButton = HasTextAtPoint(page, 0.736, 0.916, "\u8DF3\u8FC7");
        var hasCenteredEquipmentTitle = HasExactTextAtPoint(page, 0.499, 0.126, "\u88C5\u5907");
        var hasInstallPrompt = HasContainedTextAtPoint(page, 0.921, 0.135, "\u8BF7\u9009\u62E9\u4E3B\u6218\u5458");

        return hasRewardSummary
               && hasEquipmentCategory
               && hasClaimButton
               && hasSkipButton
               && !hasCenteredEquipmentTitle
               && !hasInstallPrompt;
    }

    private static bool IsEquipmentInstallPage(ChaosModePage page)
    {
        // 批次 W1（实机 2026-12-28 23:35:39）：所有选卡页（「请选择N张…卡牌」）都不是安装装备界面，
        // 不只是「重新闪光」页——「赋予闪光」页上卡牌类型「强化」命中了装备词典。
        if (IsCardSelectionPromptPage(page))
        {
            return false;
        }

        // The re-flash picker shows member columns and card names; one card name also exists in
        // the equipment catalog, so the "equipment name in this region" check below matched it
        // and the bot waited forever for install targets. Never treat that page as an install
        // page.
        if (page.Recognized.Lines.Any(line =>
                line.Text.Contains("重新闪光", StringComparison.Ordinal)
                || line.Text.Contains("重新閃光", StringComparison.Ordinal)
                || line.Text.Contains("想要重新闪光", StringComparison.Ordinal)))
        {
            return false;
        }

        if (HasContainedTextAtPoint(page, 0.921, 0.135, "请选择主战员")
            || HasTextInRegion(
                page,
                new RelativeRegion(0.78, 0.10, 1.0, 0.20),
                "请选择主战员"))
        {
            return true;
        }

        // 实机 OCR 偶尔只保留标题和装备详情，漏掉右上角提示。
        // 单件安装页的装备名位于该区域；两选一页面的候选名不在此处。
        var hasTitle = HasTextAtPoint(page, 0.499, 0.126, "\u88C5\u5907");
        var hasMemberComparisonHint = page.Recognized.Lines.Any(line =>
            line.Text.Contains("\u957F\u6309\u5DF2\u4F69\u6234\u88C5\u5907\u7684\u56FE\u6807\u53EF\u8FDB\u884C\u6BD4\u8F83", StringComparison.Ordinal)
            || line.Text.Contains("\u9577\u6309\u5DF2\u4F69\u6234\u88DD\u5099\u7684\u5716\u6A19\u53EF\u9032\u884C\u6BD4\u8F03", StringComparison.Ordinal));
        if (hasTitle && hasMemberComparisonHint)
        {
            return true;
        }

        var installNameRegion = new RelativeRegion(0.217, 0.379, 0.469, 0.436);
        return FindOcrBoxes(page, installNameRegion)
            .Any(line =>
                line.Score >= 0.5
                && ChaosEquipmentCatalog.Normalize(line.Text).Length >= 2
                && ChaosEquipmentCatalog.Default.FindSlot(line.Text) is not null);
    }

    private static bool IsEquipmentChoiceConfirmPage(ChaosModePage page)
    {
        // 普通装备和 Boss 装备都会先在二选一/选择页确认，再进入后续安装或主战员分配页。
        return HasTextAtPoint(page, 0.499, 0.126, "装备")
               && HasContainedTextAtPoint(page, 0.921, 0.135, "请选择装备")
               && FindFooterConfirmBox(page) is not null;
    }

    /// <summary>
    /// 复制卡牌选择页。中心提示的位置会随 OCR 抖动上下浮动，单点探测（0.498, 0.133）经常落空，
    /// 一旦漏判就会落到通用“跳过”路由，把复制奖励直接跳过——所以这里改成全图找提示文字。
    /// </summary>
    /// <summary>Banner of the copy picker ("请选择要复制的卡牌。"): a stable UI strip.</summary>
    private const string CopyCardBannerFeature = "copy_card_banner";

    private static readonly RelativeRegion CopyCardBannerRegion = new(0.30, 0.04, 0.70, 0.20);

    /// <summary>
    /// The copy picker is detected by its prompt text or, when OCR misses the banner (the cards
    /// are drawn over it during the fade-in), by the banner template. The cards themselves are
    /// random every run, so the choice stays name-based — the template only answers "is this
    /// the picker?", which keeps the generic 跳过 route away from it.
    /// </summary>
    private static bool IsCopyCardChoicePage(ChaosModePage page)
        => FindTextAnywhere(page, GameText(page, "请选择要复制的卡牌")) is not null
           || FindFeatureOne(page, CopyCardBannerFeature, CopyCardBannerRegion, 0.85) is not null;

    /// <summary>
    /// 批次 W2（实机 2026-12-28 23:56:04→09）：「离开」的动作键按页面区分。商店页点了「离开」回到休息页后，
    /// 休息页上已经没有可做的事（不能休息、不能冥想、商店已逛完，rest 处理器返回 false 交给 leave），
    /// 但两页的「离开」原来共用动作键 leave：商店页那次点击的会话还在，休息页的「离开」被
    /// 「当前页面动作已经发送，等待页面阶段变化；重试至少需要 5 帧」挡了 3 帧（约 2.5 秒）才点。
    /// 休息页用自己的键 leave-rest，商店页和其他页面仍是 leave；同一页上点过之后照旧等页面变化。
    /// </summary>
    private static string ResolveLeaveActionKey(ChaosModePage page)
        => IsRestOrMeditationPage(page) ? "leave-rest" : "leave";

    /// <summary>
    /// 已点德朗商店入口、商店页还没出现（最多 <see cref="ShopEntryTransitionTimeout"/>）。这段时间里
    /// 会点「离开 / 关闭 / 跳过」的通用路由都不认页面，避免把刚点开的商店入口打掉。
    /// </summary>
    private static bool IsShopEntryTransitionPending(ChaosModePage page)
        => page.State.IsShopEntryTransitionActive(ShopEntryTransitionTimeout);

    private static bool ShouldHandleGenericSkipPage(ChaosModePage page)
        => !page.State.IsShopEntryTransitionActive(ShopEntryTransitionTimeout)
           && HasTextAtPoint(page, 0.941, 0.917, "跳过")
           && !IsCardSelectionPromptPage(page)
           // Never skip a page that is asking which card to copy.
           && !IsCopyCardChoicePage(page);

    private static bool IsShopPage(ChaosModePage page)
    {
        var removeCardBox = FindBoxAtPoint(page, 0.729, 0.261);
        var soldOutBox = FindBoxAtPoint(page, 0.727, 0.286);
        return (removeCardBox is not null && ContainsAny(page, removeCardBox, "移除卡牌"))
               || (soldOutBox is not null && ContainsAny(page, soldOutBox, "售"));
    }

    private static bool IsRestOrMeditationPage(ChaosModePage page)
    {
        var restRegion = new RelativeRegion(0.157, 0.503, 0.467, 0.863);
        var freeRegion = new RelativeRegion(0.154, 0.602, 0.359, 0.847);
        var meditationRegion = new RelativeRegion(0.671, 0.433, 0.945, 0.801);
        var shopBox = FindBoxAtPoint(page, 0.360, 0.138);
        return FindFeatureOne(page, "rest", restRegion) is not null
               || FindOcrBoxes(page, freeRegion).Any(line =>
                   line.Text.Contains("免费", StringComparison.Ordinal)
                   || line.Text.Contains("免費", StringComparison.Ordinal))
               || FindFeatureOne(page, "meditate", meditationRegion) is not null
               || (shopBox is not null
                   && ContainsAny(page, shopBox, "德朗商店"));
    }

    private static bool ShouldHandleEscapePage(ChaosModePage page)
    {
        var hasEscapeButton = HasTextAtPoint(page, 0.952, 0.928, "逃脱")
                              || HasTextAtPoint(page, 0.952, 0.928, "脱逃");
        if (!hasEscapeButton)
        {
            return false;
        }

        // 普通地图也常驻右下角“逃脱”。没有待处理指令时，只有确认弹窗
        // （具备“取消”按钮）才允许进入该消费者。
        return page.Commands.HasPendingEscape
               || FindTextAnywhere(page, GameText(page, "取消")) is not null;
    }

    private static bool IsThreeChoiceRemovePage(ChaosModePage page)
        => FindOcrBoxes(page, new RelativeRegion(0.507, 0.889, 0.740, 0.967))
            .Any(line => ContainsAny(page, line, "移除"));

    private static bool IsMainMemberFlashPage(ChaosModePage page)
    {
        var prompt = FindBoxAtPoint(page, 0.495, 0.936);
        return prompt is not null && ContainsAny(page, prompt, "请选择获得");
    }

    private static bool IsCopyMemberPage(ChaosModePage page)
        => HasContainedTextAtPoint(page, 0.502, 0.932, "选择要复制卡牌的主战员");

    private static bool IsNextStepPage(ChaosModePage page)
    {
        var region = new RelativeRegion(0.833, 0.885, 0.954, 0.957);
        return page.Recognized.Lines.Any(candidate =>
            region.Contains(candidate, page.Frame.Width, page.Frame.Height)
            && EditDistanceWithin(candidate.Text, "下一步", 2));
    }

    private static bool IsBattleCrashPage(ChaosModePage page)
        => page.Recognized.Lines.Any(line =>
            line.Text.Contains("出现错乱", StringComparison.Ordinal)
            || line.Text.Contains("点击重试", StringComparison.Ordinal)
            || Regex.IsMatch(line.Text, "通讯不稳定.*重新尝试", RegexOptions.CultureInvariant));

    private static bool IsSelectCardPage(ChaosModePage page)
    {
        if (!TryReadCardSelectionPrompt(page, out var action, out var count))
        {
            return false;
        }

        if (!string.Equals(action, "移除", StringComparison.Ordinal)
            || page.State.PendingRemovedCardCount < count)
        {
            // 顶部选卡提示在选中后仍会保留；底部动作已激活时，当前帧归下一步消费者。
            return !IsCardSelectionActionReady(page, action);
        }

        // 选卡提示仍在且底部移除按钮未激活时，页面仍处于选卡阶段。
        // 否则遗留的待移除计数会让路由直接落到灰态移除按钮并永久空转。
        var removeButton = FindBoxAtPoint(page, 0.945, 0.918);
        return removeButton is null
               || !MatchesAny(page, removeButton, "移除")
               || !IsRemoveButtonActive(page, removeButton);
    }

    private static bool IsCardSelectionActionReady(ChaosModePage page, string action)
    {
        if (action is not ("闪光" or "复制"))
        {
            return false;
        }

        var actionButton = FindBoxAtPoint(page, 0.945, 0.918);
        return actionButton is not null
               && MatchesAny(page, actionButton, action)
               && IsButtonActive(page.Frame, actionButton);
    }

    private static bool IsCardSelectionPromptPage(ChaosModePage page)
        => TryReadCardSelectionPrompt(page, out _, out _);

    private static bool TryReadCardSelectionPrompt(
        ChaosModePage page,
        out string action,
        out int count)
    {
        var prompt = FindBoxAtPoint(page, 0.198, 0.039);
        if (prompt is null)
        {
            action = string.Empty;
            count = 0;
            return false;
        }

        return TryParseCardSelectionPrompt(prompt.Text, out action, out count);
    }

    private static bool IsFlashEffectPage(ChaosModePage page)
        => FindTextAnywhere(page, GameText(page, "请决定闪光效果")) is not null
           || HasViewOriginalFlashMarker(page);

    private static bool HasViewOriginalFlashMarker(ChaosModePage page)
    {
        var first = FindBoxAtPoint(page, 0.890, 0.051);
        var second = FindBoxAtPoint(page, 0.896, 0.131);
        return ContainsViewOriginalMarker(page, first)
               || ContainsViewOriginalMarker(page, second);
    }

    private static bool ContainsViewOriginalMarker(ChaosModePage page, OcrTextLine? line)
        => line is not null
           && (ContainsAny(page, line, "查看原件")
               || ContainsAny(page, line, "查看之前的闪光"));

    private static bool IsZeroSystemHomePage(ChaosModePage page)
    {
        var title = FindBoxAtPoint(page, 0.120, 0.046);
        var codex = FindBoxAtPoint(page, 0.812, 0.469);
        return title is not null
               && ContainsAny(page, title, "零式系统")
               && codex is not null
               && MatchesAny(page, codex, "法典");
    }

    private static bool IsChaosCraftPage(ChaosModePage page)
        => HasContainedTextAtPoint(page, 0.774, 0.925, "卡厄思合成")
           || HasContainedTextAtPoint(page, 0.563, 0.922, "免费合成");

    private static bool IsStageEndDataDetailsPage(ChaosModePage page)
    {
        var region = new RelativeRegion(0.111, 0.103, 0.338, 0.243);
        var text = RegionText(page, region);
        return GameText(page, "存储数据").Any(expected =>
            text.Contains(expected, StringComparison.Ordinal));
    }
}
