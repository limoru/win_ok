using System.Globalization;
using System.IO.Compression;

namespace Automation.Core.Diagnostics;

/// <summary>导出 zip 里的一个文件：源路径和 zip 内路径（正斜杠）。</summary>
public sealed record BranchCollectExportEntry(string SourcePath, string EntryName);

/// <summary>导出结果：zip 路径、大小、写入的条目数和因为读不到而跳过的文件。</summary>
public sealed record BranchCollectExportResult(
    string ZipPath,
    long Bytes,
    int Entries,
    IReadOnlyList<string> Skipped);

/// <summary>
/// 「导出采集数据」：把采集文件和相关日志打成一个 zip，供离线分析（tools\collect-report\report.py）。
/// zip 内路径：<c>logs/collect/*</c>、<c>logs/archives/*.jsonl</c>（存档记录）、<c>logs/branch-prediction.jsonl</c>、<c>logs/route-samples.jsonl</c>、
/// <c>logs/frame-waste.jsonl</c>、<c>logs/performance.log</c>、<c>logs/analysis.log</c>、<c>frame-samples/**</c>、
/// <c>diagnostics/collect-frames/**</c>（等待过程截图），只放存在的文件。正在写的日志用共享读打开。
/// </summary>
public static class BranchCollectExport
{
    public const string ExportFilePrefix = "collect-export-";

    /// <summary>logs 目录下随采集一起导出的日志文件（存在才放）。</summary>
    public static IReadOnlyList<string> RelatedLogFileNames { get; } =
    [
        "branch-prediction.jsonl",
        "route-samples.jsonl",
        "frame-waste.jsonl",
        "performance.log",
        "analysis.log"
    ];

    public static string GetExportFileName(DateTime localNow)
        => ExportFilePrefix + localNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip";

    /// <summary>zip 达到这个大小时，状态文字额外提示大小和怎么减小。</summary>
    public const long LargeZipBytes = 100L * 1024 * 1024;

    /// <summary>
    /// 选出要导出的文件，按 zip 内路径排序。<paramref name="collectFramesDirectory"/> 是等待过程截图目录
    /// （<c>diagnostics\collect-frames</c>），放到 zip 的 <c>diagnostics/collect-frames/</c> 下（不含正在写的 .tmp）。
    /// </summary>
    public static IReadOnlyList<BranchCollectExportEntry> PlanEntries(
        string logsDirectory,
        string? frameSamplesDirectory,
        string? collectFramesDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        var entries = new List<BranchCollectExportEntry>();
        var collectDirectory = Path.Combine(logsDirectory, BranchCollectFiles.DirectoryName);
        if (Directory.Exists(collectDirectory))
        {
            foreach (var path in Directory.GetFiles(collectDirectory))
            {
                var name = Path.GetFileName(path);
                // 压缩中途留下的临时文件不完整，不导出。
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                entries.Add(new BranchCollectExportEntry(path, $"logs/{BranchCollectFiles.DirectoryName}/{name}"));
            }
        }

        // 存档记录（「存储数据收集完成」页面每次一条）：logs/archives/*.jsonl。
        var archivesDirectory = Path.Combine(logsDirectory, ArchiveRecordFiles.DirectoryName);
        if (Directory.Exists(archivesDirectory))
        {
            foreach (var path in Directory.GetFiles(archivesDirectory, ArchiveRecordFiles.FilePrefix + "*" + ArchiveRecordFiles.Extension))
            {
                entries.Add(new BranchCollectExportEntry(path, $"logs/{ArchiveRecordFiles.DirectoryName}/{Path.GetFileName(path)}"));
            }
        }

        foreach (var name in RelatedLogFileNames)
        {
            var path = Path.Combine(logsDirectory, name);
            if (File.Exists(path))
            {
                entries.Add(new BranchCollectExportEntry(path, $"logs/{name}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(frameSamplesDirectory) && Directory.Exists(frameSamplesDirectory))
        {
            var root = Path.GetFullPath(frameSamplesDirectory);
            foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                entries.Add(new BranchCollectExportEntry(path, $"frame-samples/{relative}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(collectFramesDirectory) && Directory.Exists(collectFramesDirectory))
        {
            var root = Path.GetFullPath(collectFramesDirectory);
            foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                entries.Add(new BranchCollectExportEntry(path, $"diagnostics/{BranchCollectFrameStore.DirectoryName}/{relative}"));
            }
        }

        return entries
            .OrderBy(entry => entry.EntryName, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// 写 zip：先写 <c>.tmp</c>，完成后改名。读不到的文件（被删、被独占）跳过并记在结果里。
    /// 已压缩的文件（.gz/.zip/.png/.jpg）不再压缩。
    /// </summary>
    public static BranchCollectExportResult WriteZip(
        IReadOnlyList<BranchCollectExportEntry> entries,
        string zipPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        var fullPath = Path.GetFullPath(zipPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = fullPath + ".tmp";
        var skipped = new List<string>();
        var written = 0;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileStream source;
                    DateTime lastWrite;
                    try
                    {
                        source = new FileStream(
                            entry.SourcePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete,
                            1 << 16);
                        lastWrite = File.GetLastWriteTime(entry.SourcePath);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        skipped.Add(entry.EntryName);
                        continue;
                    }

                    using (source)
                    {
                        var zipEntry = archive.CreateEntry(entry.EntryName, ChooseCompression(entry.EntryName));
                        if (lastWrite.Year is >= 1980 and <= 2107)
                        {
                            zipEntry.LastWriteTime = lastWrite;
                        }

                        using var target = zipEntry.Open();
                        source.CopyTo(target);
                    }

                    written++;
                }
            }

            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return new BranchCollectExportResult(fullPath, new FileInfo(fullPath).Length, written, skipped);
    }

    /// <summary>要打包的文件总字节数（读不到大小的不计）。</summary>
    public static long TotalBytes(IReadOnlyList<BranchCollectExportEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        long bytes = 0;
        foreach (var entry in entries)
        {
            try
            {
                bytes += new FileInfo(entry.SourcePath).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 打包时会再试一次，读不到就记进 Skipped。
            }
        }

        return bytes;
    }

    /// <summary>打包期间的状态文字（先报总量，数据多时用户知道要等一会）。</summary>
    public static string FormatPacking(long bytes, int files)
        => $"正在打包采集数据（{files} 个文件，约 {BranchCollectFiles.FormatMegabytes(bytes)}），数据多时需要几十秒…";

    /// <summary>导出完成后的状态文字：zip 路径、大小、文件数；zip 很大时提示大小和怎么减小。</summary>
    public static string FormatResult(BranchCollectExportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var skipped = result.Skipped.Count > 0
            ? $"，{result.Skipped.Count} 个文件读取失败已跳过"
            : string.Empty;
        var text = $"已导出：{result.ZipPath}（{BranchCollectFiles.FormatMegabytes(result.Bytes)}，{result.Entries} 个文件{skipped}）。把这个 zip 发回来即可。";
        if (result.Bytes >= LargeZipBytes)
        {
            text += $"zip 较大（{BranchCollectFiles.FormatMegabytes(result.Bytes)}），发送前确认传输工具的大小上限；"
                    + "只需要文字数据时，可以从 zip 里删掉 diagnostics/collect-frames/（等待过程截图）和 frame-samples/。";
        }

        return text;
    }

    private static CompressionLevel ChooseCompression(string entryName)
    {
        var extension = Path.GetExtension(entryName);
        return extension.Equals(".gz", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            ? CompressionLevel.NoCompression
            : CompressionLevel.Optimal;
    }
}
