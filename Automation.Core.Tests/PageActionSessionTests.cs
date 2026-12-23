using Automation.Core.Arbitration;
using Automation.Core.Targeting;
using Xunit;

namespace Automation.Core.Tests;

public sealed class PageActionSessionTests
{
    [Fact]
    public void ConstructorResolvesSourceRouteAndRejectsInvalidArguments()
    {
        var observation = Observation(10, "page-a");
        var observationWithRoute = Observation(11, "page-b", routeIds: ["route"]);
        var explicitSource = Observation(12, "page-c", routeIds: ["route"]);

        Assert.Equal("action", new PageActionSession("session", "action", observation).SourceRouteId);
        Assert.Equal("route", new PageActionSession("session", "action", observationWithRoute).SourceRouteId);
        Assert.Equal(
            " explicit ",
            new PageActionSession("session", "action", explicitSource, " explicit ").SourceRouteId);
        Assert.ThrowsAny<ArgumentException>(
            () => new PageActionSession(" ", "action", observation));
        Assert.ThrowsAny<ArgumentException>(
            () => new PageActionSession("session", " ", observation));
        Assert.Throws<ArgumentNullException>(
            () => new PageActionSession("session", "action", null!));
    }

    [Fact]
    public void ObserveCoversOtherSessionConfirmationAndRouteChanges()
    {
        var session = new PageActionSession(
            "session",
            "action",
            Observation(10, "source-page", routeIds: ["source-route"]));

        Assert.Equal(
            PageActionObservationKind.Completed,
            session.Observe(Observation(11, "source-page", sessionId: "other"), "action"));
        Assert.Equal(
            PageActionObservationKind.ConfirmationObserved,
            session.Observe(
                Observation(
                    12,
                    "dialog",
                    hasCenterConfirmation: true,
                    confirmationPoint: new RelativePoint(0.5, 0.5)),
                "other-action"));
        Assert.Equal(
            PageActionObservationKind.Completed,
            session.Observe(Observation(13, "source-page"), "other-action"));
        Assert.Equal(
            PageActionObservationKind.SourcePageStillPresent,
            session.Observe(Observation(14, "source-page"), "action"));
        Assert.Throws<ArgumentNullException>(() => session.Observe(null!, "action"));
    }

    [Fact]
    public void RetryAttemptAndRecoveryPoliciesCoverAllBoundaries()
    {
        var session = new PageActionSession("session", "action", Observation(10, "page"));
        Assert.True(session.CanCancelAfterUnhandledAttempt);
        Assert.Equal(0, session.AttemptCount);
        Assert.Equal(-1, session.LastCommandFrameSequence);
        Assert.Equal(0, session.RecoveryCount);
        Assert.Equal(-1, session.LastRecoveryFrameSequence);

        Assert.False(session.CanRetryAfter(10, 5, 2));
        Assert.False(session.CanRecoverAfter(10, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.CanRetryAfter(10, 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.CanRetryAfter(10, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.HasReachedAttemptLimit(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.CanRecoverAfter(10, 0));
        Assert.False(session.HasReachedAttemptLimit(2));

        session.MarkCommandSent(10);
        Assert.False(session.CanCancelAfterUnhandledAttempt);
        Assert.Equal(1, session.AttemptCount);
        Assert.Equal(10, session.LastCommandFrameSequence);
        Assert.False(session.CanRetryAfter(14, 5, 2));
        Assert.False(session.CanRetryAfter(9, 1, 2));
        Assert.True(session.CanRetryAfter(15, 5, 2));
        Assert.False(session.HasReachedAttemptLimit(2));

        session.MarkCommandSent(9);
        Assert.Equal(2, session.AttemptCount);
        Assert.Equal(10, session.LastCommandFrameSequence);
        session.MarkCommandSent(20);
        Assert.Equal(3, session.AttemptCount);
        Assert.Equal(20, session.LastCommandFrameSequence);
        Assert.False(session.CanRetryAfter(30, 1, 2));
        Assert.True(session.HasReachedAttemptLimit(2));
        Assert.False(session.HasReachedAttemptLimit(4));

        Assert.False(session.CanRecoverAfter(19, 1));
        Assert.True(session.CanRecoverAfter(21, 1));
        session.MarkRecoveryDecision(25);
        Assert.Equal(1, session.RecoveryCount);
        Assert.Equal(25, session.LastRecoveryFrameSequence);
        Assert.False(session.CanRecoverAfter(26, 2));
        Assert.True(session.CanRecoverAfter(27, 2));

        session.MarkRecoveryDecision(24);
        Assert.Equal(2, session.RecoveryCount);
        Assert.Equal(25, session.LastRecoveryFrameSequence);
    }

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
}