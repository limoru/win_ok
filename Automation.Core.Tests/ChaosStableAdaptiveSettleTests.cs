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
/// 稳定模式「点击后自适应等待」：点击后先等最短时间（设定值 × 0.35，至少 200 ms），之后轮询拍帧；
/// 只有画面与上一张决策帧明显不同、并且与前一张轮询帧几乎相同时才提前用这一帧判断，否则等满
/// 「点击后等待毫秒」，和原来一样。
///
/// 按真实时间等待，与 <see cref="ChaosStableModeTests"/> 同在不并行的集合里。
/// </summary>
[Collection(nameof(ChaosStableModeTests))]
[Trait("Category", TestCategories.Slow)]
public sealed class ChaosStableAdaptiveSettleTests
{
    private const int SettleMs = 800;

    /// <summary>默认 800 ms 时的最短等待：800 × 0.35 = 280 ms。</summary>
    private const int MinimumMs = 280;

    private const byte PageA = 30;
    private const byte PageB = 200;

    [Theory]
    [InlineData(800, 280)]
    [InlineData(200, 200)]
    [InlineData(500, 200)]
    [InlineData(3000, 1050)]
    public void MinimumWaitIsAThirdOfTheSettingButAtLeast200Ms(int settleMs, int expectedMs)
        => Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            ChaosModeTask.GetAdaptiveSettleMinimum(TimeSpan.FromMilliseconds(settleMs)));

    [Theory]
    [InlineData(40.0, 0.0, true)]
    [InlineData(8.1, 2.4, true)]
    [InlineData(8.0, 0.0, false)]
    [InlineData(40.0, 2.5, false)]
    [InlineData(double.NaN, 0.0, false)]
    [InlineData(40.0, double.NaN, false)]
    public void OnlyAChangedAndStillScreenEndsTheWaitEarly(double fromDecision, double fromPreviousPoll, bool expected)
        => Assert.Equal(expected, ChaosModeTask.IsSettledPageChange(fromDecision, fromPreviousPoll));

    [Fact]
    public void AdaptiveWaitIsAnAdvancedOptionThatDefaultsToOn()
    {
        var option = Assert.Single(
            ChaosModeConfigSchema.Instance.Groups
                .Single(group => group.DisplayName == ChaosModeConfigSchema.AdvancedGroupName)
                .Options,
            option => option.Key == ChaosModeConfigSchema.StableAdaptiveSettleKey);
        Assert.Equal(TaskConfigValueKind.Boolean, option.Kind);
        Assert.True(option.DefaultValue is true);
        Assert.Contains("关闭则每次固定等满「点击后等待毫秒」", option.Description, StringComparison.Ordinal);

        var source = new TimelineCaptureSource();
        Assert.True(ChaosModeTask.IsAdaptiveSettleEnabled(CreateContext(source, new ClickSink(), new RecordingOcr(), null, ChaosModeConfigSchema.Instance)));
        Assert.False(ChaosModeTask.IsAdaptiveSettleEnabled(CreateContext(
            source,
            new ClickSink(),
            new RecordingOcr(),
            new Dictionary<string, object> { [ChaosModeConfigSchema.StableAdaptiveSettleKey] = false },
            ChaosModeConfigSchema.Instance)));
    }

    [Fact]
    public async Task APageThatSwitchedAndStoppedIsUsedBeforeTheSettleDelay()
    {
        var run = await RunClickThenNextFrameAsync(
            adaptive: true,
            (sinceClick, _) => sinceClick < TimeSpan.FromMilliseconds(100) ? PageA : PageB);

        Assert.True(
            run.DecisionCapturedSinceClick >= TimeSpan.FromMilliseconds(MinimumMs),
            $"决策帧在点击后 {run.DecisionCapturedSinceClick.TotalMilliseconds:0} ms 拍摄，早于最短等待。");
        Assert.True(
            run.DecidedSinceClick < TimeSpan.FromMilliseconds(SettleMs - 50),
            $"点击后 {run.DecidedSinceClick.TotalMilliseconds:0} ms 才判断，没有提前。");
        Assert.Equal(PageB, run.DecisionBrightness);
        Assert.Contains(run.Logs, log => log.Contains("src=stable-early", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnchangedScreenWaitsTheFullSettleDelay()
    {
        var run = await RunClickThenNextFrameAsync(adaptive: true, (_, _) => PageA);

        AssertWaitedFullSettle(run);
        // 自适应等待确实在轮询，只是画面和决策帧一样，不提前。
        Assert.True(run.CapturesBeforeSettle >= 2, $"轮询了 {run.CapturesBeforeSettle} 帧。");
    }

    [Fact]
    public async Task AScreenThatKeepsMovingWaitsTheFullSettleDelay()
    {
        // 每一帧都和前一帧不同（动画）：与决策帧不同，但从来没有停下来。
        var run = await RunClickThenNextFrameAsync(
            adaptive: true,
            (_, sequence) => (byte)(sequence % 2 == 0 ? 100 : 160));

        AssertWaitedFullSettle(run);
        Assert.True(run.CapturesBeforeSettle >= 2, $"轮询了 {run.CapturesBeforeSettle} 帧。");
    }

    [Fact]
    public async Task WithTheSwitchOffItAlwaysWaitsTheFullSettleDelay()
    {
        var run = await RunClickThenNextFrameAsync(
            adaptive: false,
            (sinceClick, _) => sinceClick < TimeSpan.FromMilliseconds(100) ? PageA : PageB);

        AssertWaitedFullSettle(run);
        Assert.Equal(0, run.CapturesBeforeSettle);
    }

    [Fact]
    public async Task ASourceThatCannotCaptureOnDemandKeepsTheOriginalWait()
    {
        var source = new CaptureLoopOnlySource();
        var input = new ClickSink();
        var ocr = new RecordingOcr();
        var logs = new RecordingLogSink();
        var context = CreateContext(source, input, ocr, AdaptiveConfig(adaptive: true), logSink: logs);
        source.Brightness = now =>
        {
            var clicked = context.LastInputCompletedAt;
            return clicked == DateTimeOffset.MinValue || now - clicked < TimeSpan.FromMilliseconds(100) ? PageA : PageB;
        };
        var task = new ChaosModeTask(useFrameDispatchBus: true);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        var clickedAt = context.LastInputCompletedAt;
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        var decision = ocr.CallAt(1);
        var captured = source.CapturedAt(decision.Frame);
        Assert.True(
            captured - clickedAt >= TimeSpan.FromMilliseconds(SettleMs),
            $"决策帧在点击后 {(captured - clickedAt).TotalMilliseconds:0} ms 拍摄。");
        // 等满设定值之前没有向帧源要过帧。
        Assert.DoesNotContain(
            source.WaitCalls,
            call => call > clickedAt && call < clickedAt + TimeSpan.FromMilliseconds(SettleMs));
        await cancellation.CancelAsync();
    }

    private static void AssertWaitedFullSettle(RunResult run)
    {
        Assert.True(
            run.DecisionCapturedSinceClick >= TimeSpan.FromMilliseconds(SettleMs),
            $"决策帧在点击后 {run.DecisionCapturedSinceClick.TotalMilliseconds:0} ms 拍摄，没有等满 {SettleMs} ms。");
        Assert.DoesNotContain(run.Logs, log => log.Contains("src=stable-early", StringComparison.Ordinal));
    }

    private sealed record RunResult(
        TimeSpan DecisionCapturedSinceClick,
        TimeSpan DecidedSinceClick,
        byte DecisionBrightness,
        int CapturesBeforeSettle,
        IReadOnlyList<string> Logs);

    /// <summary>
    /// 第一帧（页面 A）点「点击屏幕」，第二轮按 <paramref name="brightness"/> 给出点击之后的画面，
    /// 返回第二轮用来判断的那一帧是什么时候拍的。
    /// </summary>
    private static async Task<RunResult> RunClickThenNextFrameAsync(
        bool adaptive,
        Func<TimeSpan, long, byte> brightness)
    {
        var source = new TimelineCaptureSource();
        var input = new ClickSink();
        var ocr = new RecordingOcr();
        var logs = new RecordingLogSink();
        var context = CreateContext(source, input, ocr, AdaptiveConfig(adaptive), logSink: logs);
        source.Brightness = (now, sequence) =>
        {
            var clicked = context.LastInputCompletedAt;
            return clicked == DateTimeOffset.MinValue
                ? PageA
                : brightness(now - clicked, sequence);
        };
        var task = new ChaosModeTask(useFrameDispatchBus: true);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        var clickedAt = context.LastInputCompletedAt;
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await cancellation.CancelAsync();

        var decision = ocr.CallAt(1);
        var capture = source.Find(decision.Frame);
        var capturesBeforeSettle = source.Captures.Count(item =>
            item.CapturedAt > clickedAt
            && item.CapturedAt < clickedAt + TimeSpan.FromMilliseconds(SettleMs));
        return new RunResult(
            capture.CapturedAt - clickedAt,
            decision.At - clickedAt,
            capture.Brightness,
            capturesBeforeSettle,
            logs.Messages);
    }

    private static Dictionary<string, object> AdaptiveConfig(bool adaptive)
        => new()
        {
            [ChaosModeConfigSchema.StableModeKey] = true,
            [ChaosModeConfigSchema.StableSettleDelayKey] = SettleMs,
            [ChaosModeConfigSchema.StableAdaptiveSettleKey] = adaptive
        };

    private static TaskContext CreateContext(
        IFrameSource frames,
        IInputSink input,
        IOcrProvider ocr,
        Dictionary<string, object>? config,
        TaskConfigSchema? schema = null,
        ITaskLogSink? logSink = null)
        => new(
            $"stable-adaptive-{Guid.NewGuid():N}",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            frames,
            input,
            logSink: logSink,
            taskConfig: config,
            ocr: ocr,
            taskConfigSchema: schema);

    private static BgraFrame Uniform(byte value)
    {
        var pixels = new byte[1600 * 900 * 4];
        Array.Fill(pixels, value);
        return new BgraFrame(1600, 900, pixels);
    }

    private static OcrFrameResult ClickScreenResult()
        => new("点击屏幕", 0.99, [new OcrTextLine("点击屏幕", 0.99, new OcrTextRegion(700, 430, 200, 40))]);

    private sealed class TimedLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    /// <summary>支持主动抓帧；每次抓帧按当时的时间和帧序号生成一张纯色画面。</summary>
    private sealed class TimelineCaptureSource : IFrameSource, IFrameSourceCaptureNow
    {
        private readonly object _gate = new();
        private readonly List<(BgraFrame Frame, long Sequence, DateTimeOffset CapturedAt, byte Brightness)> _captures = [];
        private long _sequence;

        public Func<DateTimeOffset, long, byte> Brightness { get; set; } = (_, _) => PageA;

        public IReadOnlyList<(BgraFrame Frame, long Sequence, DateTimeOffset CapturedAt, byte Brightness)> Captures
        {
            get
            {
                lock (_gate)
                {
                    return _captures.ToArray();
                }
            }
        }

        public (BgraFrame Frame, long Sequence, DateTimeOffset CapturedAt, byte Brightness) Find(BgraFrame frame)
            => Captures.Single(item => ReferenceEquals(item.Frame, frame));

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("测试帧源只支持主动抓帧。");

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => throw new TimeoutException("test source has no capture loop");

        public ValueTask<FrameLease?> CaptureNowAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.Now;
            long sequence;
            lock (_gate)
            {
                sequence = ++_sequence;
            }

            var brightness = Brightness(now, sequence);
            var frame = Uniform(brightness);
            lock (_gate)
            {
                _captures.Add((frame, sequence, now, brightness));
            }

            return ValueTask.FromResult<FrameLease?>(new TimedLease(frame, sequence, now));
        }
    }

    /// <summary>不能主动抓帧，只有后台抓帧循环（每 20 ms 一帧）的帧源。</summary>
    private sealed class CaptureLoopOnlySource : IFrameSource
    {
        private readonly object _gate = new();
        private readonly Dictionary<BgraFrame, DateTimeOffset> _captured = new(ReferenceEqualityComparer.Instance);
        private readonly List<DateTimeOffset> _waitCalls = [];
        private long _sequence;

        public Func<DateTimeOffset, byte> Brightness { get; set; } = _ => PageA;

        public IReadOnlyList<DateTimeOffset> WaitCalls
        {
            get
            {
                lock (_gate)
                {
                    return _waitCalls.ToArray();
                }
            }
        }

        public DateTimeOffset CapturedAt(BgraFrame frame)
        {
            lock (_gate)
            {
                return _captured[frame];
            }
        }

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public async ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _waitCalls.Add(DateTimeOffset.Now);
            }

            await Task.Delay(20, cancellationToken);
            return Next();
        }

        private FrameLease Next()
        {
            var now = DateTimeOffset.Now;
            var frame = Uniform(Brightness(now));
            long sequence;
            lock (_gate)
            {
                sequence = ++_sequence;
                _captured[frame] = now;
            }

            return new TimedLease(frame, sequence, now);
        }
    }

    private sealed class RecordingOcr : IOcrProvider
    {
        private readonly List<(BgraFrame Frame, DateTimeOffset At)> _calls = [];

        public (BgraFrame Frame, DateTimeOffset At) CallAt(int index)
        {
            lock (_calls)
            {
                Assert.True(_calls.Count > index, $"OCR 只被调用了 {_calls.Count} 次。");
                return _calls[index];
            }
        }

        public OcrFrameResult Recognize(BgraFrame frame)
        {
            lock (_calls)
            {
                _calls.Add((frame, DateTimeOffset.Now));
            }

            return ClickScreenResult();
        }
    }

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

    private sealed class ClickSink : IInputSink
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
