using System.Text.Json;
using Automation.Core.DeveloperTools;
using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using OpenCvSharp;
using Xunit;

namespace Automation.Core.Tests;

public sealed class FrameSampleArchiveTests
{





    [Fact]
    public async Task FrameBusArchivesOnlyPublishedFrames()
    {
        var sink = new RecordingFrameSampleSink();
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        var recognized = new OcrFrameResult(
            "点击屏幕",
            0.99,
            [new OcrTextLine("点击屏幕", 0.99, new OcrTextRegion(700, 430, 200, 40))]);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "frame-sample-bus-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(frame)),
            new NoOpInputSink(),
            ocr: new StaticOcrProvider(recognized),
            frameSamples: sink);
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        Assert.Single(sink.Requests);
        Assert.Equal("close-page", sink.Requests[0].ConsumerId);
        Assert.Equal(context.RunId, sink.Requests[0].RunId);
        await cancellation.CancelAsync();
    }

    [Fact]
    public async Task RejectedBackgroundEnqueueIsRetriedOnTheNextFramePoll()
    {
        var sink = new RejectThenAcceptBackgroundSink();
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        var recognized = new OcrFrameResult(
            "关闭",
            0.99,
            [new OcrTextLine("关闭", 0.99, new OcrTextRegion(790, 820, 80, 30))]);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "frame-sample-retry-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new AdvancingFrameSource(frame),
            new NoOpInputSink(),
            taskConfig: new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.RecognitionFallbackWaitRoundsKey] = 1
            },
            ocr: new StaticOcrProvider(recognized),
            frameSamples: sink);
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        Assert.Equal(2, sink.AttemptCount);
        var request = Assert.Single(sink.Requests);
        Assert.Equal(2, request.FrameSequence);
        Assert.False(string.IsNullOrWhiteSpace(request.ConsumerId));
        await cancellation.CancelAsync();
    }

    [Fact]
    public async Task NoConsumerFramesAreArchivedUnderDedicatedSampleCategory()
    {
        var sink = new RecordingFrameSampleSink();
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        var recognized = new OcrFrameResult(
            "未知页面",
            0.99,
            [new OcrTextLine("未知页面", 0.99, new OcrTextRegion(700, 400, 200, 40))]);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "no-consumer-sample-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(frame)),
            new NoOpInputSink(),
            ocr: new StaticOcrProvider(recognized),
            frameSamples: sink);
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        var request = Assert.Single(sink.Requests);
        Assert.Equal("no-consumer", request.ConsumerId);
        Assert.Equal(context.RunId, request.RunId);
        await cancellation.CancelAsync();
    }

    private static FrameSampleRequest CreateRequest(
        string consumerId,
        BgraFrame frame,
        OcrFrameResult ocr,
        string runId = "run-1")
        => new(
            "WIN-01",
            runId,
            consumerId,
            77,
            DateTimeOffset.Parse("2026-10-14T12:34:56.789+08:00"),
            frame,
            ocr,
            "ocr-signature");

    private static OcrFrameResult EmptyOcr() => new(string.Empty, 1, []);

    private static BgraFrame CreateFrame(byte seed, byte blue = 20, byte green = 40)
    {
        var pixels = new byte[4 * 4 * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = blue;
            pixels[offset + 1] = green;
            pixels[offset + 2] = seed;
            pixels[offset + 3] = 255;
        }

        return new BgraFrame(4, 4, pixels);
    }

    private static string CreateTempDirectory()
        => Path.Combine(
            Path.GetTempPath(),
            "KesFrameSampleTests",
            Guid.NewGuid().ToString("N"));

    private sealed class RejectThenAcceptBackgroundSink : IBackgroundFrameSampleArchiveSink
    {
        private int _attemptCount;

        public bool IsEnabled => true;
        public int AttemptCount => Volatile.Read(ref _attemptCount);
        public List<FrameSampleRequest> Requests { get; } = [];

        public bool TryEnqueue(FrameSampleRequest request)
        {
            if (Interlocked.Increment(ref _attemptCount) == 1)
            {
                return false;
            }

            Requests.Add(request);
            return true;
        }

        public ValueTask<FrameSampleArchiveResult?> CaptureAsync(
            FrameSampleRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameSampleArchiveResult?>(null);
    }

    private sealed class RecordingFrameSampleSink : IFrameSampleArchiveSink
    {
        public bool IsEnabled => true;
        public List<FrameSampleRequest> Requests { get; } = [];

        public ValueTask<FrameSampleArchiveResult?> CaptureAsync(
            FrameSampleRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult<FrameSampleArchiveResult?>(null);
        }
    }

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);
    }

    private sealed class AdvancingFrameSource(BgraFrame frame) : IFrameSource
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(NextFrame());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(NextFrame());

        private TestBgraFrameLease NextFrame()
            => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class StaticOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class NoOpInputSink : IInputSink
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

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence = 1) : FrameLease(
        sequence,
        DateTimeOffset.Now,
        frame.Width,
        frame.Height,
        "BGRA32"),
        IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }
}
