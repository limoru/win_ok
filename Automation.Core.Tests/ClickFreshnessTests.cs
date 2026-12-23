using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// A click must not be delivered when the screen has already moved away from the frame the
/// decision was made on. The pipeline needs ~2 s per frame, which is how a "click rest node"
/// ended up hitting the safe zone's training station.
/// </summary>
public sealed class ClickFreshnessTests
{
    private static BgraFrame Solid(byte value)
    {
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        Array.Fill(frame.Pixels, value);
        return frame;
    }

    private static TaskContext CreateContext(
        BgraFrame decisionFrame,
        FrameLease? peeked,
        RecordingInputSink input)
        => new(
            "click-freshness-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new PeekableFrameSource(new ProbeFrameLease(1, decisionFrame), peeked),
            input,
            ocr: new StaticOcrProvider(new OcrFrameResult(
                "发起攻击",
                0.99,
                [new OcrTextLine("发起攻击", 0.99, new OcrTextRegion(764, 747, 127, 40))])));

    [Fact]
    public async Task SkipsTheClickWhenTheScreenAlreadyChanged()
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var context = CreateContext(
            Solid(0),
            new ProbeFrameLease(2, Solid(255)),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Empty(input.Clicks);
        Assert.Equal(1, task.RunState.ConsecutiveStaleClickBlocks);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("画面已变化", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClicksWhenThePeekedFrameMatchesTheDecisionFrame()
    {
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var context = CreateContext(
            Solid(0),
            new ProbeFrameLease(2, Solid(0)),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Single(input.Clicks);
        Assert.Equal(0, task.RunState.ConsecutiveStaleClickBlocks);
    }

    [Fact]
    public async Task FailsOpenAfterRepeatedStaleBlocks()
    {
        var task = new ChaosModeTask();
        task.RunState.ConsecutiveStaleClickBlocks = 2;
        var input = new RecordingInputSink();
        var context = CreateContext(
            Solid(0),
            new ProbeFrameLease(2, Solid(255)),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        // Third consecutive block: click anyway so a constantly animating page cannot stall.
        Assert.Single(input.Clicks);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("仍执行点击", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllowsClickWhenTheControlOnlyShimmers()
    {
        // Live calibration: an idle rest/meditation icon pulses by 16–30 while the whole screen
        // stays below 10. That is an animation, not a page change, so the click must go out.
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var context = CreateContext(
            Solid(0),
            new ProbeFrameLease(2, SolidWithPatch(0, 25, 764, 747, 127, 40)),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Single(input.Clicks);
        Assert.Equal(0, task.RunState.ConsecutiveStaleClickBlocks);
    }

    [Fact]
    public async Task BlocksClickWhenTheControlUnderTheCursorWasReplaced()
    {
        // The control vanished while the rest of the screen barely moved (dialog closed):
        // the local check must still refuse this click.
        var task = new ChaosModeTask();
        var input = new RecordingInputSink();
        var context = CreateContext(
            Solid(0),
            new ProbeFrameLease(2, SolidWithPatch(0, 255, 764, 747, 127, 40)),
            input);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Empty(input.Clicks);
        Assert.Equal(1, task.RunState.ConsecutiveStaleClickBlocks);
    }

    private static BgraFrame SolidWithPatch(
        byte background,
        byte patch,
        int x,
        int y,
        int width,
        int height)
    {
        var frame = Solid(background);
        for (var row = y; row < y + height; row++)
        {
            var offset = (row * frame.Stride) + (x * 4);
            for (var column = 0; column < width; column++)
            {
                frame.Pixels[offset] = patch;
                frame.Pixels[offset + 1] = patch;
                frame.Pixels[offset + 2] = patch;
                offset += 4;
            }
        }

        return frame;
    }

    private sealed class PeekableFrameSource(FrameLease latest, FrameLease? peeked)
        : IFrameSource, IFrameSourceSnapshot
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(latest);

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(latest);

        public FrameLease? TryPeekLatest() => peeked;
    }

    private sealed class ProbeFrameLease(long sequence, BgraFrame frame)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class StaticOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
