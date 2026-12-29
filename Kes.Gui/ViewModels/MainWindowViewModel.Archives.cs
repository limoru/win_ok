using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Automation.Core.Diagnostics;
using Kes.Tasks;

namespace Kes.Gui.ViewModels;

/// <summary>
/// 「存储数据收集完成」页面的存档记录：任务发来的 archive-record 记录（每次进入页面一行 JSON）写到
/// logs\archives\archives-yyyyMMdd.jsonl，不进 technical.log / runtime.log / 主窗口日志列表；
/// 页面截图由 <see cref="ArchiveScreenshots"/> 存到 diagnostics\archives\（启动时删 30 天前的截图）。
/// </summary>
public sealed partial class MainWindowViewModel
{
    private ArchiveScreenshotStore? _archiveScreenshots;

    /// <summary>存档页截图（每个会话共用一个）。</summary>
    public ArchiveScreenshotStore ArchiveScreenshots => _archiveScreenshots ??= CreateArchiveScreenshotStore();

    private ArchiveScreenshotStore CreateArchiveScreenshotStore()
    {
        var store = new ArchiveScreenshotStore(Path.Combine(GetDiagnosticsDirectory(), ArchiveScreenshotStore.DirectoryName));
        store.SaveFailed += (path, exception) => PostArchiveLog($"存档页截图保存失败：{path} · {exception.Message}", "warning");
        return store;
    }

    /// <summary>任务发来的一条存档记录（UI 线程）：按记录里的时间分日写入。</summary>
    private void WriteArchiveRecord(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var recordDate = BranchCollectFiles.ResolveRecordDate(line, DateTime.Today);
        _logWriter.TryEnqueueInSubdirectory(
            ArchiveRecordFiles.DirectoryName,
            ArchiveRecordFiles.GetFileName(recordDate),
            line);
    }

    /// <summary>InitializeAsync 里调用：后台删除过期的存档页截图。</summary>
    private void StartArchiveScreenshotMaintenance()
    {
        var store = ArchiveScreenshots;
        _ = Task.Run(() =>
        {
            try
            {
                store.Maintain(DateTime.Now);
            }
            catch (Exception exception)
            {
                // 清理失败只影响磁盘占用；下次启动再试。
                Debug.WriteLine($"Archive screenshot maintenance failed: {exception.Message}");
            }
        });
    }

    private void PostArchiveLog(string message, string tag)
    {
        if (_dispatcher.CheckAccess())
        {
            AppendLog("diagnostics", message, tag);
            return;
        }

        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => AppendLog("diagnostics", message, tag)));
        }
    }

    private static bool IsArchiveRecord(string? tag)
        => string.Equals(tag, ChaosModeTask.ArchiveRecordLogTag, StringComparison.Ordinal);
}
