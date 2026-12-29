using Automation.Core.Frames;

namespace Automation.Targets.Windows;

public sealed class BgraFrameLease : FrameLease, IBgraFrameLease, IFrameCaptureDiagnostics
{
    public BgraFrameLease(
        long sequence,
        DateTimeOffset capturedAt,
        BgraFrame frame,
        WindowsCaptureMethod captureMethod,
        FrameCaptureStats? captureStats = null)
        : base(sequence, capturedAt, frame.Width, frame.Height, "BGRA32")
    {
        Frame = frame;
        CaptureMethod = captureMethod;
        CaptureStats = captureStats;
    }

    public BgraFrame Frame { get; }
    public WindowsCaptureMethod CaptureMethod { get; }

    /// <summary>这一帧的抓帧耗时细分（批次 W7）；不是抓帧循环产出的帧为 null。</summary>
    public FrameCaptureStats? CaptureStats { get; }

    public override void Dispose()
    {
    }
}
