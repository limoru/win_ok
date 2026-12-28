using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Automation.Core.Diagnostics;

/// <summary>整理采集目录的结果。</summary>
public sealed record BranchCollectMaintenanceResult(int Compressed, int Deleted, int Failed);

/// <summary>采集目录占用：有数据的天数、文件数和总字节数。</summary>
public sealed record BranchCollectStorageStats(int Days, int Files, long Bytes)
{
    public static BranchCollectStorageStats Empty { get; } = new(0, 0, 0);
}

/// <summary>
/// 分支预测采集文件：<c>logs\collect\collect-yyyyMMdd.jsonl</c>（按记录发生时的本地日期分文件），
/// 今天之前的压成 <c>collect-yyyyMMdd.jsonl.gz</c>，超过保留天数的删除。只处理目录里符合这个命名的文件。
/// </summary>
public static class BranchCollectFiles
{
    public const string DirectoryName = "collect";
    public const string FilePrefix = "collect-";
    public const string Extension = ".jsonl";
    public const string CompressedExtension = ".jsonl.gz";
    public const int DefaultRetentionDays = 30;

    private const string DateFormat = "yyyyMMdd";
    private const string TimestampField = "\"t\":\"";

    public static string GetFileName(DateTime localDate)
        => FilePrefix + localDate.ToString(DateFormat, CultureInfo.InvariantCulture) + Extension;

    /// <summary>
    /// 解析 <c>collect-yyyyMMdd.jsonl</c> 或 <c>collect-yyyyMMdd.jsonl.gz</c>；其他名字返回 false。
    /// </summary>
    public static bool TryParseFileName(string fileName, out DateTime date, out bool compressed)
    {
        date = default;
        compressed = false;
        if (string.IsNullOrEmpty(fileName)
            || !fileName.StartsWith(FilePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string datePart;
        if (fileName.EndsWith(CompressedExtension, StringComparison.Ordinal))
        {
            compressed = true;
            datePart = fileName[FilePrefix.Length..^CompressedExtension.Length];
        }
        else if (fileName.EndsWith(Extension, StringComparison.Ordinal))
        {
            datePart = fileName[FilePrefix.Length..^Extension.Length];
        }
        else
        {
            return false;
        }

        return datePart.Length == DateFormat.Length
               && datePart.All(char.IsAsciiDigit)
               && DateTime.TryParseExact(
                   datePart,
                   DateFormat,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out date);
    }

    /// <summary>
    /// 记录发生时的本地日期：取记录里的 <c>t</c>（截图 / 输入时间）；读不出来时用 <paramref name="fallbackLocalDate"/>。
    /// </summary>
    public static DateTime ResolveRecordDate(string line, DateTime fallbackLocalDate)
    {
        if (string.IsNullOrEmpty(line))
        {
            return fallbackLocalDate.Date;
        }

        var start = line.IndexOf(TimestampField, StringComparison.Ordinal);
        if (start < 0 || start > 64)
        {
            return fallbackLocalDate.Date;
        }

        start += TimestampField.Length;
        var end = line.IndexOf('"', start);
        if (end <= start
            || !DateTimeOffset.TryParse(
                line.AsSpan(start, end - start),
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var timestamp))
        {
            return fallbackLocalDate.Date;
        }

        return timestamp.ToLocalTime().Date;
    }

    public static bool IsFrameRecord(string? line)
        => line is not null && line.StartsWith(BranchCollectFormat.FrameRecordPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 把 <paramref name="today"/> 之前的 <c>.jsonl</c> 压成 <c>.jsonl.gz</c>（压缩成功再删原文件），
    /// 删除日期早于 today − retentionDays 的采集文件（两种扩展名都删）。今天的文件不动。
    /// 同一天已有 <c>.jsonl.gz</c> 时追加为新的 gzip 成员（gzip 允许多成员，Python / .NET 都能连续读出）。
    /// </summary>
    public static BranchCollectMaintenanceResult Maintain(
        string directory,
        DateTime today,
        int retentionDays = DefaultRetentionDays)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (retentionDays < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionDays));
        }

        if (!Directory.Exists(directory))
        {
            return new BranchCollectMaintenanceResult(0, 0, 0);
        }

        var deleteBefore = today.Date.AddDays(-retentionDays);
        var compressed = 0;
        var deleted = 0;
        var failed = 0;
        foreach (var path in Directory.GetFiles(directory, FilePrefix + "*").OrderBy(path => path, StringComparer.Ordinal))
        {
            if (!TryParseFileName(Path.GetFileName(path), out var date, out var isCompressed))
            {
                continue;
            }

            try
            {
                if (date < deleteBefore)
                {
                    File.Delete(path);
                    deleted++;
                }
                else if (!isCompressed && date < today.Date)
                {
                    Compress(path);
                    compressed++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        return new BranchCollectMaintenanceResult(compressed, deleted, failed);
    }

    public static BranchCollectStorageStats ScanStorage(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return BranchCollectStorageStats.Empty;
        }

        var days = new HashSet<DateTime>();
        var files = 0;
        long bytes = 0;
        foreach (var path in Directory.EnumerateFiles(directory, FilePrefix + "*"))
        {
            if (!TryParseFileName(Path.GetFileName(path), out var date, out _))
            {
                continue;
            }

            try
            {
                bytes += new FileInfo(path).Length;
                files++;
                days.Add(date);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A file rotated away between enumeration and stat: skip it.
            }
        }

        return new BranchCollectStorageStats(days.Count, files, bytes);
    }

    /// <summary>字节数写成「12.3 MB」（一位小数）。</summary>
    public static string FormatMegabytes(long bytes)
        => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024d):0.0} MB");

    /// <summary>「开发测试」页采集卡片的状态文字。</summary>
    public static string FormatStatus(bool enabled, long todayFrames, BranchCollectStorageStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        var storage = string.Create(
            CultureInfo.InvariantCulture,
            $"共 {stats.Days} 天，占用 {FormatMegabytes(stats.Bytes)}");
        return enabled
            ? string.Create(CultureInfo.InvariantCulture, $"今天已采集 {todayFrames:N0} 条帧记录，{storage}。")
            : $"采集已关闭，不再写入新记录。已有数据{storage}。";
    }

    /// <summary>数一个未压缩采集文件里的 frame 记录；文件可能正在被写入，用共享读打开。</summary>
    public static long CountFrameRecords(string path)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            1 << 16);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        long count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (IsFrameRecord(line))
            {
                count++;
            }
        }

        return count;
    }

    private static void Compress(string path)
    {
        var target = path + ".gz";
        var temporary = target + ".tmp";
        try
        {
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var destination = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(destination, CompressionLevel.Optimal))
            {
                source.CopyTo(gzip);
            }

            if (File.Exists(target))
            {
                using var existing = new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.None);
                using var member = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.None);
                member.CopyTo(existing);
            }
            else
            {
                File.Move(temporary, target);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        File.Delete(path);
    }
}
