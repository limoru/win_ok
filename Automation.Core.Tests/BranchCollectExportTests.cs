using System.IO.Compression;
using System.Text;
using Automation.Core.Diagnostics;
using Xunit;

namespace Automation.Core.Tests;

public sealed class BranchCollectExportTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "kes-collect-export-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ExportFileNameCarriesTheLocalTimestamp()
        => Assert.Equal(
            "collect-export-20261228-140305.zip",
            BranchCollectExport.GetExportFileName(new DateTime(2026, 12, 28, 14, 3, 5)));

    [Fact]
    public void PlanSelectsCollectFilesRelatedLogsAndFrameSamples()
    {
        var logs = CreateLogs();
        var samples = CreateSamples();

        var entries = BranchCollectExport.PlanEntries(logs, samples);

        Assert.Equal(
            [
                "frame-samples/confirm/20261228-140305-1.json",
                "frame-samples/confirm/20261228-140305-1.png",
                "frame-samples/no-consumer/20261228-140306-2.png",
                "logs/analysis.log",
                "logs/branch-prediction.jsonl",
                "logs/collect/collect-20261227.jsonl.gz",
                "logs/collect/collect-20261228.jsonl",
                "logs/route-samples.jsonl"
            ],
            entries.Select(entry => entry.EntryName).ToArray());
        Assert.All(entries, entry => Assert.True(File.Exists(entry.SourcePath), entry.SourcePath));

        // 没有 frame-samples 目录、也没有采集目录：只放存在的日志。
        var bare = Path.Combine(_root, "bare-logs");
        Directory.CreateDirectory(bare);
        File.WriteAllText(Path.Combine(bare, "performance.log"), "p", Utf8NoBom);
        Assert.Equal(
            ["logs/performance.log"],
            BranchCollectExport.PlanEntries(bare, Path.Combine(_root, "missing")).Select(entry => entry.EntryName).ToArray());
    }

    [Fact]
    public void ZipContainsEveryPlannedFileIncludingOneStillBeingWritten()
    {
        var logs = CreateLogs();
        var samples = CreateSamples();
        var zipPath = Path.Combine(_root, "diagnostics", BranchCollectExport.GetExportFileName(new DateTime(2026, 12, 28, 14, 3, 5)));
        var todayFile = Path.Combine(logs, "collect", "collect-20261228.jsonl");

        BranchCollectExportResult result;
        // 日志写入器正持有今天的采集文件（追加写、允许共享读）。
        using (var writer = new FileStream(todayFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.Write(Utf8NoBom.GetBytes("{\"k\":\"frame\",\"v\":1,\"seq\":2}\n"));
            writer.Flush();
            result = BranchCollectExport.WriteZip(BranchCollectExport.PlanEntries(logs, samples), zipPath);
        }

        Assert.Equal(Path.GetFullPath(zipPath), result.ZipPath);
        Assert.Equal(8, result.Entries);
        Assert.Empty(result.Skipped);
        Assert.Equal(new FileInfo(zipPath).Length, result.Bytes);
        Assert.False(File.Exists(zipPath + ".tmp"));

        using var archive = ZipFile.OpenRead(zipPath);
        Assert.Equal(8, archive.Entries.Count);
        Assert.Equal(
            "{\"k\":\"frame\",\"v\":1,\"seq\":1}\n{\"k\":\"frame\",\"v\":1,\"seq\":2}\n",
            ReadEntry(archive, "logs/collect/collect-20261228.jsonl"));
        Assert.Equal("branch", ReadEntry(archive, "logs/branch-prediction.jsonl"));
        Assert.Equal("{\"consumerId\":\"confirm\"}", ReadEntry(archive, "frame-samples/confirm/20261228-140305-1.json"));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(logs, "collect", "collect-20261227.jsonl.gz")),
            ReadEntryBytes(archive, "logs/collect/collect-20261227.jsonl.gz"));
        Assert.Contains("collect-export-20261228-140305.zip", BranchCollectExport.FormatResult(result), StringComparison.Ordinal);
        Assert.Contains("8 个文件", BranchCollectExport.FormatResult(result), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingSourceIsSkippedAndReported()
    {
        var logs = CreateLogs();
        var entries = BranchCollectExport.PlanEntries(logs, null).ToList();
        entries.Add(new BranchCollectExportEntry(Path.Combine(logs, "gone.jsonl"), "logs/gone.jsonl"));

        var result = BranchCollectExport.WriteZip(entries, Path.Combine(_root, "out.zip"));

        Assert.Equal(["logs/gone.jsonl"], result.Skipped);
        Assert.Equal(entries.Count - 1, result.Entries);
        Assert.Contains("1 个文件读取失败已跳过", BranchCollectExport.FormatResult(result), StringComparison.Ordinal);
    }

    private string CreateLogs()
    {
        var logs = Path.Combine(_root, "logs");
        var collect = Path.Combine(logs, "collect");
        Directory.CreateDirectory(collect);
        File.WriteAllText(Path.Combine(collect, "collect-20261228.jsonl"), "{\"k\":\"frame\",\"v\":1,\"seq\":1}\n", Utf8NoBom);
        using (var stream = File.Create(Path.Combine(collect, "collect-20261227.jsonl.gz")))
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
        {
            gzip.Write(Utf8NoBom.GetBytes("{\"k\":\"run\",\"v\":1}\n"));
        }

        // 压缩中途留下的临时文件不导出。
        File.WriteAllText(Path.Combine(collect, "collect-20261226.jsonl.gz.tmp"), "partial", Utf8NoBom);
        File.WriteAllText(Path.Combine(logs, "branch-prediction.jsonl"), "branch", Utf8NoBom);
        File.WriteAllText(Path.Combine(logs, "route-samples.jsonl"), "route", Utf8NoBom);
        File.WriteAllText(Path.Combine(logs, "analysis.log"), "analysis", Utf8NoBom);
        // technical.log / runtime.log 不在导出范围。
        File.WriteAllText(Path.Combine(logs, "technical.log"), "technical", Utf8NoBom);
        File.WriteAllText(Path.Combine(logs, "runtime.log"), "runtime", Utf8NoBom);
        return logs;
    }

    private string CreateSamples()
    {
        var samples = Path.Combine(_root, "frame-samples");
        Directory.CreateDirectory(Path.Combine(samples, "confirm"));
        Directory.CreateDirectory(Path.Combine(samples, "no-consumer"));
        File.WriteAllBytes(Path.Combine(samples, "confirm", "20261228-140305-1.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllText(Path.Combine(samples, "confirm", "20261228-140305-1.json"), "{\"consumerId\":\"confirm\"}", Utf8NoBom);
        File.WriteAllBytes(Path.Combine(samples, "no-consumer", "20261228-140306-2.png"), [0x89, 0x50]);
        return samples;
    }

    private static string ReadEntry(ZipArchive archive, string name)
        => Utf8NoBom.GetString(ReadEntryBytes(archive, name));

    private static byte[] ReadEntryBytes(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using var stream = entry!.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
