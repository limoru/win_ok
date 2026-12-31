using System.Text;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>批次 W3：存档记录的日志通道、文件名、导出和存档页截图。</summary>
public sealed class ArchiveRecordFilesTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "kes-archive-record-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ArchiveRecordsStayOutOfTheMainWindowAndTheTechnicalLog()
    {
        Assert.False(TaskLogPolicy.ShouldShowInMainWindow(ArchiveRecordFiles.LogTag));
        Assert.False(TaskLogPolicy.ShouldWriteTechnicalLog(ArchiveRecordFiles.LogTag));
        Assert.Equal("archive-record", Kes.Tasks.ChaosModeTask.ArchiveRecordLogTag);
    }

    [Fact]
    public void RecordFilesAreNamedByTheRecordDate()
    {
        Assert.Equal("archives-20261228.jsonl", ArchiveRecordFiles.GetFileName(new DateTime(2026, 12, 28, 23, 42, 0)));
        const string line = "{\"k\":\"archive\",\"v\":1,\"t\":\"2026-12-28T23:59:59.900+08:00\",\"sid\":\"WIN-01\"}";
        var expected = DateTimeOffset.Parse("2026-12-28T23:59:59.900+08:00").ToLocalTime().Date;
        Assert.Equal(expected, BranchCollectFiles.ResolveRecordDate(line, new DateTime(2030, 1, 1)));
    }

    [Fact]
    public void ExportIncludesTheArchiveRecords()
    {
        var logs = Path.Combine(_root, "logs");
        var archives = Path.Combine(logs, ArchiveRecordFiles.DirectoryName);
        Directory.CreateDirectory(archives);
        File.WriteAllText(Path.Combine(archives, "archives-20261228.jsonl"), "{}", Utf8NoBom);
        File.WriteAllText(Path.Combine(archives, "notes.txt"), "x", Utf8NoBom);

        var entries = BranchCollectExport.PlanEntries(logs, null).Select(entry => entry.EntryName).ToArray();

        Assert.Equal(["logs/archives/archives-20261228.jsonl"], entries);
    }

    [Fact]
    public void ScreenshotFileNameCarriesTheTimeAndTheRunId()
    {
        var at = new DateTimeOffset(2026, 12, 28, 23, 42, 35, 123, TimeSpan.FromHours(8));
        var name = ArchiveScreenshotStore.GetFileName(at, "WIN-01-1-20261228231047690");
        Assert.Equal($"archive-{at.ToLocalTime():yyyyMMdd-HHmmss-fff}-WIN-01-1-20261228231047690.png", name);
        // RunId 里不能进文件名的字符换成「-」。
        Assert.Equal("archive-20261228-000000-000-a-b.png", ArchiveScreenshotStore.GetFileName(new DateTime(2026, 12, 28), "a/b"));
        // 「没找到配置的卡」现场截图带标记，仍是 archive-*.png（30 天清理照样删）。
        Assert.Equal(
            $"archive-{at.ToLocalTime():yyyyMMdd-HHmmss-fff}-card-miss-WIN-01-1.png",
            ArchiveScreenshotStore.GetFileName(at, "WIN-01-1", "card-miss"));
    }

    [Fact]
    public async Task ScreenshotsAreWrittenInTheBackgroundWithUniqueNames()
    {
        var store = new ArchiveScreenshotStore(Path.Combine(_root, "diagnostics", "archives"));
        var frame = new BgraFrame(4, 3, Enumerable.Repeat((byte)200, 4 * 3 * 4).ToArray());
        var at = DateTimeOffset.Now;
        var saved = new List<string>();
        store.Saved += path =>
        {
            lock (saved)
            {
                saved.Add(path);
            }
        };

        var first = store.Save(new ArchiveScreenshotRequest("WIN-01", "RUN-1", at, frame));
        var second = store.Save(new ArchiveScreenshotRequest("WIN-01", "RUN-1", at, frame));

        Assert.StartsWith("diagnostics/archives/archive-", first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (saved)
            {
                if (saved.Count == 2)
                {
                    break;
                }
            }

            await Task.Delay(20);
        }

        var files = Directory.GetFiles(store.Directory, "archive-*.png").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { first, second }.Select(path => path!.Split('/')[^1]).Order(StringComparer.Ordinal).ToArray(),
            files);
        var header = File.ReadAllBytes(Path.Combine(store.Directory, files[0]!)).Take(8).ToArray();
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);
    }

    [Fact]
    public void MaintenanceDeletesOnlyOldArchiveScreenshots()
    {
        var directory = Path.Combine(_root, "archives");
        Directory.CreateDirectory(directory);
        var old = Path.Combine(directory, "archive-20261101-000000-000-RUN.png");
        var recent = Path.Combine(directory, "archive-20261228-000000-000-RUN.png");
        var other = Path.Combine(directory, "keep-me.png");
        foreach (var path in new[] { old, recent, other })
        {
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTime(path, new DateTime(2026, 11, 1));
        }

        File.SetLastWriteTime(recent, new DateTime(2026, 12, 28));
        var store = new ArchiveScreenshotStore(directory);

        Assert.Equal(1, store.Maintain(new DateTime(2026, 12, 29), retentionDays: 30));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
    }
}
