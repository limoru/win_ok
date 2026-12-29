using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automation.Core.Diagnostics;
using Automation.Core.Dispatching;
using Automation.Core.Vision;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

public sealed class BranchCollectRecorderTests(ITestOutputHelper output)
{
    private static readonly Regex TimestampPattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}[+-]\d{2}:\d{2}$",
        RegexOptions.CultureInvariant);

    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 14, 3, 5, 123, TimeSpan.FromHours(8));

    [Fact]
    public void RunRecordCarriesEveryFieldAndNullsForUnknownValues()
    {
        var recorder = new BranchCollectRecorder();
        var line = recorder.BuildRun(new BranchCollectRunInfo(
            BaseTime,
            "WIN-01",
            "WIN-01-1-20261228140305123",
            "1.2.3+abc",
            12,
            2,
            "threads=2 batch=0 detSide=960 ep=cpu",
            true,
            800,
            true,
            "简体中文",
            "不朽的假说"));

        Assert.StartsWith("{\"k\":\"run\",\"v\":2,", line, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal(
            ["k", "v", "t", "sid", "run", "ver", "cores", "ocrThreads", "ocrCfg", "stable", "settleMs", "adaptive", "lang", "season"],
            root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(BranchCollectFormat.FormatTimestamp(BaseTime), root.GetProperty("t").GetString());
        Assert.Matches(TimestampPattern, root.GetProperty("t").GetString()!);
        Assert.Equal("WIN-01", root.GetProperty("sid").GetString());
        Assert.Equal("WIN-01-1-20261228140305123", root.GetProperty("run").GetString());
        Assert.Equal("1.2.3+abc", root.GetProperty("ver").GetString());
        Assert.Equal(12, root.GetProperty("cores").GetInt32());
        Assert.Equal(2, root.GetProperty("ocrThreads").GetInt32());
        Assert.Equal("threads=2 batch=0 detSide=960 ep=cpu", root.GetProperty("ocrCfg").GetString());
        Assert.True(root.GetProperty("stable").GetBoolean());
        Assert.Equal(800, root.GetProperty("settleMs").GetInt32());
        Assert.True(root.GetProperty("adaptive").GetBoolean());
        Assert.Equal("简体中文", root.GetProperty("lang").GetString());
        Assert.Equal("不朽的假说", root.GetProperty("season").GetString());
        // 中文原样写出（UTF-8），不转成 \uXXXX。
        Assert.Contains("\"lang\":\"简体中文\"", line, StringComparison.Ordinal);

        var unknown = recorder.BuildRun(new BranchCollectRunInfo(
            BaseTime, "WIN-01", "run-2", null, 4, null, null, null, null, null, null, null));
        using var unknownDocument = JsonDocument.Parse(unknown);
        foreach (var name in new[] { "ver", "ocrThreads", "ocrCfg", "stable", "settleMs", "adaptive", "lang", "season" })
        {
            Assert.Equal(JsonValueKind.Null, unknownDocument.RootElement.GetProperty(name).ValueKind);
        }
    }

    [Fact]
    public void FrameRecordWritesEveryFieldInTheDocumentedFormat()
    {
        var recorder = new BranchCollectRecorder();
        var line = recorder.BuildFrame(Frame(
            7,
            BaseTime,
            [
                new OcrTextLine("确认", 0.98765, new OcrTextRegion(700, 450, 80, 25)),
                new OcrTextLine("跳过 \"x\"", 0.5, new OcrTextRegion(1485, 810, 60, 30))
            ]) with
        {
            Stable = true,
            Source = BranchCollectSource.ProbeCenter,
            Route = "shared-confirmation",
            Routes = ["shared-confirmation", "confirm"],
            Publish = "Published",
            Fingerprint = "fp-1",
            Change = 12.345,
            WaitMs = 801.5,
            OcrMs = 152.49,
            DetectMs = 60.6,
            RecognizeMs = 90.4,
            RouteMs = 75.5,
            PredicatesMs = 70.2,
            Boxes = 3,
            LineCount = 2
        });

        Assert.StartsWith(BranchCollectFormat.FrameRecordPrefix, line, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal(
            // 批次 W7：nLines 之后加了 cap（抓帧耗时细分，测试替身没有时为 null）。
            ["k", "v", "t", "sid", "run", "seq", "w", "h", "stable", "src", "route", "routes", "pub", "fp", "chg",
             "wait", "ocr", "det", "rec", "routeMs", "pred", "boxes", "nLines", "cap", "prev", "lines"],
            root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("frame", root.GetProperty("k").GetString());
        // 批次 W6：格式版本 2（加了 settle 记录，frame 字段不变）。
        Assert.Equal(2, root.GetProperty("v").GetInt32());
        Assert.Equal(BranchCollectFormat.FormatTimestamp(BaseTime), root.GetProperty("t").GetString());
        Assert.Equal("sid", root.GetProperty("sid").GetString());
        Assert.Equal("run", root.GetProperty("run").GetString());
        Assert.Equal(7, root.GetProperty("seq").GetInt64());
        Assert.Equal(1600, root.GetProperty("w").GetInt32());
        Assert.Equal(900, root.GetProperty("h").GetInt32());
        Assert.True(root.GetProperty("stable").GetBoolean());
        Assert.Equal("probe-center", root.GetProperty("src").GetString());
        Assert.Equal("shared-confirmation", root.GetProperty("route").GetString());
        Assert.Equal(["shared-confirmation", "confirm"], root.GetProperty("routes").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.Equal("Published", root.GetProperty("pub").GetString());
        Assert.Equal("fp-1", root.GetProperty("fp").GetString());
        Assert.Equal("12.3", root.GetProperty("chg").GetRawText());
        Assert.Equal("802", root.GetProperty("wait").GetRawText());
        Assert.Equal("152", root.GetProperty("ocr").GetRawText());
        Assert.Equal("61", root.GetProperty("det").GetRawText());
        Assert.Equal("90", root.GetProperty("rec").GetRawText());
        Assert.Equal("76", root.GetProperty("routeMs").GetRawText());
        Assert.Equal("70", root.GetProperty("pred").GetRawText());
        Assert.Equal(3, root.GetProperty("boxes").GetInt32());
        Assert.Equal(2, root.GetProperty("nLines").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("prev").ValueKind);

        var lines = root.GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(2, lines.Length);
        // [text, x, y, w, h, score]：0–1 相对坐标 4 位小数，score 3 位小数。
        Assert.Equal("[\"确认\",0.4375,0.5,0.05,0.0278,0.988]", lines[0].GetRawText());
        Assert.Equal("跳过 \"x\"", lines[1][0].GetString());
        Assert.Equal("[0.9281,0.9,0.0375,0.0333,0.5]", JsonSerializer.Serialize(lines[1].EnumerateArray().Skip(1).Select(item => item.GetDouble())));
    }

    [Fact]
    public void ReusedFrameWithoutOcrStatsWritesNullsAndNanChangeAsNull()
    {
        var recorder = new BranchCollectRecorder();
        var line = recorder.BuildFrame(Frame(1, BaseTime, []) with
        {
            Source = BranchCollectSource.Reuse,
            Route = null,
            Publish = "NoConsumer",
            Change = double.NaN
        });

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal("reuse", root.GetProperty("src").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("route").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("chg").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("det").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("rec").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("boxes").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nLines").ValueKind);
        Assert.Equal(0, root.GetProperty("lines").GetArrayLength());
    }

    [Fact]
    public void IdenticalLinesAreWrittenAsSameReferenceToThePreviousFrameOfTheRun()
    {
        var recorder = new BranchCollectRecorder();
        OcrTextLine[] page =
        [
            new("继续", 0.99, new OcrTextRegion(800, 820, 80, 30)),
            new("结算", 0.97, new OcrTextRegion(845, 45, 76, 30))
        ];

        var first = Parse(recorder.BuildFrame(Frame(10, BaseTime, page)));
        Assert.Equal(2, first.GetProperty("lines").GetArrayLength());
        Assert.False(first.TryGetProperty("same", out _));

        // 文字和框都相同（分数不同也算相同）：写 same 指向上一条 frame 的 seq，不写 lines。
        OcrTextLine[] sameText =
        [
            new("继续", 0.5, new OcrTextRegion(800, 820, 80, 30)),
            new("结算", 0.5, new OcrTextRegion(845, 45, 76, 30))
        ];
        var second = Parse(recorder.BuildFrame(Frame(11, BaseTime.AddSeconds(1), sameText)));
        Assert.Equal(10, second.GetProperty("same").GetInt64());
        Assert.False(second.TryGetProperty("lines", out _));

        // 连续相同：指向紧挨着的上一条（它自己也是 same）。
        var third = Parse(recorder.BuildFrame(Frame(12, BaseTime.AddSeconds(2), page)));
        Assert.Equal(11, third.GetProperty("same").GetInt64());

        // 框移动 1 像素就不是相同。
        OcrTextLine[] moved =
        [
            new("继续", 0.99, new OcrTextRegion(801, 820, 80, 30)),
            new("结算", 0.97, new OcrTextRegion(845, 45, 76, 30))
        ];
        var fourth = Parse(recorder.BuildFrame(Frame(13, BaseTime.AddSeconds(3), moved)));
        Assert.Equal(2, fourth.GetProperty("lines").GetArrayLength());

        // 文字不同也不是相同。
        OcrTextLine[] retext =
        [
            new("继續", 0.99, new OcrTextRegion(801, 820, 80, 30)),
            new("结算", 0.97, new OcrTextRegion(845, 45, 76, 30))
        ];
        var fifth = Parse(recorder.BuildFrame(Frame(14, BaseTime.AddSeconds(4), retext)));
        Assert.Equal(2, fifth.GetProperty("lines").GetArrayLength());

        // 另一次运行（run 不同）不和上一次运行的帧去重。
        var otherRun = Parse(recorder.BuildFrame(Frame(15, BaseTime.AddSeconds(5), retext) with { RunId = "run-2" }));
        Assert.Equal(2, otherRun.GetProperty("lines").GetArrayLength());

        // 尺寸不同（相对坐标不同）也不去重。
        var resized = Parse(recorder.BuildFrame(Frame(16, BaseTime.AddSeconds(6), retext) with { RunId = "run-2", Width = 1280, Height = 720 }));
        Assert.Equal(2, resized.GetProperty("lines").GetArrayLength());
    }

    [Fact]
    public void ActionRecordNormalizesTheDescriptionAndRoundsTheClickPoint()
    {
        var recorder = new BranchCollectRecorder();
        var raw = "选择命运「第二项」，第 3 次" + new string('长', 200);
        var line = recorder.BuildAction(new BranchCollectActionInfo(
            BaseTime,
            "sid",
            "run",
            42,
            "destiny-choice",
            "destiny-choice",
            raw,
            0.123456,
            0.98766,
            true));

        Assert.StartsWith("{\"k\":\"action\",\"v\":2,", line, StringComparison.Ordinal);
        var root = Parse(line);
        Assert.Equal(
            // 批次 W7：expectCenter 之后加了 in（输入耗时细分，拿不到时为 null）。
            ["k", "v", "t", "sid", "run", "seq", "route", "key", "action", "raw", "x", "y", "expectCenter", "in"],
            root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(BranchCollectFormat.FormatTimestamp(BaseTime), root.GetProperty("t").GetString());
        Assert.Equal(42, root.GetProperty("seq").GetInt64());
        Assert.Equal("destiny-choice", root.GetProperty("route").GetString());
        Assert.Equal("destiny-choice", root.GetProperty("key").GetString());
        Assert.Equal(FrameBranchTransitionTracker.NormalizeAction(raw), root.GetProperty("action").GetString());
        Assert.StartsWith("选择命运<value>，第 # 次", root.GetProperty("action").GetString(), StringComparison.Ordinal);
        Assert.Equal(raw[..120], root.GetProperty("raw").GetString());
        Assert.Equal("0.1235", root.GetProperty("x").GetRawText());
        Assert.Equal("0.9877", root.GetProperty("y").GetRawText());
        Assert.True(root.GetProperty("expectCenter").GetBoolean());

        var key = Parse(recorder.BuildAction(new BranchCollectActionInfo(
            BaseTime, "sid", "run", 43, null, null, "按键 Escape", null, null, false)));
        Assert.Equal(JsonValueKind.Null, key.GetProperty("route").ValueKind);
        Assert.Equal(JsonValueKind.Null, key.GetProperty("key").ValueKind);
        Assert.Equal(JsonValueKind.Null, key.GetProperty("x").ValueKind);
        Assert.Equal(JsonValueKind.Null, key.GetProperty("y").ValueKind);
        Assert.False(key.GetProperty("expectCenter").GetBoolean());
    }

    [Fact]
    public void NormalizedActionUsesTheBranchTrackerRules()
    {
        Assert.Equal(
            FrameBranchTransitionTracker.NormalizeAction("选择命运「第一项」"),
            FrameBranchTransitionTracker.NormalizeAction("选择命运「第二项」"));
        Assert.Equal("选择命运<value>", FrameBranchTransitionTracker.NormalizeAction("  选择命运「第一项」 "));
        Assert.Equal("点击第 # 张卡 <value>", FrameBranchTransitionTracker.NormalizeAction("点击第 12 张卡   “闪光”"));
        Assert.Equal(string.Empty, FrameBranchTransitionTracker.NormalizeAction(null));

        // 与分支预测聚合键（consumer|actionKey|动作）里的动作部分一致。
        var tracker = new FrameBranchTransitionTracker(minimumSamples: 1);
        var start = DateTimeOffset.Now;
        tracker.RecordAction(new FrameBranchAction("s", "r", 1, start, "destiny-choice", "destiny-choice", "fp", "k", "选择命运「第一项」", false));
        var sample = tracker.ObserveFrame(new FrameBranchFrame("s", "r", 2, start.AddMilliseconds(10), "event", "event", "fp2", false));
        Assert.NotNull(sample);
        Assert.Equal("destiny-choice|k|" + FrameBranchTransitionTracker.NormalizeAction("选择命运「第三项」"), sample!.AggregationKey);
    }

    [Fact]
    public void PreviousActionIsTheLatestInputBeforeTheCaptureAndCountsDecisionFrames()
    {
        var recorder = new BranchCollectRecorder();
        Assert.Equal(JsonValueKind.Null, Parse(recorder.BuildFrame(Frame(1, BaseTime, []))).GetProperty("prev").ValueKind);

        recorder.BuildAction(Action(1, BaseTime.AddMilliseconds(100), "skip", "skip", "检测到跳过按钮"));

        // 帧 2 在动作之前开始截图（异步总线下可能晚于动作才被记录）：不算这次动作之后的帧。
        Assert.Equal(JsonValueKind.Null, Parse(recorder.BuildFrame(Frame(2, BaseTime.AddMilliseconds(50), []))).GetProperty("prev").ValueKind);

        var third = Parse(recorder.BuildFrame(Frame(3, BaseTime.AddMilliseconds(950), [])));
        var prev = third.GetProperty("prev");
        Assert.Equal(
            ["route", "key", "action", "seq", "ms", "n"],
            prev.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("skip", prev.GetProperty("route").GetString());
        Assert.Equal("skip", prev.GetProperty("key").GetString());
        Assert.Equal("检测到跳过按钮", prev.GetProperty("action").GetString());
        Assert.Equal(1, prev.GetProperty("seq").GetInt64());
        Assert.Equal(850, prev.GetProperty("ms").GetInt64());
        Assert.Equal(1, prev.GetProperty("n").GetInt32());

        Assert.Equal(2, Parse(recorder.BuildFrame(Frame(4, BaseTime.AddMilliseconds(1950), []))).GetProperty("prev").GetProperty("n").GetInt32());
        Assert.Equal(3, Parse(recorder.BuildFrame(Frame(5, BaseTime.AddMilliseconds(2950), []))).GetProperty("prev").GetProperty("n").GetInt32());

        // 新动作：从 1 重新数。
        recorder.BuildAction(Action(5, BaseTime.AddMilliseconds(3000), "shared-confirmation", "shared-confirmation", "点击确认 (0.47, 0.51)"));
        var sixth = Parse(recorder.BuildFrame(Frame(6, BaseTime.AddMilliseconds(3800), []))).GetProperty("prev");
        Assert.Equal("shared-confirmation", sixth.GetProperty("route").GetString());
        Assert.Equal("点击确认 (#.#, #.#)", sixth.GetProperty("action").GetString());
        Assert.Equal(5, sixth.GetProperty("seq").GetInt64());
        Assert.Equal(800, sixth.GetProperty("ms").GetInt64());
        Assert.Equal(1, sixth.GetProperty("n").GetInt32());

        // 另一次运行：没有动作 → null。
        Assert.Equal(
            JsonValueKind.Null,
            Parse(recorder.BuildFrame(Frame(1, BaseTime.AddSeconds(10), []) with { RunId = "run-2" })).GetProperty("prev").ValueKind);
    }

    [Fact]
    public void ParsesOcrThreadsFromTheRuntimeConfiguration()
    {
        Assert.Equal(2, BranchCollectFormat.ParseOcrThreads("threads=2 batch=0 detSide=960 ep=cpu"));
        Assert.Equal(12, BranchCollectFormat.ParseOcrThreads("ep=cpu threads=12"));
        Assert.Null(BranchCollectFormat.ParseOcrThreads("batch=0"));
        Assert.Null(BranchCollectFormat.ParseOcrThreads(null));
    }

    [Fact]
    public void TimestampIsLocalIsoWithOffsetAndMilliseconds()
    {
        var utc = new DateTimeOffset(2026, 12, 28, 6, 3, 5, 7, TimeSpan.Zero);
        var text = BranchCollectFormat.FormatTimestamp(utc);
        Assert.Matches(TimestampPattern, text);
        Assert.Equal(utc, DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(utc), DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture).Offset);
    }

    /// <summary>
    /// 体积与耗时粗测：40 行 OCR（每行 2–12 个汉字，接近事件 / 商店页）的 frame 记录，
    /// 每帧平均字节数 ≤ 3 KB，构建 + 序列化平均 &lt; 1 ms。
    /// </summary>
    [Fact]
    public void FrameRecordsStaySmallAndCheapToSerialize()
    {
        var random = new Random(20261228);
        var recorder = new BranchCollectRecorder();
        const string Glyphs = "确认跳过继续获得奖励选择命运事件商店休息装备卡牌移除闪光战员信用点刷新购买取消关闭领取";
        var pages = Enumerable.Range(0, 16)
            .Select(_ => Enumerable.Range(0, 40)
                .Select(_ => new OcrTextLine(
                    new string(Enumerable.Range(0, random.Next(2, 13)).Select(_ => Glyphs[random.Next(Glyphs.Length)]).ToArray()),
                    0.8 + random.NextDouble() * 0.2,
                    new OcrTextRegion(random.Next(0, 1500), random.Next(0, 860), random.Next(30, 400), random.Next(18, 40))))
                .ToArray())
            .ToArray();
        recorder.BuildAction(Action(0, BaseTime, "event-task", "event-task-3", "选择事件选项「获得资源」"));

        const int Frames = 2000;
        long bytes = 0;
        var watch = Stopwatch.StartNew();
        for (var index = 0; index < Frames; index++)
        {
            // 每一帧都换一页，避免 same 去重把体积测小了。
            var line = recorder.BuildFrame(Frame(index + 1, BaseTime.AddMilliseconds(index * 900 + 100), pages[index % pages.Length]) with
            {
                Route = "event-task",
                Routes = ["event-task", "confirm"],
                Publish = "Published",
                // PageFingerprint 是 SHA-256 的 64 位十六进制。
                Fingerprint = new string('a', 64),
                Change = 42.4,
                WaitMs = 812,
                OcrMs = 640,
                DetectMs = 180,
                RecognizeMs = 455,
                RouteMs = 76,
                PredicatesMs = 70,
                Boxes = 40,
                LineCount = 40
            });
            bytes += Encoding.UTF8.GetByteCount(line) + 2;
        }

        watch.Stop();
        var averageBytes = bytes / (double)Frames;
        var averageMs = watch.Elapsed.TotalMilliseconds / Frames;
        var measurement = $"synthetic: {Frames} frame records, average {averageBytes:0} bytes (40 lines), build+serialize {averageMs * 1000:0} us/frame";
        output.WriteLine(measurement);
        var measurementFile = Environment.GetEnvironmentVariable("KES_COLLECT_MEASURE_OUT");
        if (!string.IsNullOrWhiteSpace(measurementFile))
        {
            File.WriteAllText(measurementFile + ".synthetic.txt", measurement, new UTF8Encoding(false));
        }
        Assert.True(averageBytes <= 3072, $"average {averageBytes:0} bytes per frame record");
        Assert.True(averageMs < 1, $"average {averageMs:0.000} ms per frame record");
    }

    private static JsonElement Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static BranchCollectFrameInfo Frame(long sequence, DateTimeOffset capturedAt, IReadOnlyList<OcrTextLine> lines)
        => new()
        {
            SessionId = "sid",
            RunId = "run",
            Sequence = sequence,
            CapturedAt = capturedAt,
            Width = 1600,
            Height = 900,
            Lines = lines
        };

    private static BranchCollectActionInfo Action(long sequence, DateTimeOffset at, string route, string key, string raw)
        => new(at, "sid", "run", sequence, route, key, raw, 0.5, 0.5, false);
}
