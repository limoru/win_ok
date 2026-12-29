using System.Globalization;
using System.Threading.Channels;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;

namespace Automation.Core.Diagnostics;

/// <summary>一次等待里要存的一张画面：序号（0 = 决策帧，之后按拍摄顺序）、距输入的毫秒数、整帧画面。</summary>
public sealed record BranchCollectFrameShot(int Index, long Milliseconds, BgraFrame Frame);

/// <summary>一次等待的全部画面（决策帧 + 每张轮询帧 + 最后拿去做决策的帧）。</summary>
public sealed record BranchCollectFrameBatch(
    string SessionId,
    string RunId,
    DateTimeOffset InputAt,
    string? Route,
    string Action,
    long Sequence,
    IReadOnlyList<BranchCollectFrameShot> Shots);

public enum BranchCollectFrameEnqueueStatus
{
    Queued,
    Disabled,
    LimitReached,
    QueueFull
}

/// <summary>入队结果：排进队列时带上写进 settle 记录的路径前缀。</summary>
public readonly record struct BranchCollectFrameEnqueueResult(
    BranchCollectFrameEnqueueStatus Status,
    string? RelativeStem);

/// <summary>
/// 分支预测采集的等待过程截图（任务侧接口）。<see cref="TryEnqueue"/> 只把画面引用放进后台队列、立即返回，
/// 缩小、编码、写盘都在后台线程；队列满了就丢。测试和没有界面时为 null。
/// </summary>
public interface IBranchCollectFrameSink
{
    /// <summary>开关打开、没超过总量上限：任务据此决定这次等待要不要留着轮询帧。</summary>
    bool IsAccepting { get; }

    BranchCollectFrameEnqueueResult TryEnqueue(BranchCollectFrameBatch batch);
}

/// <summary>
/// 把等待过程截图存到 <c>diagnostics\collect-frames\yyyyMMdd\&lt;route&gt;__&lt;动作&gt;\&lt;seq&gt;-&lt;序号&gt;-&lt;ms&gt;.png</c>：
/// 缩小到宽 <see cref="ImageWidth"/>（1600×900 → 960×540）的 8 位灰度 PNG（每张约 0.2–0.35 MB）。
/// 日期取输入时间的本地日期；序号 0 是决策帧（ms 写 0，它在输入之前拍），之后是每张轮询帧和最后的决策帧，
/// ms 是那一帧开始拍摄时距输入完成的毫秒数。同一目录里 seq 已经用过（另一次运行）时写成 <c>&lt;seq&gt;_2</c>…。
/// 目录总量超过 <see cref="MaxBytes"/> 后不再存（触发一次 <see cref="LimitReached"/>）。
/// </summary>
public sealed class BranchCollectFrameStore : IBranchCollectFrameSink, IDisposable
{
    public const string DirectoryName = "collect-frames";
    public const string DefaultRelativePrefix = "diagnostics/collect-frames";
    public const long DefaultMaxBytes = 300L * 1024 * 1024;

    /// <summary>
    /// 后台队列最多排几批。一批最多 12 张整帧（任务侧 MaxShotsPerWait），1600×900 每张 5.8 MB，
    /// 两批最多约 140 MB 的引用；一批写完要 0.1–0.4 s，点击间隔通常 1 s 以上，平常队列里最多一批。
    /// </summary>
    public const int DefaultQueueCapacity = 2;

    /// <summary>存图宽度（像素）；高度按原画面比例。原画面更窄时不放大。</summary>
    public const int ImageWidth = 960;

    /// <summary>目录名里 route / 动作各自最多保留的字符数（路径不要太长）。</summary>
    public const int MaxNamePartLength = 40;

    private static readonly TimeSpan FailureEventInterval = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly HashSet<string> _reservedStems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<PendingBatch> _queue;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    private readonly ManualResetEventSlim _idle = new(true);
    private int _pending;
    private int _enabled;
    private int _limitReached;
    private int _limitReported;
    private int _disposed;
    private int _dropped;
    private int _failures;
    private long _storedBytes;
    private long _lastFailureEventTicks;

