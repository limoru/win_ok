using System.IO.Compression;
using System.Text;
using Automation.Core.Diagnostics;
using Automation.Vision.Onnx;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

public sealed class BranchCollectFilesTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "kes-collect-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void FileNamesFollowTheLocalDate()
    {
        Assert.Equal("collect-20261228.jsonl", BranchCollectFiles.GetFileName(new DateTime(2026, 12, 28, 23, 59, 59)));

        Assert.True(BranchCollectFiles.TryParseFileName("collect-20261228.jsonl", out var date, out var compressed));
        Assert.Equal(new DateTime(2026, 12, 28), date);
        Assert.False(compressed);
        Assert.True(BranchCollectFiles.TryParseFileName("collect-20261201.jsonl.gz", out date, out compressed));
        Assert.Equal(new DateTime(2026, 12, 1), date);
        Assert.True(compressed);

        foreach (var name in new[]
                 {
                     "collect-2026122.jsonl", "collect-20261328.jsonl", "collect-20261228.jsonl.tmp",
                     "collect-20261228.jsonl.gz.tmp", "collect-2026122a.jsonl", "Collect-20261228.jsonl",
                     "route-samples.jsonl", "collect-20261228.log", ""
                 })
        {
            Assert.False(BranchCollectFiles.TryParseFileName(name, out _, out _), name);
        }
    }

    [Fact]
    public void RecordDateComesFromTheRecordTimestamp()
    {
        var fallback = new DateTime(2027, 1, 1);
        var lateNight = new DateTimeOffset(2026, 12, 28, 23, 59, 59, 900, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 28, 23, 59, 59)));
        var line = "{\"k\":\"frame\",\"v\":1,\"t\":\"" + BranchCollectFormat.FormatTimestamp(lateNight) + "\",\"sid\":\"s\"}";
        Assert.Equal(new DateTime(2026, 12, 28), BranchCollectFiles.ResolveRecordDate(line, fallback));

        // 时区不同的时间换算成本地日期。
        var utc = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            utc.ToLocalTime().Date,
            BranchCollectFiles.ResolveRecordDate("{\"k\":\"run\",\"v\":1,\"t\":\"2026-12-28T12:00:00.000+00:00\"}", fallback));

        Assert.Equal(fallback, BranchCollectFiles.ResolveRecordDate("{\"k\":\"frame\",\"v\":1}", fallback));
        Assert.Equal(fallback, BranchCollectFiles.ResolveRecordDate("{\"k\":\"frame\",\"v\":1,\"t\":\"garbage\"}", fallback));
        Assert.Equal(fallback, BranchCollectFiles.ResolveRecordDate(string.Empty, fallback));
    }

    [Fact]
    public void MaintenanceCompressesPastDaysAndDeletesFilesOlderThanThirtyDays()
    {
        var directory = Path.Combine(_root, "collect");
        Directory.CreateDirectory(directory);
        var today = new DateTime(2026, 12, 28);
        var todayFile = Write(directory, BranchCollectFiles.GetFileName(today), "{\"k\":\"frame\",\"v\":1}\n");
        var yesterday = Write(directory, BranchCollectFiles.GetFileName(today.AddDays(-1)), "{\"k\":\"frame\",\"v\":1,\"seq\":1}\n{\"k\":\"action\",\"v\":1}\n");
        var keptOld = Write(directory, BranchCollectFiles.GetFileName(today.AddDays(-30)), "{\"k\":\"run\",\"v\":1}\n");
        var expired = Write(directory, BranchCollectFiles.GetFileName(today.AddDays(-31)), "old\n");
        var expiredGz = Path.Combine(directory, BranchCollectFiles.GetFileName(today.AddDays(-45)) + ".gz");
        WriteGzip(expiredGz, "older\n");
        var unrelated = Write(directory, "notes.txt", "keep me\n");
        var malformed = Write(directory, "collect-latest.jsonl", "keep me too\n");

        // 同一天已经压缩过、之后又写进了几条（跨午夜的晚到记录）：追加成新的 gzip 成员。
        var twoDaysAgo = today.AddDays(-2);
        var twoDaysAgoGz = Path.Combine(directory, BranchCollectFiles.GetFileName(twoDaysAgo) + ".gz");
        WriteGzip(twoDaysAgoGz, "first\n");
        Write(directory, BranchCollectFiles.GetFileName(twoDaysAgo), "late\n");

        var result = BranchCollectFiles.Maintain(directory, today);

        Assert.Equal(new BranchCollectMaintenanceResult(3, 2, 0), result);
        Assert.True(File.Exists(todayFile));
        Assert.False(File.Exists(yesterday));
        Assert.Equal(
            "{\"k\":\"frame\",\"v\":1,\"seq\":1}\n{\"k\":\"action\",\"v\":1}\n",
            ReadGzip(yesterday + ".gz"));
        Assert.False(File.Exists(keptOld));
        Assert.Equal("{\"k\":\"run\",\"v\":1}\n", ReadGzip(keptOld + ".gz"));
        Assert.False(File.Exists(expired));
        Assert.False(File.Exists(expiredGz));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(malformed));
        Assert.False(File.Exists(Path.Combine(directory, BranchCollectFiles.GetFileName(twoDaysAgo))));
        Assert.Equal("first\nlate\n", ReadGzip(twoDaysAgoGz));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        // 再跑一次没有可做的事。
        Assert.Equal(new BranchCollectMaintenanceResult(0, 0, 0), BranchCollectFiles.Maintain(directory, today));
        Assert.Equal(new BranchCollectMaintenanceResult(0, 0, 0), BranchCollectFiles.Maintain(Path.Combine(_root, "missing"), today));
    }

    [Fact]
    public void StorageStatsAndFrameCountCoverOnlyCollectFiles()
    {
        var directory = Path.Combine(_root, "collect");
        Directory.CreateDirectory(directory);
        var today = new DateTime(2026, 12, 28);
        var todayFile = Write(
            directory,
            BranchCollectFiles.GetFileName(today),
            "{\"k\":\"run\",\"v\":1}\n{\"k\":\"frame\",\"v\":1}\n{\"k\":\"action\",\"v\":1}\n{\"k\":\"frame\",\"v\":1}\n");
        WriteGzip(Path.Combine(directory, BranchCollectFiles.GetFileName(today.AddDays(-1)) + ".gz"), "x\n");
        Write(directory, BranchCollectFiles.GetFileName(today.AddDays(-1)), "late\n");
        Write(directory, "notes.txt", "not counted\n");

        var stats = BranchCollectFiles.ScanStorage(directory);
        Assert.Equal(2, stats.Days);
        Assert.Equal(3, stats.Files);
        Assert.Equal(
            Directory.GetFiles(directory, "collect-*").Sum(path => new FileInfo(path).Length),
            stats.Bytes);
        Assert.Equal(BranchCollectStorageStats.Empty, BranchCollectFiles.ScanStorage(Path.Combine(_root, "missing")));

        // 正在被写的文件也能数（共享读）。
        using (new FileStream(todayFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.Equal(2, BranchCollectFiles.CountFrameRecords(todayFile));
        }

        Assert.Equal(0, BranchCollectFiles.CountFrameRecords(Path.Combine(directory, "missing.jsonl")));
    }

    [Fact]
    public void StatusTextShowsTodayFramesDaysAndMegabytes()
    {
        var stats = new BranchCollectStorageStats(3, 4, 5L * 1024 * 1024 + 300 * 1024);
        Assert.Equal("今天已采集 12,345 条帧记录，共 3 天，占用 5.3 MB。", BranchCollectFiles.FormatStatus(true, 12345, stats));
        Assert.Equal("采集已关闭，不再写入新记录。已有数据共 3 天，占用 5.3 MB。", BranchCollectFiles.FormatStatus(false, 12345, stats));
        Assert.Equal("0.0 MB", BranchCollectFiles.FormatMegabytes(0));
    }

    [Fact]
    public async Task LogWriterWritesCollectRecordsIntoTheSubdirectory()
    {
        var logs = Path.Combine(_root, "logs");
        var writer = new BufferedLogFileWriter(logs);
        try
        {
            Assert.True(writer.TryEnqueueInSubdirectory("collect", "collect-20261228.jsonl", "{\"k\":\"frame\"}"));
            Assert.True(writer.TryEnqueueInSubdirectory("collect", "collect-20261228.jsonl", "{\"k\":\"action\"}"));
            Assert.True(writer.TryEnqueueInSubdirectory("collect", "collect-20261229.jsonl", "{\"k\":\"run\"}"));
            Assert.True(writer.TryEnqueue("technical.log", "plain"));
            Assert.Throws<ArgumentException>(() => writer.TryEnqueueInSubdirectory("..", "x.jsonl", "line"));
            Assert.Throws<ArgumentException>(() => writer.TryEnqueueInSubdirectory(Path.Combine("a", "b"), "x.jsonl", "line"));
            Assert.Throws<ArgumentException>(() => writer.TryEnqueueInSubdirectory("collect", Path.Combine("a", "x.jsonl"), "line"));
            await writer.DisposeAsync();

            Assert.Equal(
                ["{\"k\":\"frame\"}", "{\"k\":\"action\"}"],
                await File.ReadAllLinesAsync(Path.Combine(logs, "collect", "collect-20261228.jsonl")));
            Assert.Equal(
                ["{\"k\":\"run\"}"],
                await File.ReadAllLinesAsync(Path.Combine(logs, "collect", "collect-20261229.jsonl")));
            Assert.Equal(["plain"], await File.ReadAllLinesAsync(Path.Combine(logs, "technical.log")));
            Assert.False(writer.TryEnqueueInSubdirectory("collect", "collect-20261228.jsonl", "after dispose"));
        }
        finally
        {
            await writer.DisposeAsync();
        }
    }

    [Fact]
    public void CollectRecordsStayOutOfTechnicalRuntimeLogAndTheMainWindow()
    {
        Assert.Equal("collect", Kes.Tasks.ChaosModeTask.CollectLogTag);
        Assert.False(TaskLogPolicy.ShouldShowInMainWindow(BranchCollectFormat.LogTag));
        Assert.False(TaskLogPolicy.ShouldWriteTechnicalLog(BranchCollectFormat.LogTag));
        Assert.False(TaskLogPolicy.ShouldWriteTechnicalLog("analysis"));

        // 其余标签不变：route-sample 仍写 technical.log 但不进主窗口，普通日志两处都写。
        Assert.True(TaskLogPolicy.ShouldWriteTechnicalLog("route-sample"));
        Assert.False(TaskLogPolicy.ShouldShowInMainWindow("route-sample"));
        Assert.True(TaskLogPolicy.ShouldWriteTechnicalLog(null));
        Assert.True(TaskLogPolicy.ShouldShowInMainWindow(null));
        Assert.True(TaskLogPolicy.ShouldShowInMainWindow("warning"));
        Assert.True(TaskLogPolicy.ShouldWriteTechnicalLog("debug"));
    }

    [Fact]
    public void AppPreferencesDefaultToCollectingAndPersistTheSwitch()
    {
        var path = Path.Combine(_root, "configs", "app-preferences.json");
        var store = new AppPreferencesStore(path);
        store.Load();
        Assert.True(store.Current.CollectBranchPredictionData);
        Assert.Null(store.LastError);

        store.Save(store.Current with { CollectBranchPredictionData = false });
        var reloaded = new AppPreferencesStore(path);
        reloaded.Load();
        Assert.False(reloaded.Current.CollectBranchPredictionData);
        Assert.Contains("\"collectBranchPredictionData\": false", File.ReadAllText(path), StringComparison.Ordinal);

        // 旧文件里没有这个字段：按默认值（开）。
        File.WriteAllText(path, "{}", Utf8NoBom);
        reloaded.Load();
        Assert.True(reloaded.Current.CollectBranchPredictionData);
        Assert.Equal(OcrBackends.Cpu, reloaded.Current.OcrBackend);

        // 「OCR 推理后端」存取；认不出的值按 CPU。
        reloaded.Save(reloaded.Current with { OcrBackend = OcrBackends.OpenVino });
        reloaded.Load();
        Assert.Equal(OcrBackends.OpenVino, OcrBackends.Normalize(reloaded.Current.OcrBackend));
        Assert.Equal(OcrBackends.Cpu, OcrBackends.Normalize("directml"));
        Assert.Equal(OcrBackends.OpenVino, OcrBackends.Normalize(" OpenVINO "));

        // 文件坏了：保留默认值并记下错误。
        File.WriteAllText(path, "{not json", Utf8NoBom);
        reloaded.Load();
        Assert.True(reloaded.Current.CollectBranchPredictionData);
        Assert.NotNull(reloaded.LastError);
    }

    private static string Write(string directory, string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content, Utf8NoBom);
        return path;
    }

    private static void WriteGzip(string path, string content)
    {
        using var stream = File.Create(path);
        using var gzip = new GZipStream(stream, CompressionLevel.Fastest);
        var bytes = Utf8NoBom.GetBytes(content);
        gzip.Write(bytes);
    }

    private static string ReadGzip(string path)
    {
        using var stream = File.OpenRead(path);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Utf8NoBom);
        return reader.ReadToEnd();
    }
}
