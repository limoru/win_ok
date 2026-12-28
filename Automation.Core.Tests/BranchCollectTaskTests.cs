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
/// 卡厄思模式在帧总线上发出的分支预测采集记录（tag collect）：run / frame / action 各自的时机、
/// src、prev.n，以及同一次点击只记一条。采集不改变 OCR 调用和点击。
/// </summary>
public sealed class BranchCollectTaskTests
{
    [Fact]
    public async Task FrameBusEmitsRunFrameAndActionRecordsWithoutChangingClicks()
    {
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        var fullFrameResults = new Queue<OcrFrameResult>([SkipResult(), EmptyResult(), EmptyResult()]);
        var regionCalls = 0;
        var ocrCalls = new List<(int Width, int Height)>();
        var ocr = new RecordingOcrProvider(call =>
        {
            ocrCalls.Add((call.Width, call.Height));
            if (call.Width == 1600 && call.Height == 900)
            {
                return fullFrameResults.Count > 0 ? fullFrameResults.Dequeue() : EmptyResult();
            }

            // 中心确认探测：第一次命中确认弹窗，之后弹窗已关闭。
            return regionCalls++ == 0 ? ConfirmationResult(700, 300) : EmptyResult();
        });
        var input = new RecordingInputSink();
        var logs = new RecordingLogSink();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "collect-session",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new OnDemandFrameSource(frame),
            input,
            logSink: logs,
            ocr: ocr,
            runId: "collect-run-1");
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(2);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        // 与没有采集时相同的 OCR 调用：整屏、中心探测、中心探测（未命中）+ 整屏回退、整屏。
        Assert.Equal([(1600, 900), (1550, 637), (1550, 637), (1600, 900), (1600, 900)], ocrCalls);
        Assert.Equal(2, input.Clicks.Count);

        var records = logs.Snapshot()
            .Where(entry => entry.Tag == ChaosModeTask.CollectLogTag)
            .Select(entry => Parse(entry.Message))
            .ToArray();
        var run = Assert.Single(records, record => record.GetProperty("k").GetString() == "run");
        Assert.Equal("collect-session", run.GetProperty("sid").GetString());
        Assert.Equal("collect-run-1", run.GetProperty("run").GetString());
        Assert.Equal(Environment.ProcessorCount, run.GetProperty("cores").GetInt32());
        // 测试替身不是真实 OCR 引擎：线程数和配置拿不到，写 null。
        Assert.Equal(JsonValueKind.Null, run.GetProperty("ocrThreads").ValueKind);
        Assert.Equal(JsonValueKind.Null, run.GetProperty("ocrCfg").ValueKind);
        Assert.False(run.GetProperty("stable").GetBoolean());
        Assert.Equal("简体中文", run.GetProperty("lang").GetString());

        // 每次点击正好一条 action（WriteClickSample 和 MarkInputDispatched 不重复记）。
        var actions = records.Where(record => record.GetProperty("k").GetString() == "action").ToArray();
        Assert.Equal(2, actions.Length);
        Assert.Equal(1, actions[0].GetProperty("seq").GetInt64());
        Assert.Equal(2, actions[1].GetProperty("seq").GetInt64());
        Assert.InRange(actions[0].GetProperty("x").GetDouble(), input.Clicks[0].X - 0.00006, input.Clicks[0].X + 0.00006);
        Assert.InRange(actions[0].GetProperty("y").GetDouble(), input.Clicks[0].Y - 0.00006, input.Clicks[0].Y + 0.00006);
        Assert.InRange(actions[1].GetProperty("x").GetDouble(), input.Clicks[1].X - 0.00006, input.Clicks[1].X + 0.00006);
        Assert.False(string.IsNullOrEmpty(actions[0].GetProperty("route").GetString()));
        Assert.False(string.IsNullOrEmpty(actions[0].GetProperty("raw").GetString()));