    public BranchCollectFrameStore(
        string directory,
        long maxBytes = DefaultMaxBytes,
        int queueCapacity = DefaultQueueCapacity,
        string relativePrefix = DefaultRelativePrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        if (queueCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        }

        Directory = Path.GetFullPath(directory);
        MaxBytes = maxBytes;
        RelativePrefix = relativePrefix.TrimEnd('/', '\\');
        _queue = Channel.CreateBounded<PendingBatch>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _worker = Task.Run(ProcessQueueAsync);
    }

    public string Directory { get; }
    public long MaxBytes { get; }
    public string RelativePrefix { get; }

    /// <summary>与「采集分支预测数据」开关同步；关闭时不收新的画面（已经排队的仍会写完）。</summary>
    public bool IsEnabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set => Volatile.Write(ref _enabled, value ? 1 : 0);
    }

    public bool IsAccepting
        => IsEnabled && Volatile.Read(ref _limitReached) == 0 && Volatile.Read(ref _disposed) == 0;

    /// <summary>目录里已有 + 本次写入的 PNG 字节数（启动后第一次写入前扫描一次已有文件）。</summary>
    public long StoredBytes => Interlocked.Read(ref _storedBytes);

    /// <summary>队列满被丢掉的批次数。</summary>
    public int DroppedBatches => Volatile.Read(ref _dropped);

    /// <summary>超过总量上限（只触发一次）。参数是给用户看的提示。在线程池线程上触发。</summary>
    public event Action<string>? LimitReached;

    /// <summary>写盘失败（文件路径、异常）；最多每 5 分钟触发一次。在线程池线程上触发。</summary>
    public event Action<string, Exception>? SaveFailed;

    /// <summary>一个批次写完（路径前缀、写成的张数）。在线程池线程上触发。</summary>
    public event Action<string, int>? BatchSaved;

    /// <summary><c>&lt;route&gt;__&lt;动作&gt;</c>：非法文件名字符和空白换成 <c>-</c>，各截到 <see cref="MaxNamePartLength"/> 字符。</summary>
    public static string GetActionDirectoryName(string? route, string? action)
        => SanitizePart(route, "none") + "__" + SanitizePart(action, "input");

    public static string GetFileName(string stem, int index, long milliseconds)
        => string.Create(CultureInfo.InvariantCulture, $"{stem}-{index}-{milliseconds}.png");

    public static string GetDayDirectoryName(DateTimeOffset inputAt)
        => inputAt.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public BranchCollectFrameEnqueueResult TryEnqueue(BranchCollectFrameBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (Volatile.Read(ref _disposed) != 0 || !IsEnabled)
        {
            return new BranchCollectFrameEnqueueResult(BranchCollectFrameEnqueueStatus.Disabled, null);
        }

        if (Volatile.Read(ref _limitReached) != 0)
        {
            return new BranchCollectFrameEnqueueResult(BranchCollectFrameEnqueueStatus.LimitReached, null);
        }

        if (batch.Shots.Count == 0)
        {
            return new BranchCollectFrameEnqueueResult(BranchCollectFrameEnqueueStatus.Disabled, null);
        }

        var day = GetDayDirectoryName(batch.InputAt);
        var actionDirectory = GetActionDirectoryName(batch.Route, batch.Action);
        var directory = Path.Combine(Directory, day, actionDirectory);
        string stem;
        lock (_gate)
        {
            var baseStem = batch.Sequence.ToString(CultureInfo.InvariantCulture);
            stem = baseStem;
            for (var suffix = 2; IsStemTaken(directory, stem); suffix++)
            {
                stem = string.Create(CultureInfo.InvariantCulture, $"{baseStem}_{suffix}");
            }

            _reservedStems.Add(Path.Combine(directory, stem));
        }

        var relativeStem = $"{RelativePrefix}/{day}/{actionDirectory}/{stem}";
        var pending = new PendingBatch(batch, directory, stem, relativeStem);
        Interlocked.Increment(ref _pending);
        _idle.Reset();
        if (!_queue.Writer.TryWrite(pending))
        {
            Release(pending);
            Interlocked.Increment(ref _dropped);
            return new BranchCollectFrameEnqueueResult(BranchCollectFrameEnqueueStatus.QueueFull, null);
        }

        return new BranchCollectFrameEnqueueResult(BranchCollectFrameEnqueueStatus.Queued, relativeStem);
    }

    /// <summary>等队列里的批次都写完（测试用）。超时返回 false。</summary>
    public bool WaitForIdle(TimeSpan timeout) => _idle.Wait(timeout);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        try
        {
            _worker.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private bool IsStemTaken(string directory, string stem)
        => _reservedStems.Contains(Path.Combine(directory, stem))
           || File.Exists(Path.Combine(directory, GetFileName(stem, 0, 0)));

    private async Task ProcessQueueAsync()
    {
        var scanned = false;
        try
        {
            await foreach (var pending in _queue.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                try
                {
                    if (!scanned)
                    {
                        scanned = true;
                        Interlocked.Add(ref _storedBytes, ScanExistingBytes());
                        CheckLimit();
                    }

                    Write(pending);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    ReportFailure(pending.Directory, exception);
                }
                finally
                {
                    Release(pending);
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    private void Write(PendingBatch pending)
    {
        var written = 0;
        foreach (var shot in pending.Batch.Shots)
        {
            if (CheckLimit())
            {
                break;
            }

            var path = Path.Combine(pending.Directory, GetFileName(pending.Stem, shot.Index, shot.Milliseconds));
            var temporary = path + ".tmp";
            try
            {
                System.IO.Directory.CreateDirectory(pending.Directory);
                var gray = BranchCollectFrameImage.DownscaleToGray(shot.Frame, ImageWidth, out var width, out var height);
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }

                FramePngWriter.WriteGray8(temporary, width, height, gray);
                File.Move(temporary, path, overwrite: false);
                Interlocked.Add(ref _storedBytes, new FileInfo(path).Length);
                written++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                TryDelete(temporary);
                ReportFailure(path, exception);
            }
        }

        if (written > 0)
        {
            BatchSaved?.Invoke(pending.RelativeStem, written);
        }
    }

    /// <summary>超过上限时置位并触发一次 <see cref="LimitReached"/>。返回是否已超过。</summary>
    private bool CheckLimit()
    {
        if (Interlocked.Read(ref _storedBytes) < MaxBytes)
        {
            return Volatile.Read(ref _limitReached) != 0;
        }

        Volatile.Write(ref _limitReached, 1);
        if (Interlocked.Exchange(ref _limitReported, 1) == 0)
        {
            LimitReached?.Invoke(
                $"分支预测采集的等待过程截图已达上限 {BranchCollectFiles.FormatMegabytes(MaxBytes)}"
                + $"（{Directory}），不再保存截图（采集记录照常写）。导出后删掉这个目录即可重新开始保存。");
        }

        return true;
    }

    private long ScanExistingBytes()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return 0;
        }

        long bytes = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.png", SearchOption.AllDirectories))
        {
            try
            {
                bytes += new FileInfo(path).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 正被删除或占用：不计。
            }
        }

        return bytes;
    }

    private void Release(PendingBatch pending)
    {
        lock (_gate)
        {
            _reservedStems.Remove(Path.Combine(pending.Directory, pending.Stem));
        }

        if (Interlocked.Decrement(ref _pending) == 0)
        {
            _idle.Set();
        }
    }

    private void ReportFailure(string path, Exception exception)
    {
        Interlocked.Increment(ref _failures);
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastFailureEventTicks);
        if (last != 0 && now - last < (long)FailureEventInterval.TotalMilliseconds)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastFailureEventTicks, now, last) == last)
        {
            SaveFailed?.Invoke(path, exception);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理临时文件失败不影响下一张。
        }
    }

    private static string SanitizePart(string? value, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        var characters = text
            .Select(character => invalid.Contains(character) || char.IsWhiteSpace(character) ? '-' : character)
            .ToArray();
        var sanitized = new string(characters).Trim('-', '.');
        if (sanitized.Length > MaxNamePartLength)
        {
            sanitized = sanitized[..MaxNamePartLength].TrimEnd('-', '.');
        }

        return sanitized.Length == 0 ? fallback : sanitized;
    }

    private sealed record PendingBatch(BranchCollectFrameBatch Batch, string Directory, string Stem, string RelativeStem);
}

