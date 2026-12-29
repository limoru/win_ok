using System.Text.Json;
using Automation.Core.Configuration;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W6：稳定模式点击后的等待记成 settle 记录（与 action 记录对得上），按名额把决策帧 + 轮询帧交给截图存储；
/// 等待行为本身不变（与 <see cref="ChaosStableAdaptiveSettleTests"/> 同一套计时）。按真实时间等待，不并行。
/// </summary>
[Collection(nameof(ChaosStableModeTests))]
[Trait("Category", TestCategories.Slow)]
public sealed class BranchCollectSettleTaskTests(ITestOutputHelper output)
{
    private const byte PageA = 30;
    private const byte PageB = 200;

    [Fact]
    public async Task EarlySettleIsRecordedWithPollsAndScreenshots()
    {
        var run = await RunAsync(
            settleMs: 800,
            adaptive: true,
            clicks: 1,
            (sinceClick, _) => sinceClick < TimeSpan.FromMilliseconds(100) ? PageA : PageB);

        var settle = Assert.Single(run.Settles);
        var action = run.Actions[0];
        output.WriteLine(settle.GetRawText());
        // 与触发它的 action 记录对得上：sid、run、seq、t。
        Assert.Equal(action.GetProperty("sid").GetString(), settle.GetProperty("sid").GetString());
        Assert.Equal(action.GetProperty("run").GetString(), settle.GetProperty("run").GetString());
        Assert.Equal(action.GetProperty("seq").GetInt64(), settle.GetProperty("seq").GetInt64());
        Assert.Equal(action.GetProperty("t").GetString(), settle.GetProperty("t").GetString());
        Assert.Equal(action.GetProperty("action").GetString(), settle.GetProperty("action").GetString());
        Assert.Equal(0, settle.GetProperty("alag").GetInt64());
        Assert.Equal(2, settle.GetProperty("v").GetInt32());
        Assert.Equal(800, settle.GetProperty("settleMs").GetInt32());
        Assert.Equal(280, settle.GetProperty("minMs").GetInt32());
        Assert.Equal("early", settle.GetProperty("end").GetString());
        Assert.Equal("settled", settle.GetProperty("stop").GetString());
        Assert.True(settle.GetProperty("dms").GetInt64() <= 0);

        // 第一张轮询帧没有上一张可比（null），所以至少要两张才能判断停稳。
        var polls = settle.GetProperty("polls").EnumerateArray().ToArray();
        Assert.True(polls.Length >= 2, $"轮询 {polls.Length} 张");
        Assert.True(polls[0][0].GetInt64() >= 280, $"第一张轮询帧在输入后 {polls[0][0].GetInt64()} ms");
        Assert.Equal(JsonValueKind.Null, polls[0][2].ValueKind);
        Assert.True(polls[^1][1].GetDouble() > 8);
        Assert.True(polls[^1][2].GetDouble() < 2.5);
        // 第 5 项：与最后拿去做决策的帧的差异（最后一张轮询帧就是它，为 0；点击前的页面 A 那几张很大）。
        Assert.Equal(0, polls[^1][4].GetDouble());
        Assert.All(polls, poll => Assert.Equal(JsonValueKind.Number, poll[4].ValueKind));

        // 最后拿去判断的帧就是最后一张轮询帧，也就是下一条 frame 记录。
        var nextFrame = run.Frames[1];
        Assert.Equal(nextFrame.GetProperty("seq").GetInt64(), settle.GetProperty("fseq").GetInt64());
        Assert.Equal(polls[^1][0].GetInt64(), settle.GetProperty("fms").GetInt64());
        Assert.True(settle.GetProperty("fms").GetInt64() < 800);

        // 截图：决策帧（页面 A）+ 每张轮询帧；路径前缀写进记录。
        var batch = Assert.Single(run.Sink.Batches);
        Assert.Equal(polls.Length + 1, settle.GetProperty("nImg").GetInt32());
        Assert.Equal(batch.Shots.Count, settle.GetProperty("nImg").GetInt32());
        Assert.Equal(run.Sink.Stems[0], settle.GetProperty("img").GetString());
        Assert.Equal(0, batch.Shots[0].Index);
        Assert.Equal(0, batch.Shots[0].Milliseconds);
        Assert.Equal(PageA, batch.Shots[0].Frame.Pixels[0]);
        Assert.Equal(PageB, batch.Shots[^1].Frame.Pixels[0]);
        Assert.Equal(polls[0][0].GetInt64(), batch.Shots[1].Milliseconds);
        Assert.Equal(action.GetProperty("route").GetString(), batch.Route);
        Assert.Equal(action.GetProperty("seq").GetInt64(), batch.Sequence);
    }

