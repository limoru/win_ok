namespace Automation.Core.Frames;

/// <summary>
/// Cheap, non-blocking access to an already captured frame that is newer than a given
/// sequence and captured after a given instant.
///
/// The run loop uses it before asking for a new capture: while OCR and routing were running,
/// the capture loop very often produced a frame that is already "after the last action", so
/// forcing another capture would only add one capture latency to every decision. Unlike
/// <see cref="IFrameSourceSnapshot.TryPeekLatest"/> this never requests a capture and never
/// blocks. Sources that do not implement it simply capture on demand instead.
/// </summary>
public interface IFrameSourceFreshFrame
{
    FrameLease? TryTakeFresh(long afterSequence, DateTimeOffset minimumCapturedAt);
}
