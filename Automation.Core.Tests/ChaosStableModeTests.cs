using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 稳定模式：每帧整屏识别（不复用识别结果、不做底部/中心局部探测、不复用路由结果）；
/// 每次输入后先等待「点击后等待毫秒」，再只用之后才开始拍的新帧做判断。
///
/// 这些测试按真实时间等待，单独放一个不并行的集合，避免整套测试并行时时间判断抖动。
/// </summary>
[Collection(nameof(ChaosStableModeTests))]
[Trait("Category", TestCategories.Slow)]
public sealed class ChaosStableModeTests
{
    private const int SettleMs = 200;

    [Fact]
    public void StableModeIsOnByDefaultWhenTheSchemaIsPresent()
    {
        var withSchema = CreateContext(
            new NullFrameSource(),
            new CountingInputSink(),
            new FixedOcrProvider(SkipResult()),
            config: null,
            schema: ChaosModeConfigSchema.Instance);
        Assert.True(ChaosModeTask.IsStableMode(withSchema));
        Assert.Equal(
            TimeSpan.FromMilliseconds(ChaosModeConfigSchema.StableSettleDelayDefaultMs),
            ChaosModeTask.GetStableSettleDelay(withSchema));

        var turnedOff = CreateContext(
            new NullFrameSource(),
            new CountingInputSink(),
            new FixedOcrProvider(SkipResult()),
            new Dictionary<string, object> { [ChaosModeConfigSchema.StableModeKey] = false },
            ChaosModeConfigSchema.Instance);
        Assert.False(ChaosModeTask.IsStableMode(turnedOff));

        // 测试替身不带 schema 时保持原来的快速模式，已有的提速路径测试不受影响。
        var noSchema = CreateContext(
            new NullFrameSource(),
            new CountingInputSink(),
            new FixedOcrProvider(SkipResult()),
            config: null);
        Assert.False(ChaosModeTask.IsStableMode(noSchema));
    }

    [Theory]
    [InlineData(50, 200)]
    [InlineData(800, 800)]
    [InlineData(99999, 3000)]
    public void SettleDelayIsClamped(int configured, int expected)
    {
        var context = CreateContext(
            new NullFrameSource(),
            new CountingInputSink(),
            new FixedOcrProvider(SkipResult()),
            new Dictionary<string, object> { [ChaosModeConfigSchema.StableSettleDelayKey] = configured });

        Assert.Equal(TimeSpan.FromMilliseconds(expected), ChaosModeTask.GetStableSettleDelay(context));
    }

    [Fact]
    public void StableFrameMustBeNewerAndStartedAfterTheSettleDeadline()
    {
        var notBefore = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var frame = Blank();

        Assert.True(ChaosModeTask.IsStableFrame(new TimedLease(frame, 5, notBefore), 4, notBefore));
        // 拍摄开始时间早于"输入 + 等待"：输入之前就开始的那次抓帧，不能当成点击后的画面。
        Assert.False(ChaosModeTask.IsStableFrame(
            new TimedLease(frame, 5, notBefore.AddMilliseconds(-1)), 4, notBefore));
        // 不比上一张决策帧新。
        Assert.False(ChaosModeTask.IsStableFrame(new TimedLease(frame, 4, notBefore), 4, notBefore));
    }

    [Fact]
    public async Task AfterAClickItWaitsAndDiscardsAFrameStartedBeforeTheSettleDeadline()
    {
        var source = new ScriptedCaptureSource();
        var input = new CountingInputSink();
        var logs = new RecordingLogSink();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = CreateContext(
            source,
            input,
            new FixedOcrProvider(ClickScreenResult()),
            StableConfig(),
            logSink: logs);
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        // 第一帧：「点击屏幕」页面，点一下。
        source.Next = now => [new TimedLease(Blank(), 1, now)];
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        var clickedAt = context.LastInputCompletedAt;

        // 第二帧：先给一张"点击之前就开始拍"的帧，再给一张合格的新帧。
        TimedLease? stale = null;
        TimedLease? fresh = null;
        source.Next = now =>
        {
            stale = new TimedLease(Blank(), 2, clickedAt.AddMilliseconds(-50));
            fresh = new TimedLease(Blank(), 3, now);
            return [stale, fresh];
        };
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        Assert.NotNull(stale);
        Assert.True(stale!.Disposed);
        Assert.NotNull(source.FirstCaptureAfterClickAt);
        Assert.True(
            source.FirstCaptureAfterClickAt!.Value - clickedAt >= TimeSpan.FromMilliseconds(SettleMs - 20),
            $"点击后只等了 {(source.FirstCaptureAfterClickAt!.Value - clickedAt).TotalMilliseconds:0} ms。");
        // 用完整的日志记录核对：context.GetRecentLogs() 只保留最近 100 行，机器忙时
        // 慢帧报告变多，第一轮的日志可能已经被挤掉。
        await WaitForLogAsync(logs, "[stable] 稳定模式已开启");
        await WaitForLogAsync(logs, "[stable] 帧 #2");
        await WaitForLogAsync(logs, "src=stable");
        await cancellation.CancelAsync();
    }

