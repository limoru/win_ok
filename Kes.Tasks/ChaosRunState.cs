using Automation.Core.Targeting;

namespace Kes.Tasks;

public sealed record EquipmentPendingInstall(
    int Slot,
    string Name,
    string Description,
    string Quality,
    string PreviousName,
    string PreviousDescription,
    string PreviousQuality);

public readonly record struct VaultInteriorEventIconPoint(int X, int Y);

/// <summary>
/// 自动卡厄思模式的单局运行状态，对应 Python 版 <c>ChaosMode.node_status</c>。
/// 每个窗口/会话一个实例，随 <see cref="ChaosModeTask"/> 存活，跨帧保留。
/// </summary>
public sealed partial class ChaosRunState
{
    public BattleEventFlow BattleEvent { get; } = new();
    public bool Shop { get; set; }
    public bool ShopRestNodeStateInitialized { get; set; }
    public bool AwaitingShopEntry { get; private set; }
    public DateTimeOffset ShopEntryStartedAt { get; private set; }
    public bool FlashOrRest { get; set; }
    public bool AwaitingRestConfirmation { get; set; }
    public DateTimeOffset RestConfirmationStartedAt { get; set; }
    public int SnowRestActivityFlashProbeFrames { get; set; }
    public bool ReachFinalBoss { get; set; }
    public bool FinalBossBattle { get; set; }
    public int PassFinalBossCount { get; set; }
    public int TotalRounds { get; set; }
    public int SuccessRounds { get; set; }

    /// <summary>上一次「探险结果」计数的时间；不随单局/层重置清空（只用来防止同一张结果页重复计数）。</summary>
    public DateTimeOffset? ExpeditionResultCountedAt { get; set; }
    public int NodeCount { get; set; }
    public bool EnterNewNode { get; set; }
    public bool PendingEventLanding { get; set; }
    public string NodeType { get; set; } = string.Empty;
    public string PendingEventOptionKey { get; set; } = string.Empty;
    public int PendingEventOptionAttempts { get; set; }
    public bool VaultEntryClicked { get; set; }
    public string VaultEntryFingerprint { get; set; } = string.Empty;
    public bool VaultInteriorActionSent { get; set; }
    public string VaultInteriorActionKind { get; set; } = string.Empty;
    public string VaultInteriorActionFingerprint { get; set; } = string.Empty;
    public long VaultInteriorActionFrameSequence { get; set; }
    public List<VaultInteriorEventIconPoint> VaultInteriorClickedEventIcons { get; } = [];
    public bool IsEscaped { get; set; }
    public bool SaveTargetMember { get; set; }
    public int TargetMaskCardPosition { get; set; } = -1;
    public bool GetSpecificFlash { get; set; }
    public int RemovedCardCount { get; set; }
    public int ShopRemovedCardCount { get; set; }

    /// <summary>
    /// Last shop removal cost actually read from the UI; 0 when nothing has been read yet.
    /// Used to extrapolate the next removal's price when OCR misses the number.
    /// </summary>
    public int LastShopRemovalCost { get; set; }

    /// <summary>Sticky random flash pick: the chosen card name and the screen state it came from.</summary>
    public string FlashRandomChoiceName { get; set; } = string.Empty;

    public string FlashRandomChoiceStateKey { get; set; } = string.Empty;

    /// <summary>Sticky random memory engraving pick (same screen → same card).</summary>
    public string SnowMemoryRandomName { get; set; } = string.Empty;

    public string SnowMemoryRandomStateKey { get; set; } = string.Empty;

    public int NeutralCardCount { get; set; }
    public string CardAssignmentCardName { get; set; } = string.Empty;

    /// <summary>Fingerprint of the assignment page already logged, to avoid one line per frame.</summary>
    public string CardAssignmentPageLoggedKey { get; set; } = string.Empty;

    /// <summary>Routes allowed right after a rule-bound action (empty = no restriction).</summary>
    public List<string> RouteGroupAllowedRoutes { get; set; } = [];

    public long RouteGroupArmedFrameSequence { get; set; }

    public string RouteGroupKeyword { get; set; } = string.Empty;

    public int RouteGroupFrameLimit { get; set; } = 2;

    /// <summary>Frame the 冥想 click was sent from (0 = no meditation pending confirmation).</summary>
    public long AwaitingMeditationConfirmFrameSequence { get; set; }

    /// <summary>Frames spent on the memory picker without finding the 确认 button.</summary>
    public int SnowCardSelectionWaitFrames { get; set; }

    /// <summary>Paid shop refreshes spent on the current shop visit.</summary>
    public int ShopPaidRefreshCount { get; set; }

    /// <summary>刚进入的节点在地图上带商店标记：进页后要先进商店，再考虑休息。</summary>
    public bool NodeHasShop { get; set; }

    /// <summary>本局获得并安装过的装备记录（槽位/名称/品质）。</summary>
    public List<string> ObtainedEquipment { get; } = [];

    /// <summary>冥想后要在闪光页里重新闪光的卡（点冥想时记录）。</summary>
    public string SnowMeditationTargetCard { get; set; } = string.Empty;

    /// <summary>点冥想时的帧号；冥想闪光页面在这之后的若干帧内都只认这张卡。</summary>
    public long SnowMeditationTargetFrameSequence { get; set; }

    /// <summary>单选页面（闪光/冥想/奖励三选一）：同一页只允许一次选卡点击。</summary>
    public string SingleSelectLatchKey { get; set; } = string.Empty;

    public long SingleSelectLatchFrameSequence { get; set; }

    /// <summary>「重新搜索」buttons already pressed on the current promise page.</summary>
    public List<double> SnowPromiseRefreshPoints { get; } = [];

    /// <summary>Fingerprint of the "点击屏幕/空白" page already clicked.</summary>
    public string ClosePageClickedKey { get; set; } = string.Empty;

    public long ClosePageClickedFrameSequence { get; set; }

    /// <summary>Per-action fingerprint of the page already clicked (one click per page).</summary>
    public Dictionary<string, string> OneShotClickKeys { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, long> OneShotClickFrames { get; } = new(StringComparer.Ordinal);

    /// <summary>Page fingerprint + point of the event glyph icon already clicked.</summary>
    public string EventGlyphIconClickedKey { get; set; } = string.Empty;
    public long CardAssignmentMemberClickedFrameSequence { get; set; }
    public long CardAssignmentConfirmClickedFrameSequence { get; set; }
    public bool PendingShopRemoval { get; set; }
    public bool ValidationCardPromptDontShowClicked { get; set; }
    public DateTimeOffset? ValidationCardPromptConfirmedAt { get; set; }
    public int PendingRemovedCardCount { get; set; }

    /// <summary>选卡页已选中卡牌，下一帧需要点击底部确认提交（冥想/复制/闪光）。</summary>
    public bool PendingCardSelectionConfirm { get; set; }

    /// <summary>
    /// Frame sequence of the last card-selection click, so "wait N frames" really counts frames
    /// instead of handler invocations (the same screen can be handled several times in 100 ms).
    /// </summary>
    public long CardSelectionClickFrameSequence { get; set; }

    /// <summary>
    /// Frame that issued the last card-list scroll. Between the scroll and the action gate
    /// reopening (a few frames) the list is mid-animation and the handler is suppressed, so
    /// the run loop can skip the full-frame OCR for those frames.
    /// </summary>
    public long CardSelectionScrollFrameSequence { get; set; }

    public string CardSelectionAction { get; set; } = string.Empty;
    public int CardSelectionTargetCount { get; set; }
    public int CardSelectionInputVersion { get; set; }
    public int CardSelectionScrollCount { get; set; }
    public int CardSelectionUnchangedScrollCount { get; set; }
    public string CardSelectionLastFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Key of the recognised candidate list (name + quantised position). Comparing this instead
    /// of the frame fingerprint is what detects "the deck did not scroll" — scroll animations
    /// and the cursor change the fingerprint almost every frame, so it never matched.
    /// </summary>
    public string CardSelectionLastCandidateKey { get; set; } = string.Empty;

    /// <summary>Wall-clock start of the current removal search, used as a hard time budget.</summary>
    public DateTimeOffset CardSelectionSearchStartedAt { get; set; }
    public SnowSeasonPhase SnowSeasonPhase { get; set; }
    public int SnowSeasonInputVersion { get; set; }
    public DateTimeOffset SnowSeasonLastInputAt { get; set; }

    /// <summary>Frame the memory confirm was sent from, for the stuck-wait safety net.</summary>
    public long SnowSeasonConfirmFrameSequence { get; set; }
    public string SnowEventFallbackFingerprint { get; set; } = string.Empty;
    public long SnowEventFallbackFrameSequence { get; set; }
    public bool SnowWhiteMemoryPageActive { get; set; }
    public bool SnowWhiteMemoryInputSent { get; set; }
    public long SnowWhiteMemoryInputFrameSequence { get; set; }
    public int SnowWhiteMemorySessionVersion { get; set; }
    public List<int> SnowMemoryRefreshAttempts { get; } = [0, 0, 0];

    /// <summary>Remaining refresh count seen when a slot was last clicked (-1 = unknown).</summary>
    public List<int> SnowMemoryLastRemaining { get; } = [-1, -1, -1];

    /// <summary>Slots that are done refreshing (count reached zero, stopped changing, or hit the cap).</summary>
    public List<bool> SnowMemoryExhausted { get; } = [false, false, false];

    /// <summary>
    /// Consecutive frames where a clicked slot's remaining count did not change. A single
    /// unchanged frame is not proof of exhaustion: the click may simply not have landed.
    /// </summary>
    public List<int> SnowMemoryUnchangedStreak { get; } = [0, 0, 0];
    public int SnowMemoryRefreshLimit { get; set; }
    public bool SnowCardSelectionWaitLogged { get; set; }

    /// <summary>
    /// Consecutive clicks abandoned because the screen moved since the decision frame.
    /// Used to fail open instead of stalling forever on a constantly animating page.
    /// </summary>
    public int ConsecutiveStaleClickBlocks { get; set; }    public string SnowSelectedMemoryName { get; set; } = string.Empty;
    public int SnowMemberAttemptIndex { get; set; }
    public DateTimeOffset SnowMemberCandidateClickedAt { get; set; }
    public DateTimeOffset SnowMemberConfirmClickedAt { get; set; }
    public int CopyMemberAttemptIndex { get; set; }
    public bool CopyMemberSelectionConfirmed { get; set; }
    public DateTimeOffset CopyMemberCandidateClickedAt { get; set; }
    public DateTimeOffset CopyMemberConfirmClickedAt { get; set; }

    /// <summary>
    /// Page fingerprint captured when the copy-member confirm was sent. While the page still
    /// shows that fingerprint nothing else is clicked on it: the confirm button fades out during
    /// the transition, and treating "button gone" as "not selected" made the bot re-click the
    /// avatar (which toggles the selection off) and loop forever.
    /// </summary>
    public string CopyMemberConfirmFingerprint { get; set; } = string.Empty;

    /// <summary>When the copy-card page last got a card click (used for the one retry).</summary>
    public DateTimeOffset CopyCardClickedAt { get; set; }

    /// <summary>Card-body point to use if the first click on the copy-card page did nothing.</summary>
    public RelativePoint? CopyCardFallbackPoint { get; set; }


    /// <summary>Last footer-confirm click and the page it was sent from.</summary>
    public DateTimeOffset FooterConfirmClickedAt { get; set; }

    public string FooterConfirmFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Hotspot confirm attempts made since the last member click. Clicking the avatar again is
    /// not harmless: the selection toggles off, and the page then never leaves.
    /// </summary>
    public int CopyMemberHotspotConfirmAttempts { get; set; }

    /// <summary>
    /// 临时保底（TODO：干员复制次数逻辑补全后删除）：本次「复制主战员选择」已经点了多少次头像。
    /// 达到上限仍未确认选中时，不再重试目标主战员，改为跳过本次复制奖励。
    /// </summary>
    public int CopyMemberAttemptCount { get; set; }

    /// <summary>
    /// 临时保底（TODO：干员复制次数逻辑补全后删除）：已经决定跳过本次复制奖励。
    /// 主战员选择页没有「跳过」按钮，因此先点其他主战员进入选卡页，再在选卡页立即点「跳过」。
    /// </summary>
    public bool CopyMemberTemporarySkipPending { get; set; }

    /// <summary>临时保底流程开始时间；超时后清除，避免误伤之后的正常复制。</summary>
    public DateTimeOffset CopyMemberTemporarySkipPendingSince { get; set; }

    public int MainMemberFlashAttemptIndex { get; set; }
    public DateTimeOffset MainMemberFlashCandidateClickedAt { get; set; }
    public DateTimeOffset MainMemberFlashConfirmClickedAt { get; set; }
    public bool EquipmentChoiceAwaitingInstall { get; set; }
    public bool EquipmentChoiceConfirmAwaitingAllocation { get; set; }
    public long EquipmentChoiceConfirmFrameSequence { get; set; }
    public bool EquipmentInstallAwaitingConfirm { get; set; }
    public EquipmentPendingInstall? PendingEquipmentInstall { get; set; }
    public long EquipmentInstallMemberClickedFrameSequence { get; set; }
    public long EquipmentInstallConfirmClickedFrameSequence { get; set; }
    public int EquipmentInstallConfirmAttempts { get; set; }
    public bool BossEquipmentRewardAwaitingAllocation { get; set; }
    public int PauseRequestedBossLayer { get; set; } = -1;
    private readonly Dictionary<string, int> _recognitionMissCounts = new(StringComparer.Ordinal);
    public Dictionary<string, bool> MeditationCards { get; private set; } = new(StringComparer.Ordinal);
    public List<string> EquipmentNames { get; private set; } = ["", "", ""];
    public List<string> EquipmentDescriptions { get; private set; } = ["", "", ""];
    public List<string> EquipmentQualities { get; private set; } = ["", "", ""];

    public int GetRecognitionMissCount(string actionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        return _recognitionMissCounts.TryGetValue(actionKey, out var count) ? count : 0;
    }

    public int IncrementRecognitionMiss(string actionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        var count = GetRecognitionMissCount(actionKey) + 1;
        _recognitionMissCounts[actionKey] = count;

        // A miss means the current recognition did not contain what the handler needed.
        // Reusing that same result on the next unchanged frame kept the miss alive forever
        // (the equipment confirm button was never seen because OCR reuse served a result
        // captured before it appeared), so force one fresh recognition instead.
        ForceRecognitionRefresh = true;
        return count;
    }

    /// <summary>Set when a handler could not find something; the bus then re-runs OCR once.</summary>
    public bool ForceRecognitionRefresh { get; set; }

    /// <summary>下一次点击跳过画面校验（本次画面变化是我们自己造成的）。</summary>
    public bool SkipClickFreshnessOnce { get; set; }

    /// <summary>上一次动作所在帧序号；禁止在这帧或更旧的帧上再做动作。</summary>
    public long LastActionFrameSequence { get; set; }

    /// <summary>上一次点击是否被拦下（没有真正发给游戏）。</summary>
    public bool LastClickBlocked { get; set; }

    public void ResetRecognitionMiss(string actionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        _recognitionMissCounts.Remove(actionKey);
    }

    public void ResetCardSelectionSearch()
    {
        CardSelectionAction = string.Empty;
        CardSelectionTargetCount = 0;
        CardSelectionInputVersion = 0;
        CardSelectionScrollCount = 0;
        CardSelectionUnchangedScrollCount = 0;
        CardSelectionLastFingerprint = string.Empty;
        CardSelectionLastCandidateKey = string.Empty;
        CardSelectionSearchStartedAt = default;
    }

    public void ResetCardAssignmentFlow()
    {
        CardAssignmentCardName = string.Empty;
        CardAssignmentPageLoggedKey = string.Empty;
        EventGlyphIconClickedKey = string.Empty;
        RouteGroupAllowedRoutes = [];
        RouteGroupArmedFrameSequence = 0;
        RouteGroupKeyword = string.Empty;
        CardAssignmentMemberClickedFrameSequence = 0;
        CardAssignmentConfirmClickedFrameSequence = 0;
    }

    public void ResetVaultFlow()
    {
        VaultEntryClicked = false;
        VaultEntryFingerprint = string.Empty;
        ResetVaultInteriorAction();
        VaultInteriorClickedEventIcons.Clear();
    }

    public void ResetVaultInteriorAction()
    {
        VaultInteriorActionSent = false;
        VaultInteriorActionKind = string.Empty;
        VaultInteriorActionFingerprint = string.Empty;
        VaultInteriorActionFrameSequence = 0;
    }

    /// <summary>
    /// Grow the per-slot snow memory lists so slot <paramref name="index"/> is addressable.
    /// Keeps the three lists aligned; a slot beyond the usual three can appear when OCR
    /// reads an extra refresh row.
    /// </summary>
    public void EnsureSnowMemorySlot(int index)
    {
        while (SnowMemoryRefreshAttempts.Count <= index)
        {
            SnowMemoryRefreshAttempts.Add(0);
        }

        while (SnowMemoryLastRemaining.Count <= index)
        {
            SnowMemoryLastRemaining.Add(-1);
        }

        while (SnowMemoryExhausted.Count <= index)
        {
            SnowMemoryExhausted.Add(false);
        }

        while (SnowMemoryUnchangedStreak.Count <= index)
        {
            SnowMemoryUnchangedStreak.Add(0);
        }
    }

    /// <summary>
    /// Last <see cref="Automation.Core.Arbitration.PageStateKey"/> written to the log per channel.
    /// Per-frame re-enumeration would otherwise repeat the same business lines (event options,
    /// prices) once per frame while the screen is unchanged.
    /// </summary>
    public Dictionary<string, string> LoggedStateKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>True when this channel has not yet logged the given state, and remembers it.</summary>
    public bool ShouldLogState(string channel, string stateKey)
    {
        if (string.IsNullOrEmpty(stateKey))
        {
            return true;
        }

        if (LoggedStateKeys.TryGetValue(channel, out var previous)
            && string.Equals(previous, stateKey, StringComparison.Ordinal))
        {
            return false;
        }

        LoggedStateKeys[channel] = stateKey;
        return true;
    }

    public void ResetLogState(string channel) => LoggedStateKeys.Remove(channel);

    public void ResetSnowSeasonState()
    {
        SnowSeasonPhase = SnowSeasonPhase.None;
        SnowSeasonInputVersion = 0;
        SnowSeasonLastInputAt = default;
        SnowEventFallbackFingerprint = string.Empty;
        SnowEventFallbackFrameSequence = 0;
        SnowWhiteMemoryPageActive = false;
        SnowWhiteMemoryInputSent = false;
        SnowWhiteMemoryInputFrameSequence = 0;
        SnowWhiteMemorySessionVersion = 0;
        SnowMemoryRefreshAttempts.Clear();
        SnowMemoryRefreshAttempts.AddRange([0, 0, 0]);
        SnowMemoryLastRemaining.Clear();
        SnowMemoryLastRemaining.AddRange([-1, -1, -1]);
        SnowMemoryExhausted.Clear();
        SnowMemoryExhausted.AddRange([false, false, false]);
        SnowMemoryUnchangedStreak.Clear();
        SnowMemoryUnchangedStreak.AddRange([0, 0, 0]);
        SnowMemoryRefreshLimit = 0;
        SnowCardSelectionWaitLogged = false;
        SnowSelectedMemoryName = string.Empty;
        SnowMemberAttemptIndex = 0;
        SnowMemberCandidateClickedAt = default;
        SnowMemberConfirmClickedAt = default;
    }

    /// <summary>
    /// 重置层状态（对应 Python <c>reset_layer_status</c>）：保留通关计数与任务统计，
    /// 清掉“这一层”的过程标记。过了关底 BOSS 之后调用。
    /// </summary>
    public void ResetLayer()
    {
        // Python reset_layer_status 不碰 task._shop_* 货架记录（utils.py:6287）。
        var keepShopShelf = CaptureShopShelfState();
        var keepPassFinalBoss = PassFinalBossCount;
        var keepTotalRounds = TotalRounds;
        var keepSuccessRounds = SuccessRounds;
        var keepSaveTargetMember = SaveTargetMember;
        var keepMaskPosition = TargetMaskCardPosition;
        var keepSpecificFlash = GetSpecificFlash;
        var keepRemovedCards = RemovedCardCount;
        var keepShopRemovedCards = ShopRemovedCardCount;
        var keepLastShopRemovalCost = LastShopRemovalCost;
        var keepNeutralCards = NeutralCardCount;
        var keepPendingRemovedCardCount = PendingRemovedCardCount;
        // 批次 R：按卡名记的删卡次数与 RemovedCardCount 一样跨层保留；待确认的卡名与 PendingRemovedCardCount 一起保留。
        var keepCardRemoval = CaptureCardRemovalState();
        var keepMeditationCards = new Dictionary<string, bool>(MeditationCards, StringComparer.Ordinal);
        var keepEquipmentNames = EquipmentNames;
        var keepEquipmentDescriptions = EquipmentDescriptions;
        var keepEquipmentQualities = EquipmentQualities;
        // Python reset_layer_status 不碰 task 上的临时标记（_season_observe_*、_pending_shop_removal）。
        var keepProgress = CaptureLayerPersistentProgress();
        var keepForceRecognitionRefresh = ForceRecognitionRefresh;
        var keepChaosEquipmentEscape = ChaosEquipmentEscape;
        var keepMemberDeckCards = MemberDeckCards;
        // Python reset_layer_status 保留 memory_escape_pending，且不清 _memory_escape_tried_esc。
        var keepMemoryEscapePending = MemoryEscapePending;
        var keepMemoryEscapeTriedEsc = MemoryEscapeTriedEsc;
        var keepMemoryEscapeCommandDispatched = MemoryEscapeCommandDispatched;

        var keepSpecialMarkerClickedAt = SpecialMarkerClickedAt;
        // 闪光记录和装备记录一样跨层保留（⚙「存档保留条件」按整局判断）。
        var keepArchiveTracking = CaptureArchiveTracking();
        ResetAll();
        SpecialMarkerClickedAt = keepSpecialMarkerClickedAt;
        RestoreArchiveTracking(keepArchiveTracking);

        RestoreLayerPersistentProgress(keepProgress);
        // C# 专有的取帧标记：重置往往紧跟在点击之后（结算），点击刚要求下一帧重新识别，不能清掉。
        ForceRecognitionRefresh = keepForceRecognitionRefresh;

        PassFinalBossCount = keepPassFinalBoss;
        TotalRounds = keepTotalRounds;
        SuccessRounds = keepSuccessRounds;
        SaveTargetMember = keepSaveTargetMember;
        TargetMaskCardPosition = keepMaskPosition;
        GetSpecificFlash = keepSpecificFlash;
        RemovedCardCount = keepRemovedCards;
        ShopRemovedCardCount = keepShopRemovedCards;
        LastShopRemovalCost = keepLastShopRemovalCost;
        NeutralCardCount = keepNeutralCards;
        PendingRemovedCardCount = keepPendingRemovedCardCount;
        RestoreCardRemovalState(keepCardRemoval);
        MeditationCards = keepMeditationCards;
        EquipmentNames = keepEquipmentNames;
        EquipmentDescriptions = keepEquipmentDescriptions;
        EquipmentQualities = keepEquipmentQualities;
        ChaosEquipmentEscape = keepChaosEquipmentEscape;
        RestoreShopShelfState(keepShopShelf);
        // Python reset_layer_status 不碰 member_status：卡组记录跨层保留。
        MemberDeckCards = keepMemberDeckCards;
        MemoryEscapePending = keepMemoryEscapePending;
        MemoryEscapeTriedEsc = keepMemoryEscapeTriedEsc;
        MemoryEscapeCommandDispatched = keepMemoryEscapeCommandDispatched;
    }

    public void BeginShopEntryTransition(DateTimeOffset startedAt)
    {
        AwaitingShopEntry = true;
        ShopEntryStartedAt = startedAt;
    }

    public void CompleteShopEntryTransition()
    {
        AwaitingShopEntry = false;
        ShopEntryStartedAt = default;
    }

    public bool IsShopEntryTransitionActive(TimeSpan timeout, DateTimeOffset? now = null)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        return AwaitingShopEntry
               && (now ?? DateTimeOffset.Now) - ShopEntryStartedAt < timeout;
    }

    /// <summary>
    /// 重置单局状态（对应 Python <c>reset_mission_status</c>）：保留任务统计与目标成员状态。
    /// </summary>
    public void ResetMission()
    {
        var keepTotalRounds = TotalRounds;
        var keepSuccessRounds = SuccessRounds;
        var keepSaveTargetMember = SaveTargetMember;
        var keepForceRecognitionRefresh = ForceRecognitionRefresh;
        var keepSpecialMarkerClickedAt = SpecialMarkerClickedAt;
        // ⚙「存档保留条件」：「探险结果」可能先于「存储数据收集完成」重置单局状态，先把这一局的装备/闪光存成快照。
        var finishedRun = SnapshotFinishedRunBeforeMissionReset();

        ResetAll();

        CompleteMissionResetArchiveTracking(finishedRun);
        TotalRounds = keepTotalRounds;
        SuccessRounds = keepSuccessRounds;
        SaveTargetMember = keepSaveTargetMember;
        // C# 专有的取帧标记：「进入」点击之后紧接着重置，点击刚要求下一帧重新识别，不能清掉。
        ForceRecognitionRefresh = keepForceRecognitionRefresh;
        SpecialMarkerClickedAt = keepSpecialMarkerClickedAt;
    }

    private void ResetAll()
    {
        LoggedStateKeys.Clear();
        BattleEvent.Complete();
        Shop = false;
        ShopRestNodeStateInitialized = false;
        CompleteShopEntryTransition();
        FlashOrRest = false;
        ResetRouteRestState();
        AwaitingRestConfirmation = false;
        RestConfirmationStartedAt = default;
        SnowRestActivityFlashProbeFrames = 0;
        ReachFinalBoss = false;
        FinalBossBattle = false;
        PassFinalBossCount = 0;
        TotalRounds = 0;
        SuccessRounds = 0;
        NodeCount = 0;
        EnterNewNode = false;
        PendingEventLanding = false;
        NodeType = string.Empty;
        PendingEventOptionKey = string.Empty;
        PendingEventOptionAttempts = 0;
        ResetEventState();
        ResetVaultFlow();
        IsEscaped = false;
        SaveTargetMember = false;
        TargetMaskCardPosition = -1;
        // 面具刻印 / 面具卡牌的跨帧过程状态（ChaosRunState.Mask.cs），Python 没有对应键，换层、新一局都清。
        ResetMaskState();
        GetSpecificFlash = false;
        RemovedCardCount = 0;
        ShopRemovedCardCount = 0;
        LastShopRemovalCost = 0;
        FlashRandomChoiceName = string.Empty;
        FlashRandomChoiceStateKey = string.Empty;
        SnowMemoryRandomName = string.Empty;
        SnowMemoryRandomStateKey = string.Empty;
        ForceRecognitionRefresh = false;
        SkipClickFreshnessOnce = false;
        LastActionFrameSequence = 0;
        NeutralCardCount = 0;
        ResetCardAssignmentFlow();
        ValidationCardPromptDontShowClicked = false;
        ValidationCardPromptConfirmedAt = null;
        PendingShopRemoval = false;
        // Python reset_all_status / reset_mission_status 清 _shop_inspected_items、_shop_page_sig（utils.py:6259、6283）；
        // 签名清空后下一次看货架必然整套重置，所以点开次数和待记录商品一起清，行为相同。
        ResetShopShelfState();
        PendingRemovedCardCount = 0;
        ResetCardRemovalState();
        PendingCardSelectionConfirm = false;
        CardSelectionClickFrameSequence = 0;
        ResetCardSelectionSearch();
        ResetSnowSeasonState();
        ResetSnowMemoryFlags();
        ConsecutiveStaleClickBlocks = 0;
        CopyMemberAttemptIndex = 0;
        CopyMemberSelectionConfirmed = false;
        CopyMemberCandidateClickedAt = default;
        CopyMemberConfirmClickedAt = default;
        CopyMemberConfirmFingerprint = string.Empty;
        CopyMemberHotspotConfirmAttempts = 0;
        CopyMemberAttemptCount = 0;
        CopyMemberTemporarySkipPending = false;
        CopyMemberTemporarySkipPendingSince = default;
        CopyCardClickedAt = default;
        CopyCardFallbackPoint = null;
        FooterConfirmClickedAt = default;
        FooterConfirmFingerprint = string.Empty;
        MainMemberFlashAttemptIndex = 0;
        MainMemberFlashCandidateClickedAt = default;
        MainMemberFlashConfirmClickedAt = default;
        EquipmentChoiceAwaitingInstall = false;
        EquipmentChoiceConfirmAwaitingAllocation = false;
        EquipmentChoiceConfirmFrameSequence = 0;
        EquipmentInstallAwaitingConfirm = false;
        PendingEquipmentInstall = null;
        EquipmentInstallMemberClickedFrameSequence = 0;
        EquipmentInstallConfirmClickedFrameSequence = 0;
        EquipmentInstallConfirmAttempts = 0;
        BossEquipmentRewardAwaitingAllocation = false;
        PauseRequestedBossLayer = -1;
        ResetProgressState();
        _recognitionMissCounts.Clear();
        MeditationCards.Clear();
        EquipmentNames = ["", "", ""];
        EquipmentDescriptions = ["", "", ""];
        EquipmentQualities = ["", "", ""];
        ResetEquipmentRules();
        // Python reset_layer_status / reset_mission_status 都不保留刻印相关的 node_status 键。
        ResetEngravingState();
        ResetCardFlowState();
        ResetImmortalHypothesisState();
        // ⚙「存档保留条件」的闪光记录与上一局快照（ChaosRunState.Archive.cs）；ResetLayer / ResetMission 按需保留。
        ResetArchiveTracking();
    }
}
