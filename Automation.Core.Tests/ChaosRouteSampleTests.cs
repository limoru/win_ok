using System.Text.Json;
using Automation.Core.Configuration;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 路由样本（ChaosModeTask.RouteSamples.cs）：每次点击记一行 JSON，走日志通道（tag「route-sample」），
/// 由界面写进 logs\route-samples.jsonl。任务本身不写文件，所以测试运行不会往诊断目录里写假样本。
/// </summary>
public sealed class ChaosRouteSampleTests
{
    [Fact]
    public async Task EveryClickLogsOneRouteSampleWithRouteAndCoordinates()
    {
        var logs = new TaggedLogSink();
        var input = new ClickRecorder();
        var context = CreateContext(input, logs, Line("关闭", 0.512, 0.929));
        var task = new ChaosModeTask();

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        var sample = Assert.Single(logs.Entries, entry => entry.Tag == ChaosModeTask.RouteSampleLogTag);
        using var json = JsonDocument.Parse(sample.Message);
        var root = json.RootElement;
        Assert.Equal("close-button", root.GetProperty("route").GetString());
        Assert.Equal(Math.Round(click.X, 3), root.GetProperty("x").GetDouble(), 3);
        Assert.Equal(Math.Round(click.Y, 3), root.GetProperty("y").GetDouble(), 3);
        Assert.True(root.GetProperty("frame").GetInt64() > 0);
        Assert.False(string.IsNullOrEmpty(root.GetProperty("action").GetString()));
        Assert.True(root.TryGetProperty("at", out _));
        Assert.True(root.TryGetProperty("stateKey", out _));
    }

    [Fact]
    public async Task NoClickMeansNoRouteSample()
    {
        var logs = new TaggedLogSink();
        var context = CreateContext(new ClickRecorder(), logs, Line("随便一行字", 0.3, 0.3));

        await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None);

        Assert.DoesNotContain(logs.Entries, entry => entry.Tag == ChaosModeTask.RouteSampleLogTag);
    }

    [Fact]
    public void RouteSamplesStayOutOfTheMainWindowLog()
    {
        Assert.False(TaskLogPolicy.ShouldShowInMainWindow(ChaosModeTask.RouteSampleLogTag));
    }

    private const int Width = 1600;
    private const int Height = 900;

    private static OcrTextLine Line(string text, double centerX, double centerY)
    {
        const int width = 60;
        const int height = 30;
        return new OcrTextLine(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((centerX * Width) - (width / 2d)),
                (int)Math.Round((centerY * Height) - (height / 2d)),
                width,
                height));
    }

    private static TaskContext CreateContext(ClickRecorder input, TaggedLogSink logs, params OcrTextLine[] lines)
    {
        var frame = new BgraFrame(Width, Height, new byte[Width * Height * 4]);
        return new TaskContext(
            "route-sample-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new FreshFrameSource(frame),
            input,
            logSink: logs,
            ocr: new FixedOcr(new OcrFrameResult(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines)));
    }

    private sealed class TaggedLogSink : ITaskLogSink
    {
        public List<(string Message, string? Tag)> Entries { get; } = [];

        public void Log(string sessionId, string message, string? tag = null)
        {
            lock (Entries)
            {
                Entries.Add((message, tag));
            }
        }
    }

    private sealed class ClickRecorder : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ScrollAsync(RelativePoint point, int wheelNotches, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class FixedOcr(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class FreshFrameSource(BgraFrame frame) : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public ValueTask<FrameLease?> CaptureNowAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease?>(Next());

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        private FrameLease Next() => new Lease(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class Lease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }
}