    [Fact]
    public async Task StableModeRunsFullOcrInsteadOfTheCenterConfirmationProbe()
    {
        var frame = Blank();
        var calls = new List<(int Width, int Height)>();
        var ocr = new DelegateOcrProvider(call =>
        {
            calls.Add((call.Width, call.Height));
            return call.Width == 1600 && call.Height == 900
                ? SkipResult()
                : ConfirmationResult(700, 300);
        });
        var input = new CountingInputSink();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = CreateContext(
            new QueuedFrameSource(
                new TimedLease(frame, 1, DateTimeOffset.Now.AddMinutes(1)),
                new TimedLease(frame, 2, DateTimeOffset.Now.AddMinutes(2))),
            input,
            ocr,
            StableConfig());
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        // 快速模式下，点了「跳过」之后下一帧只识别中间区域（见 FrameBusUsesConfirmationRegionAndMappedFullFrameClick）；
        // 稳定模式下第二帧仍然整屏识别。
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        Assert.Equal([(1600, 900), (1600, 900)], calls);
        Assert.DoesNotContain(
            context.GetRecentLogs(),
            log => log.Contains("[roi-probe]", StringComparison.Ordinal)
                   || log.Contains("[reuse]", StringComparison.Ordinal));
        await cancellation.CancelAsync();
    }

    [Fact]
    public async Task OnTimeoutStableModeSkipsTheRoundInsteadOfUsingTheLatestFrame()
    {
        var stable = await RunTwiceWithoutNewFrameAsync(stableMode: true);
        Assert.Equal(0, stable.PeekCalls);
        Assert.Equal(1, stable.OcrCalls);

        // 对照：快速模式在超时后会拿"最新帧"继续，这张帧不检查是否拍于输入之后。
        var fast = await RunTwiceWithoutNewFrameAsync(stableMode: false);
        Assert.Equal(1, fast.PeekCalls);
    }

