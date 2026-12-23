using Automation.Core.Arbitration;
using Automation.Core.Targeting;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ConfirmationSessionTests
{
    [Fact]
    public void FactoriesExposeIntentStateAndValidateArguments()
    {
        var source = Observation(10, "source", routeIds: ["", "source-route"]);
        var skipIntent = SkipIntent(source);
        var confirmIntent = ConfirmIntent(source);

        var skip = ConfirmationSession.ForSkip("session", skipIntent, source);
        Assert.Equal(ConfirmationState.AwaitingDialog, skip.State);
        Assert.True(skip.IsActive);
        Assert.Same(skipIntent, skip.Intent);
        Assert.Equal(source.Fingerprint, skip.SourcePageFingerprint);
        Assert.False(skip.HasSourcePageReturned);

        var confirmation = ConfirmationSession.ForConfirmation("session", confirmIntent, source);
        Assert.Equal(ConfirmationState.AwaitingDialog, confirmation.State);
        Assert.True(confirmation.IsActive);
        Assert.Same(confirmIntent, confirmation.Intent);

        Assert.ThrowsAny<ArgumentException>(
            () => ConfirmationSession.ForSkip(" ", skipIntent, source));
        Assert.Throws<ArgumentNullException>(
            () => ConfirmationSession.ForSkip("session", null!, source));
        Assert.Throws<ArgumentNullException>(
            () => ConfirmationSession.ForConfirmation("session", confirmIntent, null!));
    }

    [Fact]
    public void ObservePageValidatesFramesAndCompletesAfterTwoPageChanges()
    {
        var source = Observation(10, "source");
        var session = ConfirmationSession.ForSkip("session", SkipIntent(source), source);

        Assert.Throws<ArgumentNullException>(() => session.ObservePage(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.ObservePage(source, 0));
        Assert.Equal(
            ActionDecisionKind.Wait,
            session.ObservePage(Observation(11, "other", sessionId: "other")).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.ObservePage(source).Kind);

        Assert.Equal(ActionDecisionKind.Wait, session.MarkSkipCommandSent(10).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkSkipCommandSent(10).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.ObservePage(Observation(11, "next-page")).Kind);
        var completed = session.ObservePage(Observation(12, "next-page"));

        Assert.Equal(ActionDecisionKind.Completed, completed.Kind);
        Assert.Equal(ConfirmationState.Completed, session.State);
        Assert.False(session.IsActive);
        Assert.Equal(ActionDecisionKind.Completed, session.ObservePage(Observation(13, "later-page")).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkSkipCommandSent(13).Kind);
    }

    [Fact]
    public void SkipSourcePageRemainsBlockedThenRecoversAfterConfiguredFrames()
    {
        var source = Observation(10, "source", routeIds: ["rest"]);
        var session = ConfirmationSession.ForSkip("session", SkipIntent(source), source);
        session.MarkSkipCommandSent(10);

        var blocked = session.ObservePage(
            Observation(11, "source-ocr-jitter", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.SuppressDuplicate, blocked.Kind);
        Assert.True(session.HasSourcePageReturned);

        var recovered = session.ObservePage(
            Observation(15, "source-ocr-jitter", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.Completed, recovered.Kind);
        Assert.Equal(ConfirmationState.Completed, session.State);
        Assert.True(session.HasSourcePageReturned);
    }

    [Fact]
    public void UnsentSkipWaitsAndSemanticSourceRouteIsAlsoRecognized()
    {
        var source = Observation(10, "source", routeIds: ["rest"]);
        var session = ConfirmationSession.ForSkip("session", SkipIntent(source), source);

        var visible = session.ObservePage(Observation(11, "source", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.SuppressDuplicate, visible.Kind);
        Assert.False(session.HasSourcePageReturned);

        var centerDialog = session.ObservePage(Observation(
            12,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point));
        Assert.Equal(ActionDecisionKind.Wait, centerDialog.Kind);

        var unsentSkip = session.ObservePage(Observation(13, "next-page"));
        Assert.Equal(ActionDecisionKind.Wait, unsentSkip.Kind);

        session.MarkSkipCommandSent(13);
        var semanticSource = session.ObservePage(
            Observation(14, "source-ocr-jitter", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.SuppressDuplicate, semanticSource.Kind);

        var recovered = session.ObservePage(
            Observation(18, "source-ocr-jitter", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.Completed, recovered.Kind);
    }

    [Fact]
    public void ConfirmationObservationAndChangedSourceReturnCompleteTheFlow()
    {
        var source = Observation(10, "source", routeIds: ["rest"]);
        var session = ConfirmationSession.ForConfirmation("session", ConfirmIntent(source), source);

        Assert.Equal(
            ActionDecisionKind.Wait,
            session.ObserveConfirmation(
                Observation(11, "dialog", sessionId: "other", hasCenterConfirmation: true, confirmationPoint: Point)).Kind);
        Assert.Equal(
            ActionDecisionKind.Wait,
            session.ObserveConfirmation(
                Observation(9, "dialog", hasCenterConfirmation: true, confirmationPoint: Point)).Kind);
        Assert.Equal(
            ActionDecisionKind.Wait,
            session.ObserveConfirmation(Observation(10, "no-dialog")).Kind);
        Assert.Equal(
            ActionDecisionKind.Wait,
            session.ObserveConfirmation(
                Observation(11, "dialog-no-point", hasCenterConfirmation: true)).Kind);

        var dialog = Observation(
            12,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point,
            routeIds: ["dialog-route"]);
        Assert.Equal(ActionDecisionKind.ExecuteConfirm, session.ObserveConfirmation(dialog).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(12).Kind);
        Assert.Equal(ConfirmationState.ConfirmClicked, session.State);
        Assert.Equal(ActionDecisionKind.Wait, session.ObserveConfirmation(dialog).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(13).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkSkipCommandSent(13).Kind);

        var changedSource = Observation(14, "source-changed", routeIds: ["rest"]);
        var completed = session.ObservePage(changedSource);
        Assert.Equal(ActionDecisionKind.Completed, completed.Kind);
        Assert.True(session.HasSourcePageReturned);
        Assert.Equal(ActionDecisionKind.Completed, session.ObservePage(Observation(15, "later")).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(16).Kind);
    }

    [Fact]
    public void ConfirmationDialogIdentityHandlesFingerprintJitterRoutesAndCompletion()
    {
        var source = Observation(10, "source", routeIds: ["rest"]);
        var session = ConfirmationSession.ForConfirmation("session", ConfirmIntent(source), source);
        var dialog = Observation(
            11,
            "dialog-a",
            hasCenterConfirmation: true,
            confirmationPoint: Point,
            routeIds: ["dialog-route"]);
        session.ObserveConfirmation(dialog);
        session.MarkConfirmCommandSent(11);

        var sameFingerprint = session.ObservePage(dialog);
        Assert.Equal(ActionDecisionKind.Wait, sameFingerprint.Kind);

        var samePoint = session.ObservePage(Observation(
            12,
            "dialog-b",
            hasCenterConfirmation: true,
            confirmationPoint: new RelativePoint(Point.X + 0.01, Point.Y - 0.01),
            routeIds: ["dialog-route"]));
        Assert.Equal(ActionDecisionKind.Wait, samePoint.Kind);

        var sameRoutes = session.ObservePage(Observation(
            13,
            "dialog-c",
            hasCenterConfirmation: true,
            confirmationPoint: new RelativePoint(0.1, 0.1),
            routeIds: ["dialog-route"]));
        Assert.Equal(ActionDecisionKind.Wait, sameRoutes.Kind);

        var differentDialog = session.ObservePage(Observation(
            14,
            "different-dialog",
            hasCenterConfirmation: true,
            confirmationPoint: new RelativePoint(0.1, 0.1),
            routeIds: ["other-dialog"]));
        Assert.Equal(ActionDecisionKind.Wait, differentDialog.Kind);
        var completed = session.ObservePage(Observation(15, "next-page"));
        Assert.Equal(ActionDecisionKind.Completed, completed.Kind);
    }

    [Fact]
    public void RepeatedConfirmationDialogFailsAndTerminalStateIsReported()
    {
        var source = Observation(10, "source", routeIds: ["rest"]);
        var session = ConfirmationSession.ForConfirmation("session", ConfirmIntent(source), source);
        var dialog = Observation(
            11,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point);
        session.ObserveConfirmation(dialog);
        session.MarkConfirmCommandSent(11);

        var waiting = session.ObservePage(Observation(
            12,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point));
        Assert.Equal(ActionDecisionKind.Wait, waiting.Kind);

        var failed = session.ObservePage(Observation(
            16,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point));
        Assert.Equal(ActionDecisionKind.Failed, failed.Kind);
        Assert.Equal(ConfirmationState.Failed, session.State);
        Assert.False(session.IsActive);
        Assert.Equal(ActionDecisionKind.Failed, session.ObservePage(Observation(17, "later")).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkSkipCommandSent(17).Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(18).Kind);
    }

    [Fact]
    public void SkipIntentRequiresBothSkipAndConfirmCommandsBeforeRecovery()
    {
        var source = Observation(10, "source", routeIds: ["rest"]);
        var session = ConfirmationSession.ForSkip("session", SkipIntent(source), source);

        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(10).Kind);
        session.MarkSkipCommandSent(10);
        Assert.Equal(ConfirmationState.AwaitingDialog, session.State);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(11).Kind);
        Assert.Equal(ConfirmationState.ConfirmClicked, session.State);

        var blocked = session.ObservePage(Observation(12, "source", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.SuppressDuplicate, blocked.Kind);
        var completed = session.ObservePage(Observation(16, "source", routeIds: ["rest"]));
        Assert.Equal(ActionDecisionKind.Completed, completed.Kind);
        Assert.Equal(ActionDecisionKind.Wait, session.MarkConfirmCommandSent(17).Kind);
    }

    [Fact]
    public void DirectConfirmWithoutDialogMetadataCoversNullableIdentityBoundaries()
    {
        var source = Observation(20, "source");
        var session = ConfirmationSession.ForConfirmation("session", ConfirmIntent(source), source);
        var dialog = Observation(
            21,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point);
        session.ObserveConfirmation(dialog);
        session.MarkConfirmCommandSent(-1);

        var noConfirmSequence = session.ObservePage(Observation(
            22,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point));
        Assert.Equal(ActionDecisionKind.Wait, noConfirmSequence.Kind);

        var noRouteIdentity = session.ObservePage(Observation(
            23,
            "different-dialog",
            hasCenterConfirmation: true,
            confirmationPoint: new RelativePoint(0.1, 0.1)));
        Assert.Equal(ActionDecisionKind.Wait, noRouteIdentity.Kind);
        var completed = session.ObservePage(Observation(24, "next-page"));
        Assert.Equal(ActionDecisionKind.Completed, completed.Kind);

        var noDialogMetadata = ConfirmationSession.ForConfirmation(
            "session",
            ConfirmIntent(source),
            source);
        noDialogMetadata.MarkConfirmCommandSent(1);
        var firstDialogFrame = noDialogMetadata.ObservePage(Observation(
            21,
            "dialog",
            hasCenterConfirmation: true,
            confirmationPoint: Point));
        Assert.Equal(ActionDecisionKind.Wait, firstDialogFrame.Kind);
    }
    private static readonly RelativePoint Point = new(0.66, 0.63);

    private static PageObservation Observation(
        long frameSequence,
        string fingerprint,
        string sessionId = "session",
        bool hasCenterConfirmation = false,
        RelativePoint? confirmationPoint = null,
        IReadOnlyList<string>? routeIds = null)
        => new(
            sessionId,
            frameSequence,
            1600,
            900,
            new PageFingerprint(fingerprint),
            hasCenterConfirmation,
            confirmationPoint)
        {
            RouteIds = routeIds ?? Array.Empty<string>()
        };

    private static SkipCurrentContentIntent SkipIntent(PageObservation source)
        => new(
            IntentId.New(),
            CooldownKeys.SkipCurrentContent,
            source.FrameSequence,
            source.Fingerprint,
            "test-skip");

    private static ConfirmCenterDialogIntent ConfirmIntent(PageObservation source)
        => new(
            IntentId.New(),
            CooldownKeys.CenterConfirmation,
            source.FrameSequence,
            source.Fingerprint,
            "test-confirm");
}