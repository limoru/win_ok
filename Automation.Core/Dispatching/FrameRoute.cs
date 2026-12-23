namespace Automation.Core.Dispatching;

public sealed record FrameRoute<TFrame>(
    string Id,
    int Priority,
    Func<TFrame, bool> Matches,
    Func<TFrame, CancellationToken, ValueTask<bool>> HandleAsync,
    bool UseActionBoundary = true,
    bool AllowFallbackWhenUnhandled = false,
    bool ExpectsCenterConfirmation = false,
    Func<TFrame, int>? ActionRetryAfterFrames = null,
    bool IsPriorityOverlay = false,
    int ActionMaxAttempts = 3,
    Func<TFrame, int>? ActionMaxAttemptsResolver = null);
