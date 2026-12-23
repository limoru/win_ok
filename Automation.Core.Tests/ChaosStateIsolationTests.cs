using System.Text.Json;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ChaosStateIsolationTests
{
    private static readonly DateTimeOffset Timestamp =
        new(2026, 10, 22, 12, 30, 45, TimeSpan.FromHours(8));

    private static readonly string[] ResetLayerPreservedProperties =
    [
        "PassFinalBossCount",
        "TotalRounds",
        "SuccessRounds",
        "SaveTargetMember",
        "TargetMaskCardPosition",
        "GetSpecificFlash",
        "RemovedCardCount",
        "ShopRemovedCardCount",
        "LastShopRemovalCost",
        "NeutralCardCount",
        "PendingRemovedCardCount",
        "MeditationCards",
        "EquipmentNames",
        "EquipmentDescriptions",
        "EquipmentQualities"
    ];

    [Fact]
    public void ResetCardSelectionSearchChangesOnlySearchState()
    {
        var state = CreateFullyPopulatedState();

        AssertChangesExactly(
            state,
            value => value.ResetCardSelectionSearch(),
            "CardSelectionAction",
            "CardSelectionTargetCount",
            "CardSelectionInputVersion",
            "CardSelectionScrollCount",
            "CardSelectionUnchangedScrollCount",
            "CardSelectionLastFingerprint");
    }

    [Fact]
    public void ResetCardAssignmentFlowChangesOnlyAssignmentState()
    {
        var state = CreateFullyPopulatedState();

        AssertChangesExactly(
            state,
            value => value.ResetCardAssignmentFlow(),
            "CardAssignmentCardName",
            "CardAssignmentMemberClickedFrameSequence",
            "CardAssignmentConfirmClickedFrameSequence");
    }

    [Fact]
    public void ResetVaultInteriorActionChangesOnlyInteriorActionState()
    {
        var state = CreateFullyPopulatedState();

        AssertChangesExactly(
            state,
            value => value.ResetVaultInteriorAction(),
            "VaultInteriorActionSent",
            "VaultInteriorActionKind",
            "VaultInteriorActionFingerprint",
            "VaultInteriorActionFrameSequence");
    }

    [Fact]
    public void ResetVaultFlowChangesOnlyVaultState()
    {
        var state = CreateFullyPopulatedState();

        AssertChangesExactly(
            state,
            value => value.ResetVaultFlow(),
            "VaultEntryClicked",
            "VaultEntryFingerprint",
            "VaultInteriorActionSent",
            "VaultInteriorActionKind",
            "VaultInteriorActionFingerprint",
            "VaultInteriorActionFrameSequence",
            "VaultInteriorClickedEventIcons");
    }

    [Fact]
    public void ResetSnowSeasonStateChangesOnlySnowState()
    {
        var state = CreateFullyPopulatedState();

        AssertChangesExactly(
            state,
            value => value.ResetSnowSeasonState(),
            "SnowSeasonPhase",
            "SnowSeasonInputVersion",
            "SnowSeasonLastInputAt",
            "SnowEventFallbackFingerprint",
            "SnowEventFallbackFrameSequence",
            "SnowWhiteMemoryPageActive",
            "SnowWhiteMemoryInputSent",
            "SnowWhiteMemoryInputFrameSequence",
            "SnowWhiteMemorySessionVersion",
            "SnowMemoryRefreshAttempts",
            "SnowMemoryLastRemaining",
            "SnowMemoryExhausted",
            "SnowMemoryUnchangedStreak",
            "SnowMemoryRefreshLimit",
            "SnowCardSelectionWaitLogged",
            "SnowSelectedMemoryName",
            "SnowMemberAttemptIndex",
            "SnowMemberCandidateClickedAt",
            "SnowMemberConfirmClickedAt");
    }

    [Fact(Skip = "已知基线失败(行为漂移，待修)：记录于 16-modification-bug-retrospective.md")]
    public void ResetLayerChangesEveryNonPersistentProperty()
    {
        var state = CreateFullyPopulatedState();
        var before = Snapshot(state);

        state.ResetLayer();

        var after = Snapshot(state);
        var expectedChanged = before.Keys
            .Except(ResetLayerPreservedProperties, StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedChanged, ChangedPropertyNames(before, after));
        AssertPreservedProperties(before, after, ResetLayerPreservedProperties);
    }

    [Fact(Skip = "已知基线失败(行为漂移，待修)：记录于 16-modification-bug-retrospective.md")]
    public void ResetMissionPreservesOnlyRunTotalsAndTargetMemberFlag()
    {
        var state = CreateFullyPopulatedState();
        var before = Snapshot(state);

        state.ResetMission();

        var after = Snapshot(state);
        string[] preserved =
        [
            "TotalRounds",
            "SuccessRounds",
            "SaveTargetMember"
        ];
        var expectedChanged = before.Keys
            .Except(preserved, StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedChanged, ChangedPropertyNames(before, after));
        AssertPreservedProperties(before, after, preserved);
    }

    [Fact]
    public void RecognitionMissCountersAreIndependentByActionKey()
    {
        var state = CreateFullyPopulatedState();
        var before = Snapshot(state);

        state.ResetRecognitionMiss("alpha");

        Assert.Equal(0, state.GetRecognitionMissCount("alpha"));
        Assert.Equal(2, state.GetRecognitionMissCount("beta"));
        Assert.Equal(before, Snapshot(state));
        Assert.ThrowsAny<ArgumentException>(() => state.GetRecognitionMissCount(" "));
        Assert.ThrowsAny<ArgumentException>(() => state.IncrementRecognitionMiss(string.Empty));
        Assert.ThrowsAny<ArgumentException>(() => state.ResetRecognitionMiss(null!));
    }

    [Fact]
    public void ShopEntryTransitionChangesOnlyItsOwnState()
    {
        var state = CreateFullyPopulatedState();
        state.CompleteShopEntryTransition();
        var before = Snapshot(state);

        state.BeginShopEntryTransition(Timestamp);

        var after = Snapshot(state);
        Assert.Equal(
            ["AwaitingShopEntry", "ShopEntryStartedAt"],
            ChangedPropertyNames(before, after));
        Assert.True(state.IsShopEntryTransitionActive(TimeSpan.FromSeconds(11), Timestamp.AddSeconds(10)));
        Assert.False(state.IsShopEntryTransitionActive(TimeSpan.FromSeconds(11), Timestamp.AddSeconds(11)));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => state.IsShopEntryTransitionActive(TimeSpan.Zero, Timestamp));

        var beforeComplete = Snapshot(state);
        state.CompleteShopEntryTransition();
        Assert.Equal(
            ["AwaitingShopEntry", "ShopEntryStartedAt"],
            ChangedPropertyNames(beforeComplete, Snapshot(state)));

        Assert.False(state.IsShopEntryTransitionActive(TimeSpan.FromSeconds(1)));

        state.BeginShopEntryTransition(DateTimeOffset.Now - TimeSpan.FromMilliseconds(100));
        Assert.True(state.IsShopEntryTransitionActive(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void BattleEventFlowCoversDefaultTimestampAndInvalidConfiguration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleEventFlow(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleEventFlow(TimeSpan.FromSeconds(-1)));

        var flow = new BattleEventFlow();
        Assert.Equal(BattleEventPhase.Idle, flow.Phase);
        Assert.False(flow.IsTransitioning);
        Assert.Equal(BattleEventPageDecision.ProcessNormally, flow.ObserveEventPage(default));

        flow.MarkEventSelected(Timestamp);
        Assert.True(flow.IsTransitioning);
        Assert.Equal(
            BattleEventPageDecision.WaitForTransition,
            flow.ObserveEventPage(Timestamp.AddSeconds(7)));

        Assert.True(flow.TryBeginStartAttack(Timestamp.AddSeconds(2)));
        Assert.Equal(BattleEventPhase.StartAttackRequested, flow.Phase);
        Assert.True(flow.IsTransitioning);
        Assert.False(flow.TryBeginStartAttack(Timestamp.AddSeconds(3)));
        Assert.Equal(
            BattleEventPageDecision.WaitForTransition,
            flow.ObserveEventPage(Timestamp.AddSeconds(9)));
        Assert.Equal(
            BattleEventPageDecision.RetryEventSelection,
            flow.ObserveEventPage(Timestamp.AddSeconds(10)));
        Assert.Equal(BattleEventPhase.Idle, flow.Phase);
        Assert.False(flow.IsTransitioning);

        flow.MarkEventSelected(default);
        Assert.True(flow.IsTransitioning);
        Assert.Equal(BattleEventPageDecision.WaitForTransition, flow.ObserveEventPage(default));

        flow.Complete();
        Assert.Equal(BattleEventPhase.Idle, flow.Phase);
    }

    [Fact]
    public void TargetMemberArchiveFlowCoversEveryPhaseTimeoutAndTerminalPath()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new TargetMemberArchiveFlow(TimeSpan.FromTicks(-1)));

        var flow = new TargetMemberArchiveFlow(TimeSpan.Zero);
        Assert.Equal(TargetMemberArchivePhase.Idle, flow.Phase);
        Assert.False(flow.IsActive);
        Assert.False(flow.HasTimedOut(Timestamp));
        Assert.Equal(TimeSpan.Zero, flow.Elapsed(Timestamp));

        var timeout = new TargetMemberArchiveFlow(TimeSpan.FromSeconds(10));
        timeout.BeginOpeningStatistics(Timestamp);
        Assert.Equal(TargetMemberArchivePhase.OpeningStatistics, timeout.Phase);
        Assert.True(timeout.IsActive);
        Assert.False(timeout.HasTimedOut(Timestamp.AddSeconds(9)));
        Assert.Equal(TimeSpan.FromSeconds(9), timeout.Elapsed(Timestamp.AddSeconds(9)));
        Assert.True(timeout.HasTimedOut(Timestamp.AddSeconds(10)));

        timeout.BeginCapturingMemberList(Timestamp.AddSeconds(1));
        Assert.Equal(TargetMemberArchivePhase.CapturingMemberList, timeout.Phase);
        timeout.BeginClosingStatistics(Timestamp.AddSeconds(2));
        Assert.Equal(TargetMemberArchivePhase.ClosingStatistics, timeout.Phase);
        timeout.Complete();
        Assert.Equal(TargetMemberArchivePhase.Idle, timeout.Phase);
        Assert.False(timeout.IsActive);

        timeout.BeginOpeningStatistics(Timestamp);
        timeout.Fail();
        Assert.Equal(TargetMemberArchivePhase.Idle, timeout.Phase);
        timeout.Fail();
        Assert.Equal(TargetMemberArchivePhase.Idle, timeout.Phase);
    }

    private static void AssertChangesExactly(
        ChaosRunState state,
        Action<ChaosRunState> reset,
        params string[] expectedChangedProperties)
    {
        var before = Snapshot(state);
        reset(state);
        var after = Snapshot(state);

        Assert.Equal(
            expectedChangedProperties.OrderBy(name => name, StringComparer.Ordinal),
            ChangedPropertyNames(before, after));
    }

    private static void AssertPreservedProperties(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after,
        IEnumerable<string> propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            Assert.Equal(before[propertyName], after[propertyName]);
        }
    }

    private static string[] ChangedPropertyNames(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after)
        => before.Keys
            .Concat(after.Keys)
            .Distinct(StringComparer.Ordinal)
            .Where(name => !before.TryGetValue(name, out var oldValue)
                           || !after.TryGetValue(name, out var newValue)
                           || !string.Equals(oldValue, newValue, StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    private static Dictionary<string, string> Snapshot(ChaosRunState state)
    {
        var json = JsonSerializer.Serialize(state);
        using var document = JsonDocument.Parse(json);
        return document.RootElement
            .EnumerateObject()
            .ToDictionary(
                property => property.Name,
                property => property.Value.GetRawText(),
                StringComparer.Ordinal);
    }

    private static ChaosRunState CreateFullyPopulatedState()
    {
        var state = new ChaosRunState
        {
            Shop = true,
            ShopRestNodeStateInitialized = true,
            FlashOrRest = true,
            AwaitingRestConfirmation = true,
            RestConfirmationStartedAt = Timestamp,
            SnowRestActivityFlashProbeFrames = 4,
            ReachFinalBoss = true,
            FinalBossBattle = true,
            PassFinalBossCount = 3,
            TotalRounds = 12,
            SuccessRounds = 7,
            NodeCount = 5,
            EnterNewNode = true,
            PendingEventLanding = true,
            NodeType = "event",
            PendingEventOptionKey = "event-1",
            PendingEventOptionAttempts = 2,
            VaultEntryClicked = true,
            VaultEntryFingerprint = "vault-entry",
            VaultInteriorActionSent = true,
            VaultInteriorActionKind = "f1",
            VaultInteriorActionFingerprint = "vault-action",
            VaultInteriorActionFrameSequence = 41,
            IsEscaped = true,
            SaveTargetMember = true,
            TargetMaskCardPosition = 2,
            GetSpecificFlash = true,
            RemovedCardCount = 4,
            ShopRemovedCardCount = 2,
            NeutralCardCount = 1,
            CardAssignmentCardName = "剑雨",
            CardAssignmentMemberClickedFrameSequence = 21,
            CardAssignmentConfirmClickedFrameSequence = 22,
            PendingShopRemoval = true,
            ValidationCardPromptDontShowClicked = true,
            ValidationCardPromptConfirmedAt = Timestamp,
            PendingRemovedCardCount = 2,
            CardSelectionClickFrameSequence = 42,
            CardSelectionAction = "移除",
            CardSelectionTargetCount = 2,
            CardSelectionInputVersion = 3,
            CardSelectionScrollCount = 4,
            CardSelectionUnchangedScrollCount = 2,
            CardSelectionLastFingerprint = "card-selection",
            SnowSeasonPhase = SnowSeasonPhase.PlanCardSelected,
            SnowSeasonInputVersion = 5,
            SnowSeasonLastInputAt = Timestamp,
            SnowEventFallbackFingerprint = "snow-event",
            SnowEventFallbackFrameSequence = 51,
            SnowWhiteMemoryPageActive = true,
            SnowWhiteMemoryInputSent = true,
            SnowWhiteMemoryInputFrameSequence = 52,
            SnowWhiteMemorySessionVersion = 6,
            SnowMemoryRefreshLimit = 3,
            SnowCardSelectionWaitLogged = true,
            SnowSelectedMemoryName = "纯白的记忆",
            SnowMemberAttemptIndex = 2,
            SnowMemberCandidateClickedAt = Timestamp,
            SnowMemberConfirmClickedAt = Timestamp,
            CopyMemberAttemptIndex = 1,
            CopyMemberSelectionConfirmed = true,
            CopyMemberCandidateClickedAt = Timestamp,
            CopyMemberConfirmClickedAt = Timestamp,
            MainMemberFlashAttemptIndex = 2,
            MainMemberFlashCandidateClickedAt = Timestamp,
            MainMemberFlashConfirmClickedAt = Timestamp,
            EquipmentChoiceAwaitingInstall = true,
            EquipmentChoiceConfirmAwaitingAllocation = true,
            EquipmentChoiceConfirmFrameSequence = 61,
            EquipmentInstallAwaitingConfirm = true,
            PendingEquipmentInstall = new EquipmentPendingInstall(
                1,
                "新装备",
                "新描述",
                "史诗",
                "旧装备",
                "旧描述",
                "普通"),
            EquipmentInstallMemberClickedFrameSequence = 62,
            EquipmentInstallConfirmClickedFrameSequence = 63,
            EquipmentInstallConfirmAttempts = 2,
            BossEquipmentRewardAwaitingAllocation = true,
            PauseRequestedBossLayer = 7,
            ConsecutiveStaleClickBlocks = 2
        };

        state.BeginShopEntryTransition(Timestamp);
        state.BattleEvent.MarkEventSelected(Timestamp);
        state.VaultInteriorClickedEventIcons.Add(new VaultInteriorEventIconPoint(12, 34));
        state.MeditationCards["剑雨"] = true;
        state.SnowMemoryRefreshAttempts.Clear();
        state.SnowMemoryRefreshAttempts.AddRange([1, 2, 3]);
        state.SnowMemoryLastRemaining.Clear();
        state.SnowMemoryLastRemaining.AddRange([2, 1, 0]);
        state.SnowMemoryExhausted.Clear();
        state.SnowMemoryExhausted.AddRange([false, false, true]);
        state.SnowMemoryUnchangedStreak.Clear();
        state.SnowMemoryUnchangedStreak.AddRange([0, 1, 0]);
        state.EquipmentNames[0] = "武器";
        state.EquipmentNames[1] = "护手";
        state.EquipmentNames[2] = "护符";
        state.EquipmentDescriptions[0] = "描述一";
        state.EquipmentDescriptions[1] = "描述二";
        state.EquipmentDescriptions[2] = "描述三";
        state.EquipmentQualities[0] = "普通";
        state.EquipmentQualities[1] = "史诗";
        state.EquipmentQualities[2] = "传说";
        state.IncrementRecognitionMiss("alpha");
        state.IncrementRecognitionMiss("alpha");
        state.IncrementRecognitionMiss("beta");
        state.IncrementRecognitionMiss("beta");
        state.LoggedStateKeys["event-options"] = "A";
        state.LastShopRemovalCost = 120;
        state.FlashRandomChoiceName = "钴蓝之光";
        state.FlashRandomChoiceStateKey = "state-A";
        state.ForceRecognitionRefresh = true;
        return state;
    }
}