namespace Automation.Core.Frames;

/// <summary>
/// Optional capability: expose the newest captured frame **without consuming it**.
///
/// <see cref="IFrameSource.WaitNextAsync"/> hands frames out and advances the cursor, so it
/// cannot be used to ask "has the screen already changed since the frame I am about to act
/// on?". Sources that can answer that implement this interface; everything else simply
/// does not, and callers must fall back to acting without the check.
/// </summary>
public interface IFrameSourceSnapshot
{
    /// <summary>
    /// Newest frame, or null when nothing has been captured yet. The caller owns the
    /// returned lease and must dispose it.
    /// </summary>
    FrameLease? TryPeekLatest();
}