    [Fact]
    public async Task FixedWaitIsRecordedAsFullWithTheFinalFrame()
    {
        var run = await RunAsync(
            settleMs: 800,
            adaptive: false,
            clicks: 1,
            (sinceClick, _) => sinceClick < TimeSpan.FromMilliseconds(100) ? PageA : PageB);

        var settle = Assert.Single(run.Settles);
        output.WriteLine(settle.GetRawText());
        Assert.Equal("full", settle.GetProperty("end").GetString());
        Assert.Equal("off", settle.GetProperty("stop").GetString());
        Assert.Equal(JsonValueKind.Null, settle.GetProperty("minMs").ValueKind);
        Assert.Empty(settle.GetProperty("polls").EnumerateArray());
        Assert.True(settle.GetProperty("fms").GetInt64() >= 800);
        Assert.True(settle.GetProperty("fchg")[0].GetDouble() > 8);
        Assert.Equal(JsonValueKind.Null, settle.GetProperty("fchg")[1].ValueKind);
        Assert.True(settle.GetProperty("waitMs").GetInt64() >= 700);
        // 决策帧 + 最后的帧。
        Assert.Equal(2, settle.GetProperty("nImg").GetInt32());
        var batch = Assert.Single(run.Sink.Batches);
        Assert.True(batch.Shots[1].Milliseconds >= 800);
    }

    [Fact]
    public async Task LongWaitsKeepAtMostTwelveScreenshots()
    {
        // 设定 2000 ms、画面一直在动、抓帧很快：轮询十几张，截图只留决策帧 + 前 10 张轮询帧 + 最后的帧。
        var run = await RunAsync(
            settleMs: 2000,
            adaptive: true,
            clicks: 1,
            (_, sequence) => (byte)(sequence % 2 == 0 ? 100 : 160));

        var settle = Assert.Single(run.Settles);
        var polls = settle.GetProperty("polls").EnumerateArray().ToArray();
        Assert.True(polls.Length > 11, $"轮询 {polls.Length} 张");
        Assert.Equal("full", settle.GetProperty("end").GetString());
        Assert.Equal(12, settle.GetProperty("nImg").GetInt32());
        var batch = Assert.Single(run.Sink.Batches);
        Assert.Equal(12, batch.Shots.Count);
        Assert.Equal(Enumerable.Range(0, 12), batch.Shots.Select(shot => shot.Index));
        Assert.Equal(polls[9][0].GetInt64(), batch.Shots[10].Milliseconds);
        Assert.Equal(settle.GetProperty("fms").GetInt64(), batch.Shots[11].Milliseconds);
    }

    [Fact]
    public async Task OnlyThreeWaitsPerActionAndRunKeepScreenshots()
    {
        // 设定值 200 ms：最短等待也是 200 ms，没有轮询（stop = short），每次只有决策帧 + 最后的帧。
        var run = await RunAsync(
            settleMs: 200,
            adaptive: true,
            clicks: 5,
            (_, sequence) => (byte)(sequence % 2 == 0 ? PageA : PageB));

        Assert.True(run.Settles.Count >= 4, $"settle 记录 {run.Settles.Count} 条，action 记录 {run.Actions.Count} 条");
        Assert.Single(run.Actions.Select(action => action.GetProperty("action").GetString()).Distinct());
        Assert.All(run.Settles, settle => Assert.Equal("short", settle.GetProperty("stop").GetString()));
        var withImages = run.Settles.Where(settle => settle.GetProperty("img").ValueKind == JsonValueKind.String).ToArray();
        Assert.Equal(3, withImages.Length);
        Assert.Equal(3, run.Sink.Batches.Count);
        Assert.All(
            run.Settles.Skip(3),
            settle => Assert.Equal("quota", settle.GetProperty("imgSkip").GetString()));
    }

    [Fact]
    public async Task WithoutAScreenshotStoreTheRecordSaysOff()
    {
        var run = await RunAsync(
            settleMs: 300,
            adaptive: true,
            clicks: 1,
            (_, _) => PageA,
            withSink: false);

        var settle = Assert.Single(run.Settles);
        output.WriteLine(settle.GetRawText());
        Assert.Equal(JsonValueKind.Null, settle.GetProperty("img").ValueKind);
        Assert.Equal("off", settle.GetProperty("imgSkip").GetString());
        // 300 ms：最短等待 200 ms，最多轮询一张（之后剩下的时间不够；计时器晚醒时一张也来不及），画面没变，等满。
        Assert.Equal("deadline", settle.GetProperty("stop").GetString());
        Assert.Equal("full", settle.GetProperty("end").GetString());
        var polls = settle.GetProperty("polls").EnumerateArray().ToArray();
        Assert.True(polls.Length <= 1, $"轮询 {polls.Length} 张");
        Assert.All(polls, poll => Assert.True(poll[1].GetDouble() < 1));
        Assert.True(settle.GetProperty("fms").GetInt64() >= 300);
    }

    private sealed record RunResult(
        IReadOnlyList<JsonElement> Settles,
        IReadOnlyList<JsonElement> Actions,
        IReadOnlyList<JsonElement> Frames,
        RecordingFrameSink Sink);

