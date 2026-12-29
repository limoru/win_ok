using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Automation.Core.Configuration;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using OpenCvSharp;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W3：实机截图 issues/capture-20261228-234235.png（1600×900，「存储数据收集完成」页，三个存档
/// 32220 / 30420 / 68800 TB，右列 100/150pt、「最佳」）。真实 OCR + 真实模板匹配。
/// 设环境变量 KES_ARCHIVE_RECORD_OUT 时把生成的存档记录写到那个文件（报告里的样例就是这样来的）。
/// </summary>
[Trait("Category", TestCategories.Slow)]
public sealed class ChaosArchivePageScreenshotTests
{
    private static readonly string ScreenshotPath = Path.Combine(
        AppContext.BaseDirectory,
        "TestAssets",
        "ArchivePage",
        "data-collected-234235.png");

    [Fact]
    public async Task TeamPositionTwoKeepsTheThirdArchiveDeletesTheFirstAndRecordsEveryColumn()
    {
        var frame = LoadBgraFrame(ScreenshotPath);
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;
        var recognized = ocr.Recognize(frame);
        var matcher = new TemplateFeatureMatcher(FeatureTemplateCatalog.Load(ChaosFeatureAssets.GetDefaultPath()));

        var task = new ChaosModeTask();
        task.RunState.ResetMission();
        task.RunState.EquipmentNames[0] = "蚀化臂铠";
        task.RunState.EquipmentNames[1] = "拷问工具箱";
        task.RunState.EquipmentNames[2] = "异象石碑";
        task.RunState.ObserveTargetMemberPosition(2);
        var config = new Dictionary<string, object>
        {
            [ChaosArchiveRetentionLogic.ModeKey] = ChaosArchiveRetentionLogic.EquipmentChoice,
            ["刷存档主战员"] = "艾瑟娅"
        };
        var input = new RecordingInputSink();
        var logs = new RecordingLogSink();
        var screenshots = new RecordingScreenshotSink();

        await task.RunOnceAsync(CreateContext(frame, recognized, matcher, input, logs, screenshots, config, 100), CancellationToken.None);

        // 真实模板匹配找到三个垃圾桶，真实 OCR 读到三个价值；位次 2 → 保留第 3 列，先删第 1 列。
        Assert.True(
            input.Clicks.Count == 1,
            $"clicks={input.Clicks.Count}{Environment.NewLine}"
            + string.Join(Environment.NewLine, logs.Messages.Select(entry => $"[{entry.Tag}] {entry.Message}")));
        var click = input.Clicks[0];
        Assert.InRange(click.X, 0.331, 0.337);
        Assert.InRange(click.Y, 0.805, 0.813);
        var visit = Assert.IsType<ChaosArchivePageVisit>(task.RunState.ArchivePage);
        Assert.Equal(68800, visit.KeepValue);
        Assert.Equal(2, visit.TargetColumn);
        Assert.Equal([32220, 30420, 68800], visit.Columns.Select(column => column.Reading.Value ?? -1).ToArray());
        Assert.Equal([0, 0, 100], visit.Columns.Select(column => column.Reading.Points ?? -1).ToArray());
        Assert.All(visit.Columns, column => Assert.Equal(150, column.Reading.PointsMax));
        Assert.Equal([false, false, true], visit.Columns.Select(column => column.Reading.Best).ToArray());
        Assert.All(visit.Columns, column =>
        {
            Assert.NotNull(column.Reading.Star);
            Assert.NotNull(column.Reading.Lock);
        });
        Assert.Contains(logs.Messages, entry => entry.Message.Contains("队伍第3号，它的存档是第3列（68800TB）", StringComparison.Ordinal));
        // 批次 W5：列号由命中的垃圾桶特征决定（deletecards / deletecards2 / deletecards3）。
        Assert.Equal([1, 2, 3], visit.Columns.Select(column => column.Column).ToArray());
        Assert.Equal(2, visit.KeepColumn);
        Assert.Empty(visit.Problems);

        // 三列的星标都没点亮：同一种样子的数值应该接近（点亮的样子没有样本，只记数值）。
        var stars = visit.Columns.Select(column => column.Reading.Star!).ToArray();
        Assert.True(stars.Max(star => star.Luma) - stars.Min(star => star.Luma) < 25, string.Join(" | ", stars.Select(star => star.ToString())));

        // 离开页面（两帧空白画面）后写出记录和截图。
        var blank = new BgraFrame(frame.Width, frame.Height, new byte[frame.Pixels.Length]);
        var empty = new OcrFrameResult(string.Empty, 0, []);
        await task.RunOnceAsync(CreateContext(blank, empty, matcher, input, logs, screenshots, config, 200), CancellationToken.None);
        await task.RunOnceAsync(CreateContext(blank, empty, matcher, input, logs, screenshots, config, 300), CancellationToken.None);
        var record = Assert.Single(logs.Messages, entry => entry.Tag == ArchiveRecordFiles.LogTag).Message;
        Assert.Same(frame, Assert.Single(screenshots.Requests).Frame);
        var output = Environment.GetEnvironmentVariable("KES_ARCHIVE_RECORD_OUT");
        if (!string.IsNullOrWhiteSpace(output))
        {
            File.WriteAllText(output, record + Environment.NewLine, new UTF8Encoding(false));
        }

        using var json = JsonDocument.Parse(record);
        var columns = json.RootElement.GetProperty("columns").EnumerateArray().ToArray();
        Assert.Equal(["删除", "未处理", "保留"], columns.Select(column => column.GetProperty("action").GetString()!).ToArray());
        Assert.Equal([false, false, true], columns.Select(column => column.GetProperty("isTarget").GetBoolean()).ToArray());
        Assert.Equal("100/150pt", columns[2].GetProperty("ptText").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("target").GetProperty("teamSlot").GetInt32());
        Assert.Equal(3, json.RootElement.GetProperty("target").GetProperty("column").GetInt32());
        Assert.Equal(68800, json.RootElement.GetProperty("keepTb").GetInt32());
        Assert.Equal([1, 2, 3], columns.Select(column => column.GetProperty("column").GetInt32()).ToArray());
    }

