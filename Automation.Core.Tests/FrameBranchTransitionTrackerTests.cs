using Automation.Core.Diagnostics;
using Automation.Core.Dispatching;
using Xunit;

namespace Automation.Core.Tests;

public sealed class FrameBranchTransitionTrackerTests
{
    [Fact]
    public void RepeatedTransitionsQualifyThePredictedConsumer()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 3, minimumConfidence: 0.7);
        FrameBranchTransitionSample? sample = null;

        for (var index = 0; index < 3; index++)
        {
            var frameSequence = 100 + (index * 10);
            Assert.True(tracker.RecordAction(Action(frameSequence, "点击继续")));
            sample = tracker.ObserveFrame(Frame(frameSequence + 1, "shared-confirmation"));
            Assert.NotNull(sample);
            if (index == 0)
            {
                var provisional = tracker.GetPrediction(
                    "card-assign",
                    "card-assign-confirm",
                    "点击继续");
                Assert.NotNull(provisional);
                Assert.False(provisional!.IsQualified);
            }
        }

        Assert.NotNull(sample);
        Assert.Equal("card-assign", sample!.FromConsumerId);
        Assert.Equal("shared-confirmation", sample.ToConsumerId);
        Assert.Equal(3, sample.SampleCount);
        Assert.Equal(1, sample.Confidence, 3);
        Assert.True(sample.IsQualified);
        Assert.True(sample.FirstQualified);
        Assert.True(sample.ExpectedCenterConfirmation);
        Assert.True(sample.ObservedCenterConfirmation);

        var prediction = tracker.GetPrediction("card-assign", "card-assign-confirm", "点击继续");
        Assert.NotNull(prediction);
        Assert.True(prediction!.IsQualified);
        Assert.Equal("shared-confirmation", prediction.TargetConsumerId);
    }

    [Fact]
    public void FrameObservedBeforeActionRegistrationCompletesWhenActionArrives()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1, minimumConfidence: 0.8);

        Assert.Null(tracker.ObserveFrame(Frame(11, "shared-confirmation")));
        var sample = tracker.RecordActionAndResolve(Action(10, "点击跳过"));

        Assert.NotNull(sample);
        Assert.Equal("card-assign", sample!.FromConsumerId);
        Assert.Equal("shared-confirmation", sample.ToConsumerId);
        Assert.Equal(1, sample.SampleCount);
    }

    [Fact]
    public void FrameCapturedBeforeActionIsNotUsedForPrediction()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1, minimumConfidence: 0.8);
        var action = Action(10, "点击跳过");
        var staleFrame = Frame(
            11,
            "shop",
            capturedAt: DateTimeOffset.UtcNow.AddMilliseconds(5));

        Assert.Null(tracker.ObserveFrame(staleFrame));
        Assert.Null(tracker.RecordActionAndResolve(action));

        var freshFrame = Frame(
            12,
            "shared-confirmation",
            capturedAt: DateTimeOffset.UtcNow.AddMilliseconds(200));
        var sample = tracker.ObserveFrame(freshFrame);

        Assert.NotNull(sample);
        Assert.Equal("shared-confirmation", sample!.ToConsumerId);
    }

    [Fact]
    public void DivergentTransitionsDoNotQualifyBelowConfidenceThreshold()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 3, minimumConfidence: 0.8);
        var targets = new[] { "shared-confirmation", "shared-confirmation", "shop" };
        FrameBranchTransitionSample? sample = null;

        for (var index = 0; index < targets.Length; index++)
        {
            var frameSequence = 200 + (index * 10);
            tracker.RecordAction(Action(frameSequence, "点击继续", expectedCenterConfirmation: false));
            sample = tracker.ObserveFrame(Frame(frameSequence + 1, targets[index], hasCenterConfirmation: false));
        }

        Assert.NotNull(sample);
        Assert.Equal(3, sample!.SampleCount);
        Assert.Equal(2, sample.TargetSampleCount);
        Assert.Equal(0.6667, sample.Confidence, 4);
        Assert.False(sample.IsQualified);
        Assert.False(sample.FirstQualified);
        var prediction = tracker.GetPrediction(
            "card-assign",
            "card-assign-confirm",
            "点击继续");
        Assert.NotNull(prediction);
        Assert.False(prediction!.IsQualified);
    }

    [Fact]
    public void ActionDescriptionNormalizationGroupsDynamicNames()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 2, minimumConfidence: 0.8);
        tracker.RecordAction(Action(1, "选择命运「第一项」", expectedCenterConfirmation: false));
        var first = tracker.ObserveFrame(Frame(2, "confirm", hasCenterConfirmation: false));
        tracker.RecordAction(Action(3, "选择命运「第二项」", expectedCenterConfirmation: false));
        var second = tracker.ObserveFrame(Frame(4, "confirm", hasCenterConfirmation: false));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first!.AggregationKey, second!.AggregationKey);
        Assert.Equal(2, second.SampleCount);
    }

    [Fact]
    public void ConstructorAndPublicMethodsRejectInvalidInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameBranchTransitionTracker(0, 0.8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameBranchTransitionTracker(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameBranchTransitionTracker(1, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameBranchTransitionTracker(1, 1.1));

        var tracker = new FrameBranchTransitionTracker();
        Assert.Throws<ArgumentNullException>(() => tracker.RecordAction(null!));
        Assert.ThrowsAny<ArgumentException>(
            () => tracker.RecordAction(Action(1, "action") with { SessionId = " " }));
        Assert.ThrowsAny<ArgumentException>(
            () => tracker.RecordAction(Action(1, "action") with { RunId = "" }));
        Assert.ThrowsAny<ArgumentException>(
            () => tracker.RecordAction(Action(1, "action") with { ConsumerId = " " }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => tracker.RecordAction(Action(-1, "action")));
        Assert.Throws<ArgumentNullException>(() => tracker.ObserveFrame(null!));
        Assert.ThrowsAny<ArgumentException>(
            () => tracker.ObserveFrame(Frame(1, "target") with { SessionId = "" }));
        Assert.ThrowsAny<ArgumentException>(
            () => tracker.ObserveFrame(Frame(1, "target") with { RunId = " " }));
        Assert.ThrowsAny<ArgumentException>(() => tracker.GetPrediction(" ", "key", "action"));
        Assert.Null(tracker.GetPrediction("missing", "key", "action"));
    }

    [Fact]
    public void PendingActionHandlesOlderAndOutOfScopeFramesWithoutCrossingRuns()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1, minimumConfidence: 0.8);
        var now = DateTimeOffset.UtcNow;

        Assert.Null(tracker.RecordActionAndResolve(
            Action(30, "点击继续") with { CapturedAt = now }));
        Assert.Null(tracker.RecordActionAndResolve(
            Action(29, "旧动作") with { CapturedAt = now.AddMilliseconds(1) }));
        Assert.Null(tracker.ObserveFrame(
            Frame(31, "other-session") with
            {
                SessionId = "OTHER",
                CapturedAt = now.AddMilliseconds(2)
            }));
        Assert.Null(tracker.ObserveFrame(
            Frame(31, "other-run") with
            {
                RunId = "other-run",
                CapturedAt = now.AddMilliseconds(3)
            }));
        Assert.Null(tracker.ObserveFrame(
            Frame(30, "same-sequence") with { CapturedAt = now.AddMilliseconds(4) }));

        var sample = tracker.ObserveFrame(
            Frame(31, "shared-confirmation") with { CapturedAt = now.AddMilliseconds(5) });

        Assert.NotNull(sample);
        Assert.Equal(30, sample!.FromFrameSequence);
        Assert.Equal(31, sample.ToFrameSequence);
    }

    [Fact]
    public void CapturedBeforeActionIsBufferedAndExpiredFrameDropsPendingAction()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1, minimumConfidence: 0.8);
        var now = DateTimeOffset.UtcNow;

        tracker.RecordAction(Action(40, "点击跳过") with { CapturedAt = now });
        Assert.Null(tracker.ObserveFrame(
            Frame(41, "stale-capture") with { CapturedAt = now.AddMilliseconds(-1) }));
        var sample = tracker.ObserveFrame(
            Frame(42, "shared-confirmation") with { CapturedAt = now.AddMilliseconds(1) });
        Assert.NotNull(sample);

        tracker.RecordAction(Action(50, "点击继续") with { CapturedAt = now });
        Assert.Null(tracker.ObserveFrame(
            Frame(51, "expired") with { CapturedAt = now.AddSeconds(9) }));
        Assert.Null(tracker.ObserveFrame(
            Frame(52, "after-expiry") with { CapturedAt = now.AddSeconds(10) }));
    }

    [Fact]
    public void BufferedFrameFiltersAndDuplicateProtectionKeepOnlyEligibleFrames()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1, minimumConfidence: 0.8);
        var now = DateTimeOffset.UtcNow;

        Assert.Null(tracker.ObserveFrame(
            Frame(61, "other-session") with
            {
                SessionId = "OTHER",
                CapturedAt = now.AddMilliseconds(1)
            }));
        Assert.Null(tracker.ObserveFrame(
            Frame(61, "other-run") with
            {
                RunId = "other-run",
                CapturedAt = now.AddMilliseconds(1)
            }));
        Assert.Null(tracker.ObserveFrame(
            Frame(60, "same-sequence") with { CapturedAt = now.AddMilliseconds(1) }));
        Assert.Null(tracker.ObserveFrame(
            Frame(62, "old-capture") with { CapturedAt = now.AddMilliseconds(-1) }));
        Assert.Null(tracker.ObserveFrame(
            Frame(63, "eligible") with { CapturedAt = now.AddMilliseconds(1) }));
        Assert.Null(tracker.ObserveFrame(
            Frame(63, "eligible-duplicate") with { CapturedAt = now.AddMilliseconds(2) }));

        var sample = tracker.RecordActionAndResolve(
            Action(60, "点击继续") with { CapturedAt = now });

        Assert.NotNull(sample);
        Assert.Equal(63, sample!.ToFrameSequence);
        Assert.Equal("eligible", sample.ToConsumerId);
    }

    [Fact]
    public void BufferedFramesAreBoundedToTheMostRecentWindow()
    {
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1, minimumConfidence: 0.8);
        var now = DateTimeOffset.UtcNow;

        for (var sequence = 100; sequence < 133; sequence++)
        {
            Assert.Null(tracker.ObserveFrame(
                Frame(sequence, $"buffer-{sequence}") with
                {
                    CapturedAt = now.AddMilliseconds(sequence)
                }));
        }

        Assert.Null(tracker.ObserveFrame(
            Frame(100, "buffer-100-again") with { CapturedAt = now.AddMilliseconds(100) }));
    }
    [Theory]
    [InlineData("debug", false)]
    [InlineData("activity", false)]
    [InlineData("performance", false)]
    [InlineData("branch", false)]
    [InlineData("branch-summary", false)]
    [InlineData(null, true)]
    [InlineData("warning", true)]
    [InlineData("error", true)]
    [InlineData("progress", true)]
    public void MainWindowOnlyShowsImportantLogs(string? tag, bool expected)
        => Assert.Equal(expected, TaskLogPolicy.ShouldShowInMainWindow(tag));

    private static FrameBranchAction Action(
        long frameSequence,
        string description,
        bool expectedCenterConfirmation = true)
        => new(
            "WIN-01",
            "run-1",
            frameSequence,
            DateTimeOffset.UtcNow.AddMilliseconds(frameSequence),
            "card-assign",
            "card-assign",
            $"fingerprint-{frameSequence}",
            "card-assign-confirm",
            description,
            expectedCenterConfirmation);

    private static FrameBranchFrame Frame(
        long frameSequence,
        string consumerId,
        bool hasCenterConfirmation = true,
        DateTimeOffset? capturedAt = null)
        => new(
            "WIN-01",
            "run-1",
            frameSequence,
            capturedAt ?? DateTimeOffset.UtcNow.AddMilliseconds(frameSequence + 100),
            consumerId,
            consumerId,
            $"fingerprint-{frameSequence}",
            hasCenterConfirmation);
}
