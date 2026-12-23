using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ChaosSnowPromiseTests
{
    [Fact]
    public async Task EmptyPriorityConfirmsThePromisePage()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason
        };

        Assert.True(await task.RunOnceAsync(CreateContext(input, config), CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        Assert.InRange(click.X, 0.86, 0.91);
        Assert.InRange(click.Y, 0.88, 0.93);
    }

    [Fact]
    public async Task MissingPriorityRerollsBeforeConfirming()
    {
        var input = new RecordingInputSink();
        var task = new ChaosModeTask();
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.SeasonSelectorKey] = ChaosModeConfigSchema.SnowboundPromiseSeason,
            ["约定优先级"] = new[] { "完全不存在的约定" }
        };

        Assert.True(await task.RunOnceAsync(CreateContext(input, config), CancellationToken.None));

        var click = Assert.Single(input.Clicks);
        // 重新搜索按钮位于卡片下方，不在确认按钮的位置
        Assert.InRange(click.Y, 0.75, 0.86);
    }

    private static TaskContext CreateContext(
        RecordingInputSink input,
        IReadOnlyDictionary<string, object> config)
        => new(
            "snow-promise-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(SharedFrame)),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(BuildOcr()),
            featureMatcher: new StaticFeatureMatcher());

    private static OcrFrameResult BuildOcr()
        => new(
            "2种约定都将被铭记。",
            0.99,
            [
                new OcrTextLine("牺牲", 0.99, new OcrTextRegion(560, 470, 90, 40)),
                new OcrTextLine("精英区战斗结束2次后，选择1张卡牌移除。", 0.99, new OcrTextRegion(470, 520, 300, 40)),
                new OcrTextLine("强迫", 0.99, new OcrTextRegion(1000, 470, 90, 40)),
                new OcrTextLine("完成未知区域3次后，可选择1张卡牌赋予神之闪光。", 0.99, new OcrTextRegion(900, 520, 320, 40)),
                new OcrTextLine("2种约定都将被铭记。", 0.99, new OcrTextRegion(640, 860, 340, 40)),
                new OcrTextLine("重新搜索", 0.99, new OcrTextRegion(380, 750, 120, 30)),
                new OcrTextLine("重新搜索", 0.99, new OcrTextRegion(840, 750, 120, 30)),
                new OcrTextLine("确认", 0.99, new OcrTextRegion(1400, 840, 80, 36))
            ]);

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        private static long _lastSequence = 50000;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        private FrameLease Next()
        {
            var layer = (IBgraFrameLease)frame;
            var sequence = Interlocked.Increment(ref _lastSequence);
            return new TestBgraFrameLease(layer.Frame, sequence);
        }
    }

    private static readonly BgraFrame SharedFrame =
        new(1600, 900, new byte[1600 * 900 * 4]);

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence = 1) : FrameLease(
        sequence,
        DateTimeOffset.Now,
        frame.Width,
        frame.Height,
        "BGRA32"), IBgraFrameLease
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

    private sealed class StaticFeatureMatcher : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => [];
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(
            RelativePoint point,
            CancellationToken cancellationToken = default)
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

        public ValueTask ScrollAsync(
            RelativePoint point,
            int wheelNotches,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