/// <summary>等待过程截图的缩小（面积平均）和灰度换算，纯计算，可单独测试。</summary>
public static class BranchCollectFrameImage
{
    /// <summary>
    /// 缩小到宽 <paramref name="maxWidth"/>（按比例算高；原图不比它宽时保持原尺寸）的 8 位灰度：
    /// 每个目标像素取它覆盖的源像素按面积加权平均，亮度 = (R×77 + G×150 + B×29) / 256（与 FrameSignature 相同）。
    /// </summary>
    public static byte[] DownscaleToGray(BgraFrame frame, int maxWidth, out int width, out int height)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            throw new ArgumentException("画面尺寸必须大于零。", nameof(frame));
        }

        if (maxWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWidth));
        }

        if (frame.Pixels.Length < checked(frame.Width * frame.Height * 4))
        {
            throw new ArgumentException("BGRA 像素数据长度不足。", nameof(frame));
        }

        width = Math.Min(maxWidth, frame.Width);
        height = Math.Max(1, (int)Math.Round(frame.Height * (double)width / frame.Width, MidpointRounding.AwayFromZero));
        var columns = BuildTaps(frame.Width, width);
        var rows = BuildTaps(frame.Height, height);
        var sourceRow = new float[frame.Width];
        var accumulator = new float[width];
        var gray = new byte[checked(width * height)];
        var pixels = frame.Pixels;
        var stride = frame.Stride;
        var cachedRow = -1;
        for (var ty = 0; ty < height; ty++)
        {
            Array.Clear(accumulator);
            foreach (var (sy, wy) in rows[ty])
            {
                if (sy != cachedRow)
                {
                    var offset = sy * stride;
                    for (var sx = 0; sx < frame.Width; sx++)
                    {
                        sourceRow[sx] = ((pixels[offset + 2] * 77) + (pixels[offset + 1] * 150) + (pixels[offset] * 29)) / 256f;
                        offset += 4;
                    }

                    cachedRow = sy;
                }

                for (var tx = 0; tx < width; tx++)
                {
                    var sum = 0f;
                    foreach (var (sx, wx) in columns[tx])
                    {
                        sum += sourceRow[sx] * wx;
                    }

                    accumulator[tx] += sum * wy;
                }
            }

            var target = ty * width;
            for (var tx = 0; tx < width; tx++)
            {
                gray[target + tx] = (byte)Math.Clamp((int)(accumulator[tx] + 0.5f), 0, 255);
            }
        }

        return gray;
    }

    /// <summary>每个目标格覆盖的源格和面积权重（权重和为 1）。</summary>
    private static (int Source, float Weight)[][] BuildTaps(int sourceLength, int targetLength)
    {
        var taps = new (int Source, float Weight)[targetLength][];
        var scale = sourceLength / (double)targetLength;
        for (var target = 0; target < targetLength; target++)
        {
            var start = target * scale;
            var end = Math.Min(sourceLength, (target + 1) * scale);
            var list = new List<(int Source, float Weight)>(3);
            for (var source = (int)Math.Floor(start); source < end && source < sourceLength; source++)
            {
                var overlap = Math.Min(end, source + 1) - Math.Max(start, source);
                if (overlap > 1e-9)
                {
                    list.Add((source, (float)(overlap / (end - start))));
                }
            }

            taps[target] = list.ToArray();
        }

        return taps;
    }
}