    private static async Task<RunResult> RunAsync(
        int settleMs,
        bool adaptive,
        int clicks,
        Func<TimeSpan, long, byte> brightness,
        bool withSink = true)
    {
        var source = new TimelineCaptureSource();
        var input = new ClickSink();
        var logs = new RecordingLogSink();
        var sink = new RecordingFrameSink();
        var context = new TaskContext(
            $"settle-collect-{Guid.NewGuid():N}",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            source,
            input,
            logSink: logs,
            taskConfig: new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.StableModeKey] = true,
                [ChaosModeConfigSchema.StableSettleDelayKey] = settleMs,
                [ChaosModeConfigSchema.StableAdaptiveSettleKey] = adaptive
            },
            ocr: new AlternatingClickScreenOcr(),
            runId: "settle-run-1",
            collectFrames: withSink ? sink : null);
        source.Brightness = (now, sequence) =>
        {
            var clicked = context.LastInputCompletedAt;
            return clicked == DateTimeOffset.MinValue ? PageA : brightness(now - clicked, sequence);
        };
        var task = new ChaosModeTask(useFrameDispatchBus: true);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // 跑到发出 clicks 次点击（同一页点过后要隔几帧才会再点），再多跑一轮拿到最后一次点击后的等待。
        for (var round = 0; round < 80 && logs.ActionCount() < clicks; round++)
        {
            Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        }

        Assert.Equal(clicks, logs.ActionCount());
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        await cancellation.CancelAsync();
        if (Environment.GetEnvironmentVariable("KES_W6_DEBUG") is { Length: > 0 } debugPath)
        {
            lock (logs.All)
            {
                File.AppendAllLines(debugPath, logs.All);
            }
        }

        var records = logs.Collect().Select(Parse).ToArray();
        return new RunResult(
            records.Where(record => record.GetProperty("k").GetString() == "settle").ToArray(),
            records.Where(record => record.GetProperty("k").GetString() == "action").ToArray(),
            records.Where(record => record.GetProperty("k").GetString() == "frame").ToArray(),
            sink);
    }

    private static JsonElement Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static BgraFrame Uniform(byte value)
    {
        var pixels = new byte[1600 * 900 * 4];
        Array.Fill(pixels, value);
        return new BgraFrame(1600, 900, pixels);
    }

    /// <summary>每帧都是一页「点击屏幕…」提示，文字每帧不同（页面指纹不同，每帧都会点）；归一化动作都是「点击屏幕事件」。</summary>
    private sealed class AlternatingClickScreenOcr : IOcrProvider
    {
        private static readonly string[] Texts =
        [
            "点击屏幕可关闭", "点击屏幕继续", "点击屏幕返回", "点击屏幕跳过", "点击屏幕关闭", "点击屏幕以继续", "点击屏幕结束"
        ];

        private int _calls;

        public OcrFrameResult Recognize(BgraFrame frame)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            var text = Texts[index % Texts.Length];
            var y = index % 2 == 0 ? 430 : 600;
            return new OcrFrameResult(text, 0.99, [new OcrTextLine(text, 0.99, new OcrTextRegion(700, y, 200, 40))]);
        }
    }

    private sealed class RecordingFrameSink : IBranchCollectFrameSink
    {
        private readonly object _gate = new();
        private readonly List<BranchCollectFrameBatch> _batches = [];
        private readonly List<string> _stems = [];

        public bool IsAccepting => true;

        public IReadOnlyList<BranchCollectFrameBatch> Batches
        {
            get
            {
                lock (_gate)
                {
                    return _batches.ToArray();
                }
            }
        }

        public IReadOnlyList<string> Stems
        {
            get
            {
                lock (_gate)
                {
                    return _stems.ToArray();
                }
            }
        }

        public BranchCollectFrameEnqueueResult TryEnqueue(BranchCollectFrameBatch batch)
        {
            lock (_gate)
            {
                _batches.Add(batch);
                var stem = $"diagnostics/collect-frames/test/{batch.Sequence}";
                _stems.Add(stem);
                return new BranchCollectFrameEnqueueResult(BranchCollectFrameEnqueueStatus.Queued, stem);
            }
        }
    }

    private sealed class TimedLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class TimelineCaptureSource : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence;

        public Func<DateTimeOffset, long, byte> Brightness { get; set; } = (_, _) => PageA;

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
            var sequence = Interlocked.Increment(ref _sequence);
            return ValueTask.FromResult<FrameLease?>(new TimedLease(Uniform(Brightness(now, sequence)), sequence, now));
        }
    }

    private sealed class RecordingLogSink : ITaskLogSink
    {
        private readonly List<string> _collect = [];

        public List<string> All { get; } = [];

        public int ActionCount()
        {
            lock (_collect)
            {
                return _collect.Count(line => line.StartsWith("{\"k\":\"action\"", StringComparison.Ordinal));
            }
        }

        public IReadOnlyList<string> Collect()
        {
            lock (_collect)
            {
                return _collect.ToArray();
            }
        }

        public void Log(string sessionId, string message, string? tag = null)
        {
            lock (_collect)
            {
                All.Add($"[{tag}] {message}");
                if (tag == ChaosModeTask.CollectLogTag)
                {
                    _collect.Add(message);
                }
            }
        }
    }

    private sealed class ClickSink : IInputSink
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