    private static TaskContext CreateContext(
        BgraFrame frame,
        OcrFrameResult recognized,
        IFeatureMatcher matcher,
        RecordingInputSink input,
        RecordingLogSink logs,
        RecordingScreenshotSink screenshots,
        IReadOnlyDictionary<string, object> config,
        long sequence)
        => new(
            "WIN-01",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(frame, sequence)),
            input,
            logSink: logs,
            taskConfig: config,
            ocr: new StaticOcrProvider(recognized),
            taskConfigSchema: ChaosModeConfigSchema.Instance,
            featureMatcher: matcher,
            runId: "WIN-01-1-20261228231047690",
            archiveScreenshots: screenshots);

    private static BgraFrame LoadBgraFrame(string path)
    {
        Assert.True(File.Exists(path), path);
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty());
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        Assert.True(bgra.IsContinuous());
        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }

    private sealed class RecordingScreenshotSink : IArchiveScreenshotSink
    {
        public List<ArchiveScreenshotRequest> Requests { get; } = [];

        public string? Save(ArchiveScreenshotRequest request)
        {
            Requests.Add(request);
            return "diagnostics/archives/" + ArchiveScreenshotStore.GetFileName(request.CapturedAt, request.RunId);
        }
    }

    private sealed class RecordingLogSink : ITaskLogSink
    {
        public List<(string Message, string? Tag)> Messages { get; } = [];

        public void Log(string sessionId, string message, string? tag = null) => Messages.Add((message, tag));
    }

    /// <summary>
    /// 总是同一张画面。点击前校验（帧龄超过上限时重新截图核对）拿到的是同一画面的新一帧（序号递增），
    /// 机器忙、这一帧处理超过帧龄上限时也能通过校验（同 ChaosModeTaskScreenshotFrameBusTests）。
    /// </summary>
    private sealed class StaticFrameSource(TestBgraFrameLease frame) : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence = frame.Sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(frame);

        public ValueTask<FrameLease?> CaptureNowAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease?>(Next());

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestBgraFrameLease Next() => new(frame.Frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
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

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