    private static async Task<(int PeekCalls, int OcrCalls)> RunTwiceWithoutNewFrameAsync(bool stableMode)
    {
        var source = new PeekOnlySource(new TimedLease(Blank(), 1, DateTimeOffset.Now));
        var ocr = new CountingOcrProvider(UnknownResult());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = CreateContext(
            source,
            new CountingInputSink(),
            ocr,
            new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.StableModeKey] = stableMode,
                [ChaosModeConfigSchema.StableSettleDelayKey] = SettleMs,
                ["按钮页快速识别"] = false
            });
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await cancellation.CancelAsync();
        return (source.PeekCalls, ocr.Calls);
    }

    private static async Task WaitForLogAsync(RecordingLogSink logs, string text)
    {
        var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(3);
        while (!logs.Messages.Any(log => log.Contains(text, StringComparison.Ordinal)))
        {
            if (DateTimeOffset.Now > deadline)
            {
                Assert.Fail($"日志里没有「{text}」：{Environment.NewLine}{string.Join(Environment.NewLine, logs.Messages)}");
            }

            await Task.Delay(20);
        }
    }

    private static Dictionary<string, object> StableConfig()
        => new()
        {
            [ChaosModeConfigSchema.StableModeKey] = true,
            [ChaosModeConfigSchema.StableSettleDelayKey] = SettleMs
        };

    private static TaskContext CreateContext(
        IFrameSource frames,
        IInputSink input,
        IOcrProvider ocr,
        Dictionary<string, object>? config,
        TaskConfigSchema? schema = null,
        ITaskLogSink? logSink = null)
        => new(
            "stable-mode-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            frames,
            input,
            logSink: logSink,
            taskConfig: config,
            ocr: ocr,
            taskConfigSchema: schema);

    private sealed class RecordingLogSink : ITaskLogSink
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public void Log(string sessionId, string message, string? tag = null)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }
        }
    }

    private static BgraFrame Blank() => new(1600, 900, new byte[1600 * 900 * 4]);

    private static OcrFrameResult SkipResult()
        => new("跳过", 0.99, [new OcrTextLine("跳过", 0.99, new OcrTextRegion(1485, 810, 60, 30))]);

    private static OcrFrameResult ClickScreenResult()
        => new("点击屏幕", 0.99, [new OcrTextLine("点击屏幕", 0.99, new OcrTextRegion(700, 430, 200, 40))]);

    private static OcrFrameResult UnknownResult()
        => new("未知页面", 0.9, [new OcrTextLine("未知页面", 0.9, new OcrTextRegion(700, 400, 200, 40))]);

    private static OcrFrameResult ConfirmationResult(int x, int y)
        => new(
            "确认 取消",
            0.99,
            [
                new OcrTextLine("确认", 0.99, new OcrTextRegion(x, y, 80, 25)),
                new OcrTextLine("取消", 0.99, new OcrTextRegion(x + 200, y, 80, 25))
            ]);

    /// <summary>帧序号和开始拍摄时间都由测试指定的帧。</summary>
    private sealed class TimedLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public bool Disposed { get; private set; }

        public override void Dispose() => Disposed = true;
    }

    /// <summary>
    /// 支持主动抓帧。每轮第一次抓帧时调用 <see cref="Next"/> 生成这一轮要依次返回的帧，
    /// 并记录这一轮第一次抓帧的时间（用来确认点击后等够了才抓）。
    /// </summary>
    private sealed class ScriptedCaptureSource : IFrameSource, IFrameSourceCaptureNow
    {
        private readonly Queue<FrameLease> _pending = new();

        public Func<DateTimeOffset, FrameLease[]>? Next { get; set; }

        public DateTimeOffset? FirstCaptureAfterClickAt { get; private set; }

        private int _rounds;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("稳定模式不应读取最新帧。");

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => throw new TimeoutException("test source has no queued frame");

        public ValueTask<FrameLease?> CaptureNowAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (_pending.Count == 0 && Next is not null)
            {
                var now = DateTimeOffset.Now;
                _rounds++;
                if (_rounds == 2)
                {
                    FirstCaptureAfterClickAt = now;
                }

                foreach (var lease in Next(now))
                {
                    _pending.Enqueue(lease);
                }

                Next = null;
            }

            return ValueTask.FromResult(_pending.Count > 0 ? _pending.Dequeue() : null);
        }
    }

    /// <summary>不能主动抓帧、等不到新帧，只能"取最新帧"的帧源。</summary>
    private sealed class PeekOnlySource(FrameLease latest) : IFrameSource, IFrameSourceSnapshot
    {
        public int PeekCalls { get; private set; }

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(latest);

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => throw new TimeoutException("test source has no queued frame");

        public FrameLease? TryPeekLatest()
        {
            PeekCalls++;
            return latest;
        }
    }

    private sealed class QueuedFrameSource(params FrameLease[] frames) : IFrameSource
    {
        private readonly Queue<FrameLease> _frames = new(frames);

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_frames.Dequeue());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => _frames.Count > 0
                ? ValueTask.FromResult(_frames.Dequeue())
                : throw new TimeoutException("no more frames");
    }

    private sealed class NullFrameSource : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => throw new TimeoutException();
    }

    private sealed class FixedOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class DelegateOcrProvider(Func<BgraFrame, OcrFrameResult> recognize) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => recognize(frame);
    }

    /// <summary>计数，并声明生产 OCR 才有的诊断能力（复用识别结果只对它生效）。</summary>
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

    private sealed class CountingInputSink : IInputSink
    {
        private int _clicks;

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _clicks);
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

        public async Task WaitForClickCountAsync(int count)
        {
            var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(10);
            while (Volatile.Read(ref _clicks) < count)
            {
                if (DateTimeOffset.Now > deadline)
                {
                    throw new TimeoutException($"等待第 {count} 次点击超时。");
                }

                await Task.Delay(10);
            }
        }
    }
}

[CollectionDefinition(nameof(ChaosStableModeTests), DisableParallelization = true)]
public sealed class ChaosStableModeTestsCollection;
