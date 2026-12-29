using System.Text.Json;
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
/// 批次 W7：稳定模式点击后的自适应轮询，每张轮询帧的抓帧细分写进 settle 轮询第 6 项（与那一帧租约上的一样），
/// 决策帧的 frame 记录带 cap，action 记录带 in。按真实时间等待（同 <see cref="BranchCollectSettleTaskTests"/>），不并行。
/// </summary>
[Collection(nameof(ChaosStableModeTests))]
[Trait("Category", TestCategories.Slow)]
public sealed class InputCaptureTimingSettleTests
{
    private const byte PageA = 30;
    private const byte PageB = 200;

    private static readonly FrameCaptureStats Stats = new(
        "PrintWindow",
        FrameCaptureWakes.Now,
        2.1,
        100,
        801.24,
        new WindowResolveStats(801.24, false, 143, 21, 3.2, 1, 797.0, 797.9, true),
        38.5,
        9.1,
        null,
        849.04);

    [Fact]
    public async Task SettlePollsCarryTheCaptureBreakdownOfEachPolledFrame()
    {
        var source = new StatsCaptureSource();
        var input = new CountingInputSink();
        var logs = new CollectLogSink();
        var context = new TaskContext(
            $"timing-settle-{Guid.NewGuid():N}",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            source,
            input,
            logSink: logs,
            taskConfig: new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.StableModeKey] = true,
                [ChaosModeConfigSchema.StableSettleDelayKey] = 800,
                [ChaosModeConfigSchema.StableAdaptiveSettleKey] = true
            },
            ocr: new ClickScreenOcr(),
            runId: "timing-settle-run");
        source.Brightness = now =>
        {
            var clicked = context.LastInputCompletedAt;
            return clicked == DateTimeOffset.MinValue || now - clicked < TimeSpan.FromMilliseconds(100) ? PageA : PageB;
        };
        var task = new ChaosModeTask(useFrameDispatchBus: true);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var round = 0; round < 40 && input.Clicks == 0; round++)
        {
            Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        }

        Assert.Equal(1, input.Clicks);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await cancellation.CancelAsync();

        var records = logs.Collect().Select(line =>
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }).ToArray();
        var settle = Assert.Single(records, record => record.GetProperty("k").GetString() == "settle");
        var polls = settle.GetProperty("polls").EnumerateArray().ToArray();
        Assert.True(polls.Length >= 2, $"轮询 {polls.Length} 张");
        Assert.All(polls, poll =>
        {
            Assert.Equal(6, poll.GetArrayLength());
            var cap = poll[5];
            Assert.Equal("PrintWindow", cap.GetProperty("be").GetString());
            Assert.Equal("now", cap.GetProperty("wake").GetString());
            Assert.Equal(801.2, cap.GetProperty("res").GetDouble());
            Assert.Equal(1, cap.GetProperty("win").GetProperty("pq").GetInt32());
        });
        var frames = records.Where(record => record.GetProperty("k").GetString() == "frame").ToArray();
        Assert.NotEmpty(frames);
        Assert.All(frames, frame => Assert.Equal(849, frame.GetProperty("cap").GetProperty("tot").GetDouble()));
        var action = records.First(record => record.GetProperty("k").GetString() == "action");
        Assert.Equal("click", action.GetProperty("in").GetProperty("kind").GetString());
    }

    private sealed class StatsLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease, IFrameCaptureDiagnostics
    {
        public BgraFrame Frame { get; } = frame;

        public FrameCaptureStats? CaptureStats => Stats;

        public override void Dispose()
        {
        }
    }

    /// <summary>只支持主动抓帧；每帧整屏同一亮度，带固定的抓帧细分。</summary>
    private sealed class StatsCaptureSource : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence;

        public Func<DateTimeOffset, byte> Brightness { get; set; } = _ => PageA;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("测试帧源只支持主动抓帧。");

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => throw new TimeoutException("test source has no capture loop");

        public ValueTask<FrameLease?> CaptureNowAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.Now;
            var pixels = new byte[1600 * 900 * 4];
            Array.Fill(pixels, Brightness(now));
            return ValueTask.FromResult<FrameLease?>(
                new StatsLease(new BgraFrame(1600, 900, pixels), Interlocked.Increment(ref _sequence), now));
        }
    }

    /// <summary>每帧一页「点击屏幕…」提示，文字每帧不同（每帧都会点）。</summary>
    private sealed class ClickScreenOcr : IOcrProvider
    {
        private static readonly string[] Texts = ["点击屏幕可关闭", "点击屏幕继续", "点击屏幕返回", "点击屏幕跳过"];
        private int _calls;

        public OcrFrameResult Recognize(BgraFrame frame)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            var text = Texts[index % Texts.Length];
            var y = index % 2 == 0 ? 430 : 600;
            return new OcrFrameResult(text, 0.99, [new OcrTextLine(text, 0.99, new OcrTextRegion(700, y, 200, 40))]);
        }
    }

    private sealed class CountingInputSink : IInputSink
    {
        private int _clicks;

        public int Clicks => Volatile.Read(ref _clicks);

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _clicks);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class CollectLogSink : ITaskLogSink
    {
        private readonly List<string> _collect = [];

        public IReadOnlyList<string> Collect()
        {
            lock (_collect)
            {
                return _collect.ToArray();
            }
        }

        public void Log(string sessionId, string message, string? tag = null)
        {
            if (tag != ChaosModeTask.CollectLogTag)
            {
                return;
            }

            lock (_collect)
            {
                _collect.Add(message);
            }
        }
    }
}
