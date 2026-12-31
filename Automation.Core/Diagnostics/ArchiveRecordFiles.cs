using System.Globalization;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;

namespace Automation.Core.Diagnostics;

/// <summary>
/// 「存储数据收集完成」页面的存档记录：任务通过日志通道（tag <see cref="LogTag"/>）发出一行 JSON，
/// 界面写到 <c>logs\archives\archives-yyyyMMdd.jsonl</c>（按记录里的 <c>t</c> 的本地日期分文件），
/// 不进 technical.log / runtime.log / 主窗口日志列表。每次进入这个页面一条，量很小，不压缩、不自动删除。
/// </summary>
public static class ArchiveRecordFiles
{
    public const string LogTag = "archive-record";
    public const string DirectoryName = "archives";
    public const string FilePrefix = "archives-";
    public const string Extension = ".jsonl";

    public static string GetFileName(DateTime localDate)
        => FilePrefix + localDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + Extension;
}

/// <summary>存档页截图请求：哪个会话、哪次运行、什么时候拍的那一帧。</summary>
/// <param name="Label">
/// 文件名里时间后面的标记（如 <c>card-miss</c>：选卡页没找到配置的卡时的现场）；存档页截图不带。
/// </param>
public sealed record ArchiveScreenshotRequest(
    string SessionId,
    string RunId,
    DateTimeOffset CapturedAt,
    BgraFrame Frame,
    string? Label = null);

/// <summary>
/// 存档页截图（每次进入「存储数据收集完成」页面一张）。<see cref="Save"/> 立即返回文件的相对路径
/// （写进存档记录），图片在后台写；不可用时返回 null。
/// </summary>
public interface IArchiveScreenshotSink
{
    string? Save(ArchiveScreenshotRequest request);
}

/// <summary>
/// 把存档页截图存到 <c>diagnostics\archives\archive-yyyyMMdd-HHmmss-fff-&lt;RunId&gt;.png</c>。
/// 一张 1600×900 的 PNG 约 2–4 MB，每局一张；启动时删除 <see cref="DefaultRetentionDays"/> 天前的截图。
/// </summary>
public sealed class ArchiveScreenshotStore : IArchiveScreenshotSink
{
    public const string DirectoryName = "archives";
    public const string FilePrefix = "archive-";
    public const int DefaultRetentionDays = 30;

    private readonly object _gate = new();
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="directory">截图目录（<c>diagnostics\archives</c>）。</param>
    /// <param name="relativePrefix">写进记录的路径前缀（例如 <c>diagnostics/archives</c>）。</param>
    public ArchiveScreenshotStore(string directory, string relativePrefix = "diagnostics/archives")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
        RelativePrefix = relativePrefix.TrimEnd('/', '\\');
    }

    public string Directory { get; }
    public string RelativePrefix { get; }

    /// <summary>后台写图失败（参数：文件路径、异常）。在线程池线程上触发。</summary>
    public event Action<string, Exception>? SaveFailed;

    /// <summary>后台写图成功（参数：文件路径）。在线程池线程上触发。</summary>
    public event Action<string>? Saved;

    public static string GetFileName(DateTimeOffset capturedAt, string runId, string? label = null)
        => FilePrefix
           + capturedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
           + "-"
           + (string.IsNullOrWhiteSpace(label) ? string.Empty : SanitizePathPart(label) + "-")
           + SanitizePathPart(runId)
           + ".png";

    public string? Save(ArchiveScreenshotRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Frame.Width <= 0 || request.Frame.Height <= 0)
        {
            return null;
        }

        string path;
        lock (_gate)
        {
            var fileName = GetFileName(request.CapturedAt, request.RunId, request.Label);
            path = Path.Combine(Directory, fileName);
            var suffix = 2;
            while (_reserved.Contains(path) || File.Exists(path))
            {
                path = Path.Combine(Directory, Path.GetFileNameWithoutExtension(fileName) + $"-{suffix++}.png");
            }

            _reserved.Add(path);
        }

        var frame = request.Frame;
        _ = Task.Run(() =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                FramePngWriter.WriteBgra32(path, frame);
                Saved?.Invoke(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                SaveFailed?.Invoke(path, exception);
            }
            finally
            {
                lock (_gate)
                {
                    _reserved.Remove(path);
                }
            }
        });
        return $"{RelativePrefix}/{Path.GetFileName(path)}";
    }

    /// <summary>删除 <paramref name="localNow"/> − retentionDays 之前写的截图（只删 archive-*.png）。返回删除数。</summary>
    public int Maintain(DateTime localNow, int retentionDays = DefaultRetentionDays)
    {
        if (retentionDays < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionDays));
        }

        if (!System.IO.Directory.Exists(Directory))
        {
            return 0;
        }

        var deleteBefore = localNow.AddDays(-retentionDays);
        var deleted = 0;
        foreach (var path in System.IO.Directory.GetFiles(Directory, FilePrefix + "*.png"))
        {
            try
            {
                if (File.GetLastWriteTime(path) < deleteBefore)
                {
                    File.Delete(path);
                    deleted++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 正被查看或占用：下次启动再删。
            }
        }

        return deleted;
    }

    private static string SanitizePathPart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(
            (value ?? string.Empty)
                .Select(character => invalid.Contains(character) || char.IsWhiteSpace(character) ? '-' : character)
                .ToArray())
            .Trim('-');
        return sanitized.Length == 0 ? "unknown" : sanitized;
    }
}
