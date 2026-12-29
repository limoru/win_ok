using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// 批次 W7：输入与抓帧的耗时细分（只计时）。TaskContext 记每次输入、采集记录的 <c>in</c> / <c>cap</c> / 轮询第 6 项、
/// analysis 日志的 <c>[click] sent</c> / <c>[input] sent</c> 行；输入通道带不带细分，点击的顺序、位置和 OCR 调用都一样。
/// </summary>
public sealed class InputCaptureTimingTests
{
    private static readonly WindowResolveStats Resolve = new(801.34, false, 143, 21, 3.21, 1, 797.04, 797.91, true);

    private static readonly FrameCaptureStats Capture = new(
        "PrintWindow",
        FrameCaptureWakes.Idle,
        598.66,
        600,
        801.24,
        Resolve,
        38.46,
        9.14,
        null,
        849.04);

    // ───────────────────────────── TaskContext ─────────────────────────────

    [Fact]
    public async Task TaskContextTimesEveryInputKindInOrderWithTheSinkBreakdown()
    {
        var sink = new TimedInputSink();
        var context = NewContext(sink);
        Assert.Null(context.LastInput);

        await context.ClickRelativeAsync(new RelativePoint(0.5, 0.5));
        AssertLast(context, sink, 1, InputCallKinds.Click);
        await context.SwipeRelativeAsync(new RelativePoint(0.2, 0.2), new RelativePoint(0.2, 0.6), TimeSpan.Zero);
        AssertLast(context, sink, 2, InputCallKinds.Swipe);
        await context.ScrollRelativeAsync(new RelativePoint(0.3, 0.7), -9);
        AssertLast(context, sink, 3, InputCallKinds.Scroll);
        await context.KeyAsync(InputKey.Escape);
        AssertLast(context, sink, 4, InputCallKinds.Key);
        await context.TextAsync("ab");
        AssertLast(context, sink, 5, InputCallKinds.Text);

        // 发出的顺序和参数与没有计时时一样。
        Assert.Equal(["click 0.500,0.500", "swipe 0.200,0.200", "scroll 0.300,0.700 -9", "key Escape", "text ab"], sink.Calls);
        Assert.True(context.LastInputCompletedAt > DateTimeOffset.MinValue);
    }

