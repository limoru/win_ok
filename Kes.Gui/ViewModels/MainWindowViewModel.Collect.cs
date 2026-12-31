using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Automation.Core.Diagnostics;
using Kes.Tasks;
using Kes.Tasks.Configuration;

namespace Kes.Gui.ViewModels;

/// <summary>
/// 「开发测试」页「分支预测数据采集」：把任务发来的 collect 记录写到 logs\collect\collect-yyyyMMdd.jsonl，
/// 启动时（以及跨天后第一次写入时）压缩今天之前的文件、删除 30 天前的文件，显示采集状态，导出 zip。
/// collect 记录不进 technical.log / runtime.log，也不进主窗口日志列表。
/// </summary>
public sealed partial class MainWindowViewModel
{
    // 属性而不是静态字段：分部类各文件里静态字段的初始化顺序不确定，RuntimeLogDirectory 可能还没赋值。
    private static string CollectLogDirectory => Path.Combine(RuntimeLogDirectory, BranchCollectFiles.DirectoryName);

    /// <summary>状态文字最多每 5 秒刷新一次（不随每条记录刷新）。</summary>
    private static readonly TimeSpan CollectStatusInterval = TimeSpan.FromSeconds(5);

    private DispatcherTimer? _collectStatusTimer;
    private bool _isBranchCollectEnabled = true;
    private long _collectTodayFrames;
    private DateTime _collectCounterDate = DateTime.MinValue;
    private DateTime _collectMaintainedDate = DateTime.MinValue;
    private int _collectStatusDirty = 1;
    private int _collectStatusRefreshing;
    private string _collectStatusText = "正在统计已有的采集数据…";
    private string _collectExportStatusText = "连续跑几天后点「导出采集数据」，把生成的 zip 发回来。";
    private string? _lastCollectExportPath;

    public AppPreferencesStore AppPreferences { get; } = new(AppPreferencesStore.GetDefaultFilePath());

    /// <summary>
    /// 等待过程截图（diagnostics\collect-frames，所有会话共用）：跟「采集分支预测数据」开关一起开关，
    /// 总量上限 300 MB；缩小、写盘都在它自己的后台线程。
    /// </summary>
    public BranchCollectFrameStore CollectFrames { get; private set; } = null!;

    public RelayCommand OpenCollectFolderCommand { get; private set; } = null!;
    public AsyncRelayCommand ExportCollectDataCommand { get; private set; } = null!;
    public RelayCommand OpenCollectExportFolderCommand { get; private set; } = null!;

    public string CollectOutputDirectory => CollectLogDirectory;

    /// <summary>「采集分支预测数据」开关（默认开，保存在 app-preferences.json）。关闭时界面不写 collect 文件。</summary>
    public bool IsBranchCollectEnabled
    {
        get => _isBranchCollectEnabled;
        set
        {
            if (!SetProperty(ref _isBranchCollectEnabled, value))
            {
                return;
            }

            CollectFrames.IsEnabled = value;
            try
            {
                AppPreferences.Save(AppPreferences.Current with { CollectBranchPredictionData = value });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppendLog("developer", $"采集开关保存失败（本次运行仍按新设置）：{exception.Message}", "warning");
            }

            MarkCollectStatusDirty();
            _ = RefreshCollectStatusAsync();
        }
    }

    public string CollectStatusText
    {
        get => _collectStatusText;
        private set => SetProperty(ref _collectStatusText, value);
    }

    public string CollectExportStatusText
    {
        get => _collectExportStatusText;
        private set => SetProperty(ref _collectExportStatusText, value);
    }

    public bool HasCollectExport => _lastCollectExportPath is not null;