        var frames = records.Where(record => record.GetProperty("k").GetString() == "frame").ToArray();
        Assert.Equal([1L, 2L, 3L, 4L], frames.Select(record => record.GetProperty("seq").GetInt64()).ToArray());
        Assert.Equal(["full", "probe-center", "full", "full"], frames.Select(record => record.GetProperty("src").GetString()!).ToArray());
        Assert.All(frames, record =>
        {
            Assert.Equal(1600, record.GetProperty("w").GetInt32());
            Assert.Equal(900, record.GetProperty("h").GetInt32());
            Assert.False(record.GetProperty("stable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, record.GetProperty("det").ValueKind);
        });

        // 帧 1：本轮还没有动作；路由就是发出第一下点击的消费者。
        Assert.Equal(JsonValueKind.Null, frames[0].GetProperty("prev").ValueKind);
        Assert.Equal(actions[0].GetProperty("route").GetString(), frames[0].GetProperty("route").GetString());
        Assert.Equal("Published", frames[0].GetProperty("pub").GetString());
        Assert.Equal("跳过", frames[0].GetProperty("lines")[0][0].GetString());

        // 帧 2：动作后的第 1 个决策帧，中心探测的行已经换算成整帧坐标。
        var prev = frames[1].GetProperty("prev");
        Assert.Equal(actions[0].GetProperty("route").GetString(), prev.GetProperty("route").GetString());
        Assert.Equal(actions[0].GetProperty("action").GetString(), prev.GetProperty("action").GetString());
        Assert.Equal(1, prev.GetProperty("seq").GetInt64());
        Assert.Equal(1, prev.GetProperty("n").GetInt32());
        Assert.True(prev.GetProperty("ms").GetInt64() >= 0);
        Assert.Equal(actions[1].GetProperty("route").GetString(), frames[1].GetProperty("route").GetString());
        var probeLines = frames[1].GetProperty("lines");
        Assert.Equal(["确认", "取消"], probeLines.EnumerateArray().Select(line => line[0].GetString()!).ToArray());
        Assert.True(probeLines[0][1].GetDouble() > 700d / 1600d);

        // 帧 3、4：第二下点击之后的第 1、2 个决策帧；帧 4 的行和帧 3 一样（都为空），写 same。
        Assert.Equal(2, frames[2].GetProperty("prev").GetProperty("seq").GetInt64());
        Assert.Equal(1, frames[2].GetProperty("prev").GetProperty("n").GetInt32());
        Assert.Equal(2, frames[3].GetProperty("prev").GetProperty("n").GetInt32());
        Assert.Equal("NoConsumer", frames[3].GetProperty("pub").GetString());
        Assert.Equal(JsonValueKind.Null, frames[3].GetProperty("route").ValueKind);
        Assert.Equal(3, frames[3].GetProperty("same").GetInt64());

        // 采集记录不进 TaskContext 的最近日志（决策快照里的「最近日志」）。
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("[collect]", StringComparison.Ordinal));
        await cancellation.CancelAsync();
    }

