using System.Buffers.Binary;
using System.Text.Json;
using Automation.Core.Diagnostics;
using Automation.Core.Dispatching;
using Automation.Core.Frames;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W6：分支预测采集 v2 —— settle 记录（点击后等待的时间线）的格式、等待过程截图的存储
/// （文件名、缩小、总量上限、队列满就丢）和导出。
/// </summary>
[Collection(nameof(W6HeavyTestsCollection))]
public sealed class BranchCollectSettleTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset InputAt = new(2026, 12, 28, 23, 17, 39, 934, TimeSpan.FromHours(8));
    private const string RawAction = "派遣支援选项为空，直接选择「在受污染的森林深处，阿比图姆」（不刷新）";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kes-collect-settle-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void FormatVersionIsTwoForEveryRecordKind()
    {
        Assert.Equal(2, BranchCollectFormat.Version);
        var recorder = new BranchCollectRecorder();
        var action = recorder.BuildAction(new BranchCollectActionInfo(InputAt, "WIN-01", "RUN-1", 412, "dispatch-support", null, RawAction, 0.202, 0.199, false));
        Assert.StartsWith("{\"k\":\"action\",\"v\":2,", action, StringComparison.Ordinal);
    }

    [Fact]
    public void FindInputActionReturnsTheLatestActionOfTheSameRunNotAfterTheInput()
    {
        var recorder = new BranchCollectRecorder();
        recorder.BuildAction(new BranchCollectActionInfo(InputAt.AddSeconds(-5), "WIN-01", "RUN-1", 400, "rest", "rest", "检测到离开按钮", 0.95, 0.93, false));
        recorder.BuildAction(new BranchCollectActionInfo(InputAt, "WIN-01", "RUN-1", 412, "dispatch-support", null, RawAction, 0.202, 0.199, false));

        var exact = recorder.FindInputAction("WIN-01", "RUN-1", InputAt);
        Assert.NotNull(exact);
        Assert.Equal(412, exact!.Sequence);
        Assert.Equal("dispatch-support", exact.Route);
        Assert.Null(exact.Key);
        Assert.Equal(FrameBranchTransitionTracker.NormalizeAction(RawAction), exact.Action);
        Assert.Equal(InputAt, exact.At);

        // 比第二次输入早：落到第一次。
        Assert.Equal(400, recorder.FindInputAction("WIN-01", "RUN-1", InputAt.AddMilliseconds(-1))!.Sequence);
        Assert.Null(recorder.FindInputAction("WIN-01", "RUN-1", InputAt.AddSeconds(-6)));
        // 别的运行 / 会话：不认。
        Assert.Null(recorder.FindInputAction("WIN-01", "RUN-2", InputAt));
        Assert.Null(recorder.FindInputAction("WIN-02", "RUN-1", InputAt));
    }

    [Fact]
    public void SettleRecordCarriesTheWaitTimelineAndLinksToTheAction()
    {
        var recorder = new BranchCollectRecorder();
        var actionLine = recorder.BuildAction(new BranchCollectActionInfo(InputAt, "WIN-01", "RUN-1", 412, "dispatch-support", null, RawAction, 0.202, 0.199, false));
        var action = recorder.FindInputAction("WIN-01", "RUN-1", InputAt);
        var line = recorder.BuildSettle(new BranchCollectSettleInfo
        {
            SessionId = "WIN-01",
            RunId = "RUN-1",
            InputAt = InputAt,
            DecisionSequence = 412,
            DecisionCapturedAt = InputAt.AddMilliseconds(-2274),
            Action = action,
            AcquireStartedAt = InputAt.AddMilliseconds(3),
            SettleMs = 300,
            Adaptive = true,
            MinimumMs = 200,
            // 实机第一晚 23:17:39 那样：设定 300 ms，只来得及在 205 ms 轮询一张（抓帧 850 ms），那时还是旧页面。
            Polls = [new BranchCollectSettlePoll(205.4, 2.34, double.NaN, 850.2, 36.12)],
            Stop = BranchCollectSettleStop.Deadline,
            End = BranchCollectSettleEnd.Full,
            Rejected = 1,
            FinalSequence = 416,
            FinalCapturedAt = InputAt.AddMilliseconds(1868),
            FinalChangeFromDecision = 37.66,
            FinalChangeFromPrevious = 35.04,
            FinalCaptureMs = 790.4,
            WaitMs = 2652.6,
            Images = "diagnostics/collect-frames/20261228/dispatch-support__x/412",
            ImageCount = 3
        });
        output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("KES_W6_SETTLE_OUT") is { Length: > 0 } samplePath)
        {
            File.WriteAllText(samplePath, actionLine + "\n" + line + "\n", new System.Text.UTF8Encoding(false));
        }

        Assert.StartsWith("{\"k\":\"settle\",\"v\":2,\"t\":\"2026-12-28T23:17:39.934+08:00\",\"sid\":\"WIN-01\",\"run\":\"RUN-1\",\"seq\":412,", line, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        using var actionDocument = JsonDocument.Parse(actionLine);
        var actionRecord = actionDocument.RootElement;
        // 与 action 记录对得上：sid、run、seq、t。
        Assert.Equal(actionRecord.GetProperty("t").GetString(), root.GetProperty("t").GetString());
        Assert.Equal(actionRecord.GetProperty("seq").GetInt64(), root.GetProperty("seq").GetInt64());
        Assert.Equal(actionRecord.GetProperty("action").GetString(), root.GetProperty("action").GetString());
        Assert.Equal("dispatch-support", root.GetProperty("route").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("key").ValueKind);
        Assert.Equal(0, root.GetProperty("alag").GetInt64());
        Assert.Equal(300, root.GetProperty("settleMs").GetInt32());
        Assert.True(root.GetProperty("adaptive").GetBoolean());
        Assert.Equal(200, root.GetProperty("minMs").GetInt32());
        Assert.Equal(-2274, root.GetProperty("dms").GetInt64());
        Assert.Equal(3, root.GetProperty("ams").GetInt64());
        var poll = Assert.Single(root.GetProperty("polls").EnumerateArray().ToArray());
        Assert.Equal(205, poll[0].GetInt64());
        Assert.Equal(2.3, poll[1].GetDouble());
        Assert.Equal(JsonValueKind.Null, poll[2].ValueKind);
        Assert.Equal(850, poll[3].GetInt64());
        Assert.Equal(36.1, poll[4].GetDouble());
        // 批次 W7：第 6 项是抓帧耗时细分（这里没有给，写 null）。
        Assert.Equal(JsonValueKind.Null, poll[5].ValueKind);
        Assert.Equal(6, poll.GetArrayLength());
        Assert.Equal("deadline", root.GetProperty("stop").GetString());
        Assert.Equal("full", root.GetProperty("end").GetString());
        Assert.Equal(1, root.GetProperty("rej").GetInt32());
        Assert.Equal(416, root.GetProperty("fseq").GetInt64());
        Assert.Equal(1868, root.GetProperty("fms").GetInt64());
        Assert.Equal(37.7, root.GetProperty("fchg")[0].GetDouble());
        Assert.Equal(35.0, root.GetProperty("fchg")[1].GetDouble());
        Assert.Equal(790, root.GetProperty("fcap").GetInt64());
        Assert.Equal(2653, root.GetProperty("waitMs").GetInt64());
        Assert.Equal("diagnostics/collect-frames/20261228/dispatch-support__x/412", root.GetProperty("img").GetString());
        Assert.Equal(3, root.GetProperty("nImg").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("imgSkip").ValueKind);
    }

    [Fact]
    public void SettleRecordWithoutActionOrFinalFrameWritesNulls()
    {
        var recorder = new BranchCollectRecorder();
        var line = recorder.BuildSettle(new BranchCollectSettleInfo
        {
            SessionId = "WIN-01",
            RunId = "RUN-1",
            InputAt = InputAt,
            DecisionSequence = 7,
            SettleMs = 800,
            Adaptive = false,
            Stop = BranchCollectSettleStop.Off,
            End = BranchCollectSettleEnd.Timeout,
            ImageSkip = BranchCollectSettleImageSkip.Off
        });

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        foreach (var name in new[] { "route", "key", "action", "alag", "minMs", "dms", "ams", "fseq", "fms", "fcap", "img" })
        {
            Assert.Equal(JsonValueKind.Null, root.GetProperty(name).ValueKind);
        }

        Assert.Empty(root.GetProperty("polls").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("fchg")[0].ValueKind);
        Assert.Equal("timeout", root.GetProperty("end").GetString());
        Assert.Equal("off", root.GetProperty("imgSkip").GetString());
        Assert.Equal(0, root.GetProperty("nImg").GetInt32());
    }

    [Theory]
    [InlineData("dispatch-support", "派遣支援选项为空，直接选择<value>（不刷新）", "dispatch-support__派遣支援选项为空，直接选择-value-（不刷新）")]
    [InlineData(null, "点击屏幕事件", "none__点击屏幕事件")]
    [InlineData("flash-effect", "", "flash-effect__input")]
    [InlineData("select-card", "select_card-移除: 命中移除卡牌列表<value>（本局还可删#次），点击目标卡牌<value>", "select-card__select_card-移除--命中移除卡牌列表-value-（本局还可删#次）")]
    public void ActionDirectoryNameIsSafeAndShort(string? route, string action, string expected)
    {
        var name = BranchCollectFrameStore.GetActionDirectoryName(route, action);
        Assert.Equal(expected, name);
        Assert.DoesNotContain(name, character => Path.GetInvalidFileNameChars().Contains(character));
    }

    [Fact]
    public void DownscaleAveragesTheCoveredSourcePixels()
    {
        // 4×2 → 2×1：每个目标像素是 2×2 个源像素的平均亮度。
        var frame = new BgraFrame(4, 2, new byte[4 * 2 * 4]);
        SetGray(frame, 0, 0, 0);
        SetGray(frame, 1, 0, 100);
        SetGray(frame, 0, 1, 100);
        SetGray(frame, 1, 1, 200);
        SetGray(frame, 2, 0, 255);
        SetGray(frame, 3, 0, 255);
        SetGray(frame, 2, 1, 255);
        SetGray(frame, 3, 1, 255);

        var gray = BranchCollectFrameImage.DownscaleToGray(frame, 2, out var width, out var height);

        Assert.Equal((2, 1), (width, height));
        Assert.InRange(gray[0], 99, 101);
        Assert.InRange(gray[1], 253, 255);

        // 1600×900 → 960×540；比目标窄的画面不放大。
        BranchCollectFrameImage.DownscaleToGray(new BgraFrame(1600, 900, new byte[1600 * 900 * 4]), 960, out width, out height);
        Assert.Equal((960, 540), (width, height));
        BranchCollectFrameImage.DownscaleToGray(new BgraFrame(640, 360, new byte[640 * 360 * 4]), 960, out width, out height);
        Assert.Equal((640, 360), (width, height));
    }

    [Fact]
    public void StoreWritesGrayPngsNamedBySequenceIndexAndMilliseconds()
    {
        var directory = Path.Combine(_root, "diagnostics", BranchCollectFrameStore.DirectoryName);
        using var store = new BranchCollectFrameStore(directory) { IsEnabled = true };
        Assert.True(store.IsAccepting);
        var frame = Gradient(1600, 900);

        var first = store.TryEnqueue(Batch(412, frame, 3));
        // 另一次运行里同一个帧序号：不覆盖，写成 412_2。
        var second = store.TryEnqueue(Batch(412, frame, 1));
        Assert.True(store.WaitForIdle(TimeSpan.FromSeconds(20)));

        Assert.Equal(BranchCollectFrameEnqueueStatus.Queued, first.Status);
        var day = BranchCollectFrameStore.GetDayDirectoryName(InputAt);
        Assert.Equal($"diagnostics/collect-frames/{day}/dispatch-support__派遣支援选项为空，直接选择-value-（不刷新）/412", first.RelativeStem);
        Assert.Equal(BranchCollectFrameEnqueueStatus.Queued, second.Status);
        Assert.EndsWith("/412_2", second.RelativeStem, StringComparison.Ordinal);

        var actionDirectory = Path.Combine(directory, day, "dispatch-support__派遣支援选项为空，直接选择-value-（不刷新）");
        Assert.Equal(
            ["412-0-0.png", "412-1-205.png", "412-2-410.png", "412_2-0-0.png"],
            Directory.GetFiles(actionDirectory).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray());
        var png = File.ReadAllBytes(Path.Combine(actionDirectory, "412-1-205.png"));
        Assert.Equal(960, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(540, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Equal(8, png[24]);
        Assert.Equal(0, png[25]);
        var total = Directory.GetFiles(actionDirectory).Sum(path => new FileInfo(path).Length);
        Assert.Equal(total, store.StoredBytes);
        output.WriteLine($"960×540 灰度渐变 PNG：{png.Length / 1024.0:0.0} KB");
    }

    [Fact]
    public void DisabledStoreAcceptsNothing()
    {
        using var store = new BranchCollectFrameStore(Path.Combine(_root, "off"));
        Assert.False(store.IsAccepting);
        Assert.Equal(BranchCollectFrameEnqueueStatus.Disabled, store.TryEnqueue(Batch(1, Gradient(64, 36), 1)).Status);
        Assert.False(Directory.Exists(Path.Combine(_root, "off")));
    }

    [Fact]
    public void StoreStopsAtTheSizeLimitAndReportsOnce()
    {
        var directory = Path.Combine(_root, "limit");
        using var store = new BranchCollectFrameStore(directory, maxBytes: 1) { IsEnabled = true };
        var reports = new List<string>();
        store.LimitReached += message =>
        {
            lock (reports)
            {
                reports.Add(message);
            }
        };

        Assert.Equal(BranchCollectFrameEnqueueStatus.Queued, store.TryEnqueue(Batch(5, Gradient(320, 180), 4)).Status);
        Assert.True(store.WaitForIdle(TimeSpan.FromSeconds(10)));

        // 第一张写完就超过上限：同一批剩下的不再写，之后的批次直接拒绝。
        Assert.Single(Directory.GetFiles(directory, "*.png", SearchOption.AllDirectories));
        Assert.False(store.IsAccepting);
        Assert.Equal(BranchCollectFrameEnqueueStatus.LimitReached, store.TryEnqueue(Batch(6, Gradient(320, 180), 1)).Status);
        var report = Assert.Single(reports);
        Assert.Contains("已达上限", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingFilesCountTowardsTheLimit()
    {
        var directory = Path.Combine(_root, "existing");
        Directory.CreateDirectory(Path.Combine(directory, "20261227", "a__b"));
        File.WriteAllBytes(Path.Combine(directory, "20261227", "a__b", "1-0-0.png"), new byte[4096]);
        using var store = new BranchCollectFrameStore(directory, maxBytes: 4000) { IsEnabled = true };

        Assert.Equal(BranchCollectFrameEnqueueStatus.Queued, store.TryEnqueue(Batch(2, Gradient(64, 36), 2)).Status);
        Assert.True(store.WaitForIdle(TimeSpan.FromSeconds(10)));

        Assert.False(store.IsAccepting);
        Assert.Single(Directory.GetFiles(directory, "*.png", SearchOption.AllDirectories));
    }

    [Fact]
    public void FullQueueDropsTheBatchInsteadOfWaiting()
    {
        using var store = new BranchCollectFrameStore(Path.Combine(_root, "queue"), queueCapacity: 1) { IsEnabled = true };
        var frame = Gradient(1600, 900);
        // 第一批有 6 张整帧（缩小 + 编码要几百毫秒），后台线程忙着写；后面几批最多一批能排进容量为 1 的队列。
        var results = new List<BranchCollectFrameEnqueueResult> { store.TryEnqueue(Batch(1, frame, 6)) };
        for (var sequence = 2; sequence <= 5; sequence++)
        {
            results.Add(store.TryEnqueue(Batch(sequence, frame, 1)));
        }

        Assert.Contains(results, result => result.Status == BranchCollectFrameEnqueueStatus.QueueFull);
        Assert.All(
            results.Where(result => result.Status == BranchCollectFrameEnqueueStatus.QueueFull),
            result => Assert.Null(result.RelativeStem));
        Assert.Equal(results.Count(result => result.Status == BranchCollectFrameEnqueueStatus.QueueFull), store.DroppedBatches);
        Assert.True(store.WaitForIdle(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void ExportIncludesWaitScreenshotsAndWarnsAboutLargeZips()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(Path.Combine(logs, "collect"));
        File.WriteAllText(Path.Combine(logs, "collect", "collect-20261228.jsonl"), "{}\n");
        var frames = Path.Combine(_root, "diagnostics", BranchCollectFrameStore.DirectoryName);
        var actionDirectory = Path.Combine(frames, "20261228", "dispatch-support__x");
        Directory.CreateDirectory(actionDirectory);
        File.WriteAllBytes(Path.Combine(actionDirectory, "412-0-0.png"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(actionDirectory, "412-1-205.png.tmp"), [1]);

        var entries = BranchCollectExport.PlanEntries(logs, null, frames);

        Assert.Equal(
            ["diagnostics/collect-frames/20261228/dispatch-support__x/412-0-0.png", "logs/collect/collect-20261228.jsonl"],
            entries.Select(entry => entry.EntryName).ToArray());
        Assert.Equal(6, BranchCollectExport.TotalBytes(entries));
        Assert.Equal("正在打包采集数据（2 个文件，约 0.0 MB），数据多时需要几十秒…", BranchCollectExport.FormatPacking(6, 2));
        var small = BranchCollectExport.FormatResult(new BranchCollectExportResult("a.zip", 5L * 1024 * 1024, 2, []));
        Assert.DoesNotContain("zip 较大", small, StringComparison.Ordinal);
        var large = BranchCollectExport.FormatResult(new BranchCollectExportResult("a.zip", 250L * 1024 * 1024, 900, []));
        Assert.Contains("zip 较大（250.0 MB）", large, StringComparison.Ordinal);
        Assert.Contains("diagnostics/collect-frames/", large, StringComparison.Ordinal);
    }

    private static BranchCollectFrameBatch Batch(long sequence, BgraFrame frame, int shots)
        => new(
            "WIN-01",
            "RUN-1",
            InputAt,
            "dispatch-support",
            "派遣支援选项为空，直接选择<value>（不刷新）",
            sequence,
            Enumerable.Range(0, shots).Select(index => new BranchCollectFrameShot(index, index * 205L, frame)).ToArray());

    private static BgraFrame Gradient(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = ((y * width) + x) * 4;
                pixels[offset] = (byte)(x * 255 / Math.Max(1, width - 1));
                pixels[offset + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                pixels[offset + 2] = (byte)((x + y) % 256);
                pixels[offset + 3] = 255;
            }
        }

        return new BgraFrame(width, height, pixels);
    }

    private static void SetGray(BgraFrame frame, int x, int y, byte value)
    {
        var offset = ((y * frame.Width) + x) * 4;
        frame.Pixels[offset] = value;
        frame.Pixels[offset + 1] = value;
        frame.Pixels[offset + 2] = value;
        frame.Pixels[offset + 3] = 255;
    }
}