    [Fact]
    public async Task TaskContextKeepsOnlySinkStatsThatBelongToTheCall()
    {
        // 不提供细分的通道（测试替身）：只有 TaskContext 自己测的两段。
        var plain = NewContext(new PlainInputSink());
        await plain.ClickRelativeAsync(new RelativePoint(0.1, 0.1));
        var timing = Assert.IsType<InputTiming>(plain.LastInput);
        Assert.Null(timing.Sink);
        Assert.Equal(InputCallKinds.Click, timing.Kind);
        Assert.True(timing.CallMs >= 0);
        Assert.True(timing.MarkMs >= 0);

        // 通道的 LastCall 没有前进（这次没记、或者别的调用方的）：不把它算到这次头上。
        var stale = new TimedInputSink { Frozen = true };
        var context = NewContext(stale);
        await context.KeyAsync(InputKey.Enter);
        Assert.Null(context.LastInput!.Sink);

        // 输入失败：不记，输入完成时间也不变。
        var throwing = NewContext(new ThrowingInputSink());
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await throwing.ClickRelativeAsync(new RelativePoint(0.1, 0.1)));
        Assert.Null(throwing.LastInput);
        Assert.Equal(DateTimeOffset.MinValue, throwing.LastInputCompletedAt);
    }

    // ───────────────────────────── 记录格式 ─────────────────────────────

    [Fact]
    public void ActionRecordWritesTheInputBreakdownAsTheLastField()
    {
        var recorder = new BranchCollectRecorder();
        var started = Stopwatch.GetTimestamp();
        var line = recorder.BuildAction(new BranchCollectActionInfo(
            DateTimeOffset.Now,
            "sid",
            "run",
            7,
            "skip",
            "skip",
            "检测到跳过按钮",
            0.5,
            0.5,
            false,
            new BranchCollectInputTiming
            {
                Kind = InputCallKinds.Click,
                LogMs = 0.06,
                CallMs = 801.74,
                MarkMs = 0.01,
                Sink = new InputCallStats(3, InputCallKinds.Click, InputCallMethods.Post, 0.04, 801.34, Resolve, 0.36, null, 801.71),
                SampleMs = 0.12,
                TotalMs = 802.05,
                CollectStartedTimestamp = started
            }));

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("v").GetInt32());
        Assert.Equal("in", root.EnumerateObject().Last().Name);
        var input = root.GetProperty("in");
        Assert.Equal(
            ["kind", "via", "log", "call", "gate", "res", "win", "post", "fg", "sink", "mark", "smp", "tot", "col"],
            input.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("click", input.GetProperty("kind").GetString());
        Assert.Equal("post", input.GetProperty("via").GetString());
        Assert.Equal("0.1", input.GetProperty("log").GetRawText());
        Assert.Equal("801.7", input.GetProperty("call").GetRawText());
        Assert.Equal("0", input.GetProperty("gate").GetRawText());
        Assert.Equal("801.3", input.GetProperty("res").GetRawText());
        Assert.Equal("0.4", input.GetProperty("post").GetRawText());
        Assert.Equal(JsonValueKind.Null, input.GetProperty("fg").ValueKind);
        Assert.Equal("801.7", input.GetProperty("sink").GetRawText());
        Assert.Equal("0", input.GetProperty("mark").GetRawText());
        Assert.Equal("0.1", input.GetProperty("smp").GetRawText());
        Assert.Equal("802.1", input.GetProperty("tot").GetRawText());
        Assert.InRange(input.GetProperty("col").GetDouble(), 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds + 0.1);
        AssertResolve(input.GetProperty("win"));

        // 拿不到细分：in 为 null；只有 TaskContext 那两段时通道各段为 null。
        var none = Parse(recorder.BuildAction(new BranchCollectActionInfo(
            DateTimeOffset.Now, "sid", "run", 8, null, null, "按键 Escape", null, null, false)));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("in").ValueKind);
        var bare = Parse(recorder.BuildAction(new BranchCollectActionInfo(
            DateTimeOffset.Now, "sid", "run", 9, null, null, "按键 Escape", null, null, false,
            new BranchCollectInputTiming { Kind = InputCallKinds.Key, CallMs = 1.24, MarkMs = 0, TotalMs = 1.24 }))).GetProperty("in");
        Assert.Equal("key", bare.GetProperty("kind").GetString());
        Assert.Equal("1.2", bare.GetProperty("call").GetRawText());
        foreach (var name in new[] { "via", "log", "gate", "res", "win", "post", "fg", "sink", "smp", "col" })
        {
            Assert.Equal(JsonValueKind.Null, bare.GetProperty(name).ValueKind);
        }
    }

    [Fact]
    public void FrameRecordAndSettlePollWriteTheCaptureBreakdown()
    {
        var recorder = new BranchCollectRecorder();
        var at = DateTimeOffset.Now;
        var frame = Parse(recorder.BuildFrame(new BranchCollectFrameInfo
        {
            SessionId = "sid",
            RunId = "run",
            Sequence = 5,
            CapturedAt = at,
            Width = 1600,
            Height = 900,
            Capture = Capture with { FallbackMs = 12.34 }
        }));
        var cap = frame.GetProperty("cap");
        Assert.Equal(
            ["be", "wake", "wait", "plan", "res", "win", "grab", "cvt", "fb", "tot"],
            cap.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("PrintWindow", cap.GetProperty("be").GetString());
        Assert.Equal("idle", cap.GetProperty("wake").GetString());
        Assert.Equal("598.7", cap.GetProperty("wait").GetRawText());
        Assert.Equal(600, cap.GetProperty("plan").GetInt32());
        Assert.Equal("801.2", cap.GetProperty("res").GetRawText());
        Assert.Equal("38.5", cap.GetProperty("grab").GetRawText());
        Assert.Equal("9.1", cap.GetProperty("cvt").GetRawText());
        Assert.Equal("12.3", cap.GetProperty("fb").GetRawText());
        Assert.Equal("849", cap.GetProperty("tot").GetRawText());
        AssertResolve(cap.GetProperty("win"));

        var settle = Parse(recorder.BuildSettle(new BranchCollectSettleInfo
        {
            SessionId = "sid",
            RunId = "run",
            InputAt = at,
            Polls =
            [
                new BranchCollectSettlePoll(205, 2.3, double.NaN, 850, 36.1, Capture),
                new BranchCollectSettlePoll(305, 2.3, 0.1, 90, 0)
            ]
        }));
        var polls = settle.GetProperty("polls").EnumerateArray().ToArray();
        Assert.Equal(6, polls[0].GetArrayLength());
        Assert.Equal("801.2", polls[0][5].GetProperty("res").GetRawText());
        Assert.Equal(JsonValueKind.Null, polls[0][5].GetProperty("fb").ValueKind);
        Assert.Equal(JsonValueKind.Null, polls[1][5].ValueKind);
    }

    [Fact]
    public void LogLineFormatsUseOneDecimalAndInvariantCulture()
    {
        var input = new InputTiming(
            4,
            InputCallKinds.Click,
            801.74,
            0.01,
            new InputCallStats(3, InputCallKinds.Click, InputCallMethods.Foreground, 0.04, 801.34, Resolve, 2.06, 31.47, 834.9));
        Assert.Equal(
            " call=801.7 via=foreground gate=0.0 res=801.3(win=143 q=21 name=3.2 pq=1 path=797.0 hit=797.9) post=2.1 fg=31.5 mark=0.0",
            InputTimingFormat.FormatInput(input));
        Assert.Equal(" call=1.2 via=- mark=0.0", InputTimingFormat.FormatInput(input with { CallMs = 1.24, Sink = null }));
        Assert.Equal(string.Empty, InputTimingFormat.FormatInput(null));
        Assert.Equal("(fixed)", InputTimingFormat.FormatResolve(Resolve with { FixedHandle = true }));
        Assert.Equal(
            "(win=12 q=0 name=0.0 pq=0 path=0.0 hit=0.0 not-found)",
            InputTimingFormat.FormatResolve(new WindowResolveStats(0.3, false, 12, 0, 0, 0, 0, 0, false)));
        Assert.Equal(
            "be=PrintWindow wake=idle wait=598.7/600 res=801.2(win=143 q=21 name=3.2 pq=1 path=797.0 hit=797.9) grab=38.5 cvt=9.1 tot=849.0",
            InputTimingFormat.FormatCapture(Capture));
        Assert.Contains(" fb=12.3 grab=", InputTimingFormat.FormatCapture(Capture with { FallbackMs = 12.34 }), StringComparison.Ordinal);
        Assert.Equal("-", InputTimingFormat.Tenths(double.NaN));
    }

    // ───────────────────────────── 任务：点击 ─────────────────────────────

    [Fact]
    public async Task ClicksAreUnchangedAndCarryTheBreakdownWhenTheSourcesProvideIt()
    {
        var plain = await RunClickScenarioAsync(diagnostics: false);
        var timed = await RunClickScenarioAsync(diagnostics: true);

        // 行为不变：同样的 OCR 调用、同样的点击（顺序、位置）、同样多的 action 记录。
        Assert.Equal(plain.OcrCalls, timed.OcrCalls);
        Assert.Equal(plain.Clicks, timed.Clicks);
        Assert.Equal(2, timed.Clicks.Count);
        Assert.Equal(plain.Actions.Count, timed.Actions.Count);
        Assert.Equal(
            plain.Frames.Select(frame => frame.GetProperty("seq").GetInt64()),
            timed.Frames.Select(frame => frame.GetProperty("seq").GetInt64()));

        // [click] sent 行：原来的 input=NNNms 不变，后面接细分。
        var timedSent = timed.Analysis.Where(line => line.StartsWith("[click] sent ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, timedSent.Length);
        Assert.All(timedSent, line => Assert.Matches(
            new Regex(@"^\[click\] sent msg="".+"" input=\d+ms log=\d+\.\d call=\d+\.\d via=post gate=0\.0 res=801\.3\(win=143 q=21 name=3\.2 pq=1 path=797\.0 hit=797\.9\) post=0\.4 mark=\d+\.\d smp=\d+\.\d col=\d+\.\d$"),
            line));
        var plainSent = plain.Analysis.Where(line => line.StartsWith("[click] sent ", StringComparison.Ordinal)).ToArray();
        Assert.All(plainSent, line => Assert.Matches(
            new Regex(@"^\[click\] sent msg="".+"" input=\d+ms log=\d+\.\d call=\d+\.\d via=- mark=\d+\.\d smp=\d+\.\d col=\d+\.\d$"),
            line));

        // action 记录的 in。
        Assert.All(timed.Actions, action =>
        {
            var input = action.GetProperty("in");
            Assert.Equal("click", input.GetProperty("kind").GetString());
            Assert.Equal("post", input.GetProperty("via").GetString());
            Assert.Equal(801.3, input.GetProperty("res").GetDouble());
            Assert.Equal(143, input.GetProperty("win").GetProperty("n").GetInt32());
            Assert.Equal(JsonValueKind.Number, input.GetProperty("log").ValueKind);
            Assert.Equal(JsonValueKind.Number, input.GetProperty("smp").ValueKind);
            Assert.Equal(JsonValueKind.Number, input.GetProperty("tot").ValueKind);
            Assert.Equal(JsonValueKind.Number, input.GetProperty("col").ValueKind);
        });
        Assert.All(plain.Actions, action =>
        {
            var input = action.GetProperty("in");
            Assert.Equal(JsonValueKind.Number, input.GetProperty("call").ValueKind);
            Assert.Equal(JsonValueKind.Null, input.GetProperty("via").ValueKind);
            Assert.Equal(JsonValueKind.Null, input.GetProperty("res").ValueKind);
        });

        // frame 记录的 cap：带细分的帧源才有。
        Assert.All(timed.Frames, frame => Assert.Equal(801.2, frame.GetProperty("cap").GetProperty("res").GetDouble()));
        Assert.All(plain.Frames, frame => Assert.Equal(JsonValueKind.Null, frame.GetProperty("cap").ValueKind));
    }

    // ───────────────────────────── 任务：滚动 ─────────────────────────────

    [Fact]
    public async Task ScrollWritesAnInputSentLineWithTheBreakdown()
    {
        var frame = new BgraFrame(1600, 900, new byte[1600 * 900 * 4]);
        // 卡组不止一页（滚动条白色滑块），列表里的卡在第一页找不到 → 先滚动。
        PaintRect(frame, 1562, 180, 18, 200, 255);
        var matcher = new StaticFeatureMatcher(new Dictionary<string, IReadOnlyList<FeatureBox>>
        {
            ["attack_in_deck"] =
            [
                new FeatureBox("attack_in_deck", 560, 280, 80, 40, 0.99),
                new FeatureBox("attack_in_deck", 850, 350, 80, 40, 0.98)
            ]
        });
        var ocr = new OcrFrameResult(
            "请选择1张移除卡牌 剑雨",
            0.99,
            [
                new OcrTextLine("请选择1张移除卡牌", 0.99, new OcrTextRegion(260, 25, 180, 25)),
                new OcrTextLine("剑雨", 0.99, new OcrTextRegion(610, 258, 100, 25)),
                new OcrTextLine("基础攻击", 0.99, new OcrTextRegion(620, 282, 100, 25)),
                new OcrTextLine("测试描述", 0.99, new OcrTextRegion(590, 390, 100, 25))
            ]);
        var sink = new TimedInputSink();
        var logs = new RecordingLogSink();
        var context = new TaskContext(
            "timing-scroll",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new OnDemandFrameSource(frame, null),
            sink,
            logSink: logs,
            taskConfig: new Dictionary<string, object>
            {
                ["移除卡牌列表"] = new[] { "水之伞" },
                ["优先移除基础牌"] = true
            },
            ocr: new FixedOcrProvider(ocr),
            featureMatcher: matcher);

        Assert.True(await new ChaosModeTask().RunOnceAsync(context, CancellationToken.None));

        var scroll = Assert.Single(sink.Calls);
        Assert.StartsWith("scroll 0.25", scroll, StringComparison.Ordinal);
        Assert.EndsWith(" -9", scroll, StringComparison.Ordinal);
        var line = Assert.Single(logs.Analysis(), item => item.StartsWith("[input] sent ", StringComparison.Ordinal));
        Assert.Matches(
            new Regex(@"^\[input\] sent kind=scroll msg="".+"" input=\d+ms call=\d+\.\d via=post gate=0\.0 res=801\.3\(win=143 q=21 name=3\.2 pq=1 path=797\.0 hit=797\.9\) post=0\.4 mark=\d+\.\d$"),
            line);
        Assert.DoesNotContain(logs.Analysis(), item => item.StartsWith("[click] sent ", StringComparison.Ordinal));
    }

    // ───────────────────────────── 辅助 ─────────────────────────────

    private sealed record ScenarioResult(
        IReadOnlyList<(int Width, int Height)> OcrCalls,
        IReadOnlyList<string> Clicks,
        IReadOnlyList<JsonElement> Actions,
        IReadOnlyList<JsonElement> Frames,
        IReadOnlyList<string> Analysis);

    /// <summary>同 BranchCollectTaskTests：点「跳过」→ 中心确认弹窗 → 点「确认」→ 空页面。</summary>
    private static async Task<ScenarioResult> RunClickScenarioAsync(bool diagnostics)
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

            return regionCalls++ == 0 ? ConfirmationResult(700, 300) : EmptyResult();
        });
        IClickRecorder input = diagnostics ? new TimedInputSink() : new PlainInputSink();
        var logs = new RecordingLogSink();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var context = new TaskContext(
            "timing-session",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new OnDemandFrameSource(frame, diagnostics ? Capture : null),
            (IInputSink)input,
            logSink: logs,
            ocr: ocr,
            runId: "timing-run-1");
        var task = new ChaosModeTask(useFrameDispatchBus: true);

        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForCallsAsync(1);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await input.WaitForCallsAsync(2);
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        Assert.True(await task.RunOnceAsync(context, cancellation.Token));
        await cancellation.CancelAsync();

        var records = logs.Collect().Select(Parse).ToArray();
        return new ScenarioResult(
            ocrCalls.ToArray(),
            input.Calls,
            records.Where(record => record.GetProperty("k").GetString() == "action").ToArray(),
            records.Where(record => record.GetProperty("k").GetString() == "frame").ToArray(),
            logs.Analysis());
    }

    private static void AssertLast(TaskContext context, TimedInputSink sink, long sequence, string kind)
    {
        var last = Assert.IsType<InputTiming>(context.LastInput);
        Assert.Equal(sequence, last.Sequence);
        Assert.Equal(kind, last.Kind);
        Assert.Same(sink.LastCall, last.Sink);
        Assert.Equal(kind, last.Sink!.Kind);
        Assert.True(last.CallMs >= 0);
        Assert.True(last.MarkMs >= 0);
    }

    private static void AssertResolve(JsonElement win)
    {
        Assert.Equal(
            ["n", "q", "name", "pq", "path", "hit", "found", "fixed", "cached"],
            win.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.False(win.GetProperty("cached").GetBoolean());
        Assert.Equal(143, win.GetProperty("n").GetInt32());
        Assert.Equal(21, win.GetProperty("q").GetInt32());
        Assert.Equal("3.2", win.GetProperty("name").GetRawText());
        Assert.Equal(1, win.GetProperty("pq").GetInt32());
        Assert.Equal("797", win.GetProperty("path").GetRawText());
        Assert.Equal("797.9", win.GetProperty("hit").GetRawText());
        Assert.True(win.GetProperty("found").GetBoolean());
        Assert.False(win.GetProperty("fixed").GetBoolean());
    }

    private static TaskContext NewContext(IInputSink input)
        => new(
            "timing",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new OnDemandFrameSource(new BgraFrame(16, 9, new byte[16 * 9 * 4]), null),
            input);

    private static JsonElement Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static OcrFrameResult SkipResult()
        => new("跳过", 0.99, [new OcrTextLine("跳过", 0.99, new OcrTextRegion(1485, 810, 60, 30))]);

    private static OcrFrameResult ConfirmationResult(int x, int y)
        => new(
            "确认 取消",
            0.99,
            [
                new OcrTextLine("确认", 0.99, new OcrTextRegion(x, y, 80, 25)),
                new OcrTextLine("取消", 0.99, new OcrTextRegion(x + 200, y, 80, 25))
            ]);

    private static OcrFrameResult EmptyResult() => new(string.Empty, 0, []);

    private static void PaintRect(BgraFrame frame, int x, int y, int width, int height, byte value)
    {
        for (var row = y; row < y + height && row < frame.Height; row++)
        {
            var offset = (row * frame.Stride) + (x * 4);
            for (var column = x; column < x + width && column < frame.Width; column++)
            {
                frame.Pixels[offset] = value;
                frame.Pixels[offset + 1] = value;
                frame.Pixels[offset + 2] = value;
                frame.Pixels[offset + 3] = 255;
                offset += 4;
            }
        }
    }

    /// <summary>每次取帧时才"截图"，帧序号递增；<paramref name="capture"/> 不为 null 时帧带抓帧细分。</summary>
    private sealed class OnDemandFrameSource(BgraFrame frame, FrameCaptureStats? capture) : IFrameSource
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
        {
            var sequence = Interlocked.Increment(ref _sequence);
            FrameLease lease = capture is null
                ? new PlainLease(frame, sequence, DateTimeOffset.Now)
                : new CapturedLease(frame, sequence, DateTimeOffset.Now, capture);
            return ValueTask.FromResult(lease);
        }

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => GetLatestAsync(cancellationToken);
    }

    private sealed class PlainLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class CapturedLease(BgraFrame frame, long sequence, DateTimeOffset capturedAt, FrameCaptureStats stats)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease, IFrameCaptureDiagnostics
    {
        public BgraFrame Frame { get; } = frame;

        public FrameCaptureStats? CaptureStats { get; } = stats;

        public override void Dispose()
        {
        }
    }

    private sealed class RecordingOcrProvider(Func<BgraFrame, OcrFrameResult> recognize) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => recognize(frame);
    }

    private sealed class FixedOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class StaticFeatureMatcher(IReadOnlyDictionary<string, IReadOnlyList<FeatureBox>> boxes) : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => boxes.TryGetValue(featureName, out var matches) ? matches : [];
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

        public IReadOnlyList<string> Collect() => Tagged(ChaosModeTask.CollectLogTag);

        public IReadOnlyList<string> Analysis() => Tagged("analysis");

        private IReadOnlyList<string> Tagged(string tag)
        {
            lock (_gate)
            {
                return _entries.Where(entry => entry.Tag == tag).Select(entry => entry.Message).ToArray();
            }
        }
    }

    private interface IClickRecorder
    {
        IReadOnlyList<string> Calls { get; }

        Task WaitForCallsAsync(int count);
    }

    /// <summary>记下每次输入（种类 + 参数，三位小数）。</summary>
    private abstract class CallRecordingSink : IInputSink, IClickRecorder
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];
        private readonly SemaphoreSlim _signal = new(0);

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_gate)
                {
                    return _calls.ToArray();
                }
            }
        }

        public async Task WaitForCallsAsync(int count)
        {
            var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(15);
            while (Calls.Count < count)
            {
                if (DateTimeOffset.Now > deadline)
                {
                    throw new TimeoutException($"等待第 {count} 次输入超时，实际只有 {Calls.Count} 次。");
                }

                await _signal.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
            => Add(InputCallKinds.Click, FormattableString.Invariant($"click {point.X:0.000},{point.Y:0.000}"));

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => Add(InputCallKinds.Swipe, FormattableString.Invariant($"swipe {from.X:0.000},{from.Y:0.000}"));

        public ValueTask ScrollAsync(RelativePoint point, int wheelNotches, CancellationToken cancellationToken = default)
            => Add(InputCallKinds.Scroll, FormattableString.Invariant($"scroll {point.X:0.000},{point.Y:0.000} {wheelNotches}"));

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => Add(InputCallKinds.Key, $"key {key}");

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => Add(InputCallKinds.Text, $"text {text}");

        protected virtual void Sent(string kind)
        {
        }

        private ValueTask Add(string kind, string call)
        {
            lock (_gate)
            {
                _calls.Add(call);
            }

            Sent(kind);
            _signal.Release();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlainInputSink : CallRecordingSink
    {
    }

    /// <summary>像 Windows 输入通道那样提供细分：每次输入一份固定的数（找窗口 801.3 ms、PostMessage 0.4 ms）。</summary>
    private sealed class TimedInputSink : CallRecordingSink, IInputDiagnosticsProvider
    {
        private long _sequence;

        /// <summary>为 true 时 LastCall 不再前进（模拟这次没有记下细分）。</summary>
        public bool Frozen { get; init; }

        public InputCallStats? LastCall { get; private set; }

        protected override void Sent(string kind)
        {
            if (Frozen)
            {
                LastCall ??= new InputCallStats(0, kind, InputCallMethods.Post, 0, 0, null, 0, null, 0);
                return;
            }

            LastCall = new InputCallStats(++_sequence, kind, InputCallMethods.Post, 0.04, 801.34, Resolve, 0.36, null, 801.74);
        }
    }

    private sealed class ThrowingInputSink : IInputSink
    {
        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The target window is no longer available.");

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();
    }
}
