using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// A screen that has not changed should not be OCR'd again. Same-page frame pairs measure a
/// mean absolute difference around 5 while page changes measure around 42, so a threshold of
/// 5 saves ~38% of OCR calls without missing page changes.
///
/// Reuse is only allowed when the cached recognition actually resolved a consumer: replaying
/// an unrecognised result on a static page would repeat the same failure forever.
///
/// These tests drive a queued frame bus with real timing, so they run in their own
/// non-parallel collection; under the full suite's parallel load a frame could otherwise be
/// coalesced and the call counts would flap.
/// </summary>
[Collection(nameof(FrameOcrReuseTests))]
public sealed class FrameOcrReuseTests
{
    private static BgraFrame Solid(byte value)
    {
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        Array.Fill(frame.Pixels, value);
        return frame;
    }

    /// <summary>Resolves the close-page route, so the frame is published to a consumer.</summary>
    private static OcrFrameResult RecognisedPage()
        => new("点击屏幕", 0.95, [new OcrTextLine("点击屏幕", 0.95, new OcrTextRegion(700, 850, 200, 40))]);

    private static OcrFrameResult UnknownPage()
        => new("未知页面", 0.9, [new OcrTextLine("未知页面", 0.9, new OcrTextRegion(700, 400, 200, 40))]);

    // NOTE: a positive end-to-end reuse test would need two frames with no action in between.
    // The queued frame bus cannot guarantee that (the click of the first frame may land before
    // the second frame is published, and a click intentionally forces a fresh recognition), so
    // that case is covered by the threshold/staleness tests below instead. The negative cases
    // (unrecognised / changed screen) stay deterministic.

    [Theory]
    [InlineData(0.0, 0, true)]
    [InlineData(4.9, 1, true)]
    // The cap is now 40 frames so a static page keeps its recognition instead of paying a
    // full OCR on every frame (battle settlement pages animated their background).
    [InlineData(0.0, 39, true)]
    [InlineData(0.0, 40, false)]
    [InlineData(0.0, 41, false)]
    [InlineData(5.0, 0, false)]
    public void ReuseIsBoundedByStaleness(double screenChange, int consecutiveReuses, bool expected)
        => Assert.Equal(
            expected,
            ChaosModeTask.ShouldReuseFrameRecognition(screenChange, consecutiveReuses));

    [Fact]
    public async Task RecognisesAgainWhenTheScreenChanged()
    {
        // Queued dispatch: the click of the previous frame has not run yet, so the second
        // frame is decided from a screen that really changed.
        var task = new ChaosModeTask(useFrameDispatchBus: true, synchronousFrameBus: false);
        var ocr = new CountingOcrProvider(RecognisedPage());
        var context = CreateContext(
            ocr,
            new ProbeFrameLease(1, Solid(0)),
            new ProbeFrameLease(2, Solid(255)));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.Equal(1, ocr.Calls);

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(2, ocr.Calls);
    }

    [Fact]
    public async Task NeverReusesAnUnrecognisedFrame()
    {
        // Regression: the "点击屏幕可关闭" screen was OCR'd without the tap-to-close line and
        // reuse kept replaying that miss on the static screen, so the page never advanced.
        var task = new ChaosModeTask(useFrameDispatchBus: true);
        var ocr = new CountingOcrProvider(UnknownPage());
        var context = CreateContext(
            ocr,
            new ProbeFrameLease(1, Solid(0)),
            new ProbeFrameLease(2, Solid(0)),
            new ProbeFrameLease(3, Solid(0)));

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        Assert.Equal(3, ocr.Calls);
        Assert.DoesNotContain(
            context.GetRecentLogs(),
            log => log.Contains("[reuse]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(4.9, true)]
    [InlineData(5.0, false)]
    [InlineData(42.3, false)]
    public void ReuseThresholdBoundary(double screenChange, bool expected)
    {
        Assert.Equal(expected, ChaosModeTask.ShouldReuseFrameRecognition(screenChange));
    }

    [Fact]
    public void UnmeasurableScreenChangeNeverReuses()
    {
        Assert.False(ChaosModeTask.ShouldReuseFrameRecognition(double.NaN));
    }

    private static TaskContext CreateContext(
        IOcrProvider ocr,
        params FrameLease[] frames)
        => new(
            "ocr-reuse-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new QueuedFrameSource(frames),
            new NullInputSink(),
            taskConfig: new Dictionary<string, object>
            {
                // These tests count OCR calls; the footer fast path adds one, so keep it off.
                ["按钮页快速识别"] = false
            },
            ocr: ocr);

    private sealed class QueuedFrameSource(params FrameLease[] frames) : IFrameSource
    {
        private int _index;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frames[Math.Min(_index, frames.Length - 1)]);

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            while (_index < frames.Length && frames[_index].Sequence <= afterSequence)
            {
                _index++;
            }

            if (_index >= frames.Length)
            {
                throw new TimeoutException("no more frames");
            }

            return ValueTask.FromResult(frames[_index]);
        }
    }

    /// <summary>Counts calls and advertises the production diagnostics capability.</summary>
    private sealed class CountingOcrProvider(OcrFrameResult result) : IOcrProvider, IOcrDiagnosticsProvider
    {
        public int Calls { get; private set; }

        public string RuntimeConfiguration => "test";

        public OcrCallStats LastCall => OcrCallStats.Empty;

        public OcrFrameResult Recognize(BgraFrame frame)
        {
            Calls++;
            return result;
        }
    }

    private sealed class ProbeFrameLease(long sequence, BgraFrame frame)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class NullInputSink : IInputSink
    {
        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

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

[CollectionDefinition(nameof(FrameOcrReuseTests), DisableParallelization = true)]
public sealed class FrameOcrReuseTestsCollection;