    [Fact]
    public async Task CollectFailuresAreSwallowedAndReportedOnceWithoutChangingTheRun()
    {
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        var fullFrameResults = new Queue<OcrFrameResult>([SkipResult(), EmptyResult(), EmptyResult()]);
        var regionCalls = 0;
        var ocr = new RecordingOcrProvider(call =>
            call.Width == 1600 && call.Height == 900
                ? fullFrameResults.Count > 0 ? fullFrameResults.Dequeue() : EmptyResult()
                : regionCalls++ == 0 ? ConfirmationResult(700, 300) : EmptyResult());
        var input = new RecordingInputSink();
        var logs = new ThrowingCollectLogSink();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "collect-failure",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new OnDemandFrameSource(frame),
            input,
            logSink: logs,
            ocr: ocr);
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        // 每一条 collect 记录都写失败（run、frame、action 都抛异常）：帧循环照常，点击和没有采集时一样。
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(2);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));

        Assert.Equal(2, input.Clicks.Count);
        Assert.True(logs.CollectAttempts >= 6, $"collect attempts={logs.CollectAttempts}");
        // 限流：一次运行里只提示一次。
        var warning = Assert.Single(logs.Warnings, message => message.Contains("分支预测数据采集出错", StringComparison.Ordinal));
        Assert.Contains("InvalidOperationException", warning, StringComparison.Ordinal);
        await cancellation.CancelAsync();
    }

    [Fact]
    public async Task NoLogSinkMeansNoCollectWorkAndNoFailure()
    {
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        var input = new RecordingInputSink();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "collect-no-sink",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new OnDemandFrameSource(frame),
            input,
            ocr: new RecordingOcrProvider(_ => SkipResult()));
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForClickCountAsync(1);
        Assert.DoesNotContain(context.GetRecentLogs(), log => log.Contains("分支预测数据采集出错", StringComparison.Ordinal));
        await cancellation.CancelAsync();
    }

    private static JsonElement Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static OcrFrameResult SkipResult()
        => new(
            "跳过",
            0.99,
            [new OcrTextLine("跳过", 0.99, new OcrTextRegion(1485, 810, 60, 30))]);

    private static OcrFrameResult ConfirmationResult(int x, int y)
        => new(
            "确认 取消",
            0.99,
            [
                new OcrTextLine("确认", 0.99, new OcrTextRegion(x, y, 80, 25)),
                new OcrTextLine("取消", 0.99, new OcrTextRegion(x + 200, y, 80, 25))
            ]);

    private static OcrFrameResult EmptyResult() => new(string.Empty, 0, []);

    /// <summary>每次取帧时才"截图"：截图时间就是取帧时刻（在上一下点击之后），帧序号递增。</summary>
    private sealed class OnDemandFrameSource(BgraFrame frame) : IFrameSource
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(new TestBgraFrameLease(frame, Interlocked.Increment(ref _sequence), DateTimeOffset.Now));

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => GetLatestAsync(cancellationToken);
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt) : FrameLease(
        sequence,
        capturedAt,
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

    private sealed class RecordingOcrProvider(Func<BgraFrame, OcrFrameResult> recognize) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => recognize(frame);
    }

    private sealed class RecordingLogSink : ITaskLogSink
    {
        private readonly object _gate = new();
        private readonly List<(string Message, string? Tag)> _entries = [];

        public void Log(string sessionId, string message, string? tag = null)
        {
            lock (_gate)
            {
                _entries.Add((message, tag));
            }
        }

        public IReadOnlyList<(string Message, string? Tag)> Snapshot()
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>collect 记录一律抛异常，其他日志照常记录。</summary>
    private sealed class ThrowingCollectLogSink : ITaskLogSink
    {
        private readonly object _gate = new();
        private readonly List<string> _warnings = [];
        private int _collectAttempts;

        public int CollectAttempts => Volatile.Read(ref _collectAttempts);

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_gate)
                {
                    return _warnings.ToArray();
                }
            }
        }

        public void Log(string sessionId, string message, string? tag = null)
        {
            if (tag == ChaosModeTask.CollectLogTag)
            {
                Interlocked.Increment(ref _collectAttempts);
                throw new InvalidOperationException("collect sink is broken");
            }

            if (tag == "warning")
            {
                lock (_gate)
                {
                    _warnings.Add(message);
                }
            }
        }
    }

    private sealed class RecordingInputSink : IInputSink
    {
        private readonly object _gate = new();
        private readonly List<RelativePoint> _clicks = [];
        private readonly SemaphoreSlim _clickSignal = new(0);

        public IReadOnlyList<RelativePoint> Clicks
        {
            get
            {
                lock (_gate)
                {
                    return _clicks.ToArray();
                }
            }
        }

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _clicks.Add(point);
            }

            _clickSignal.Release();
            return ValueTask.CompletedTask;
        }

        public async Task WaitForClickCountAsync(int count)
        {
            var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(15);
            while (Clicks.Count < count)
            {
                if (DateTimeOffset.Now > deadline)
                {
                    throw new TimeoutException($"等待第 {count} 次点击超时，实际只有 {Clicks.Count} 次。");
                }

                await _clickSignal.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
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
}