    /// <summary>构造函数里调用：读开关、建命令和状态刷新计时器。</summary>
    private void InitializeBranchCollect()
    {
        OpenCollectFolderCommand = new RelayCommand(OpenCollectFolder);
        // AsyncRelayCommand 在打包期间自动禁用按钮，不会重复导出。
        ExportCollectDataCommand = new AsyncRelayCommand(ExportCollectDataAsync);
        OpenCollectExportFolderCommand = new RelayCommand(OpenCollectExportFolder, () => HasCollectExport);
        AppPreferences.Load();
        InitializeOcrBackend();
        _isBranchCollectEnabled = AppPreferences.Current.CollectBranchPredictionData;
        CollectFrames = new BranchCollectFrameStore(
            Path.Combine(GetDiagnosticsDirectory(), BranchCollectFrameStore.DirectoryName))
        {
            IsEnabled = _isBranchCollectEnabled
        };
        CollectFrames.LimitReached += message => PostArchiveLog(message, "warning");
        CollectFrames.SaveFailed += (path, exception) =>
            PostArchiveLog($"等待过程截图保存失败（5 分钟内不再提示）：{path} · {exception.Message}", "warning");
        _collectStatusTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = CollectStatusInterval
        };
        _collectStatusTimer.Tick += (_, _) =>
        {
            if (Interlocked.Exchange(ref _collectStatusDirty, 0) != 0)
            {
                _ = RefreshCollectStatusAsync();
            }
        };
        _collectStatusTimer.Start();
    }

    /// <summary>InitializeAsync 里调用：后台整理采集目录、数今天已有的帧记录，然后刷新状态。</summary>
    private async Task StartBranchCollectMaintenanceAsync()
    {
        var today = DateTime.Today;
        _collectMaintainedDate = today;
        _collectCounterDate = today;
        try
        {
            var existing = await Task.Run(() =>
            {
                RunCollectMaintenance(today);
                return BranchCollectFiles.CountFrameRecords(
                    Path.Combine(CollectLogDirectory, BranchCollectFiles.GetFileName(today)));
            });
            Interlocked.Add(ref _collectTodayFrames, existing);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppendLog("developer", $"统计采集数据失败：{exception.Message}", "debug");
        }

        await RefreshCollectStatusAsync();
    }

    /// <summary>任务发来的一条 collect 记录（UI 线程）。关闭采集时丢弃。</summary>
    private void WriteCollectRecord(string line)
    {
        if (!_isBranchCollectEnabled || string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var today = DateTime.Today;
        if (today != _collectMaintainedDate)
        {
            // 跨天后第一次写入：压缩昨天及以前的文件、删过期文件，放到后台做。
            _collectMaintainedDate = today;
            _ = Task.Run(() => RunCollectMaintenance(today));
        }

        if (today != _collectCounterDate)
        {
            _collectCounterDate = today;
            Interlocked.Exchange(ref _collectTodayFrames, 0);
        }

        var recordDate = BranchCollectFiles.ResolveRecordDate(line, today);
        if (_logWriter.TryEnqueueInSubdirectory(
                BranchCollectFiles.DirectoryName,
                BranchCollectFiles.GetFileName(recordDate),
                line)
            && recordDate == today
            && BranchCollectFiles.IsFrameRecord(line))
        {
            Interlocked.Increment(ref _collectTodayFrames);
        }

        MarkCollectStatusDirty();
    }

    private static void RunCollectMaintenance(DateTime today)
    {
        try
        {
            BranchCollectFiles.Maintain(CollectLogDirectory, today);
        }
        catch (Exception exception)
        {
            // 整理失败只影响磁盘占用，不影响采集和运行；下次启动再试。
            Debug.WriteLine($"Collect maintenance failed: {exception.Message}");
        }
    }

    private void MarkCollectStatusDirty() => Interlocked.Exchange(ref _collectStatusDirty, 1);

    private async Task RefreshCollectStatusAsync()
    {
        if (Interlocked.Exchange(ref _collectStatusRefreshing, 1) != 0)
        {
            MarkCollectStatusDirty();
            return;
        }

        try
        {
            var stats = await Task.Run(() => BranchCollectFiles.ScanStorage(CollectLogDirectory));
            CollectStatusText = BranchCollectFiles.FormatStatus(
                _isBranchCollectEnabled,
                Interlocked.Read(ref _collectTodayFrames),
                stats);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CollectStatusText = $"无法读取采集目录：{exception.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _collectStatusRefreshing, 0);
        }
    }

    private void OpenCollectFolder()
    {
        try
        {
            Directory.CreateDirectory(CollectLogDirectory);
            Process.Start(new ProcessStartInfo(CollectLogDirectory)
            {
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            CollectExportStatusText = $"无法打开采集目录：{exception.Message}";
        }
    }

    private async Task ExportCollectDataAsync()
    {
        CollectExportStatusText = "正在打包采集数据，数据多时需要几十秒…";
        try
        {
            var logsDirectory = RuntimeLogDirectory;
            var frameSamplesDirectory = FrameSamples.OutputDirectory;
            var collectFramesDirectory = CollectFrames.Directory;
            var zipPath = Path.Combine(
                GetDiagnosticsDirectory(),
                BranchCollectExport.GetExportFileName(DateTime.Now));
            var (entries, totalBytes) = await Task.Run(() =>
            {
                var planned = BranchCollectExport.PlanEntries(logsDirectory, frameSamplesDirectory, collectFramesDirectory);
                return (planned, BranchCollectExport.TotalBytes(planned));
            });
            CollectExportStatusText = BranchCollectExport.FormatPacking(totalBytes, entries.Count);
            var result = await Task.Run(() => BranchCollectExport.WriteZip(entries, zipPath));
            _lastCollectExportPath = result.ZipPath;
            OnPropertyChanged(nameof(HasCollectExport));
            OpenCollectExportFolderCommand.RaiseCanExecuteChanged();
            CollectExportStatusText = BranchCollectExport.FormatResult(result);
            AppendLog("diagnostics", $"采集数据已导出：{result.ZipPath}");
        }
        catch (Exception exception)
        {
            CollectExportStatusText = $"导出失败：{exception.Message}";
            AppendLog("diagnostics", $"采集数据导出失败：{exception.Message}", "warning");
        }
    }

    private void OpenCollectExportFolder()
    {
        var path = _lastCollectExportPath;
        if (path is null)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            var directory = Path.GetDirectoryName(path) ?? GetDiagnosticsDirectory();
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory)
            {
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            CollectExportStatusText = $"无法打开导出目录：{exception.Message}";
        }
    }

    private void StopBranchCollectTimer() => _collectStatusTimer?.Stop();

    /// <summary>退出时调用：已排队的等待过程截图最多再写 2 秒。</summary>
    private void DisposeCollectFrames() => CollectFrames?.Dispose();

    private static bool IsCollectRecord(string? tag)
        => string.Equals(tag, ChaosModeTask.CollectLogTag, StringComparison.Ordinal);
}
