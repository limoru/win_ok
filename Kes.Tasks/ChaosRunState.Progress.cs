using Automation.Core.Frames;

namespace Kes.Tasks;

/// <summary>
/// 进度、卡住检测与零散页面（批次 A）用到的单局状态。
/// </summary>
public sealed partial class ChaosRunState
{
    // ---- #64 赛季卡厄思初始页面：再次观测防卡死（Python task._season_observe_*）----
    // reset_all_status / reset_mission_status 会清，reset_layer_status 不碰（见 ResetLayer）。

    /// <summary>Python <c>_season_observe_clicked</c>：本轮刷新里已经点过「再次观测」。</summary>
    public bool SeasonObserveClicked { get; set; }

    /// <summary>Python <c>_season_observe_last_sig</c>：上次点击时的（pt, pt 区域文字）。</summary>
    public string? SeasonObserveLastSignature { get; set; }

    /// <summary>Python <c>_season_observe_unchanged_count</c>：连续点击后签名不变的次数。</summary>
    public int SeasonObserveUnchangedCount { get; set; }

    /// <summary>Python <c>_season_observe_exhausted</c>：已判定赛季货币用尽，不再刷新。</summary>
    public bool SeasonObserveExhausted { get; set; }

    // ---- #37 存储数据收集完成（Python node_status['storage_delete_clicked']）----

    /// <summary>上次点垃圾桶的时间；离开页面或任何一种重置都会清掉（node_status 重建时这个键会丢）。</summary>
    public DateTimeOffset? StorageDeleteClickedAt { get; set; }

    // ---- #70 创伤中心：C# 把 Python 同一帧内的「点战员 → 等 0.5 秒 → OCR 旅行券」拆成两帧 ----

    /// <summary>已点开恢复中的战员、下一帧要读旅行券并选择治疗方式的时间点。</summary>
    public DateTimeOffset? TraumaCenterMemberClickedAt { get; set; }

    // ---- 任务级状态（Python 挂在 task 上、任何 reset_* 都不清的属性）----

    /// <summary>
    /// 画面卡住检测（Python <c>is_frame_stuck</c> 的 <c>_last_change_time</c> / <c>_prev_frame_gray</c>）。
    /// Python 只在第一次调用时初始化，之后任何重置都不清，这里同样不放进 ResetAll。
    /// </summary>
    internal ChaosFrameStuckTracker FrameStuck { get; } = new();

    /// <summary>
    /// 信息面板（Python <c>task.info</c>）。reset_* 不清它，值变了才写（_info_set_if_changed）。
    /// </summary>
    internal ChaosStatusPanel StatusPanel { get; } = new();

    /// <summary>
    /// 「达到轮数自动停止」的停止请求结果：null = 还没请求；true = 已被会话接受；false = 会话没有
    /// 停止接收器。对应 Python <c>task.disable()</c> 之后任务不再运行，属于任务级状态，
    /// 不随单局/单层重置；只请求一次，避免每帧重复请求和重复日志。
    /// </summary>
    internal bool? AutoStopRequestAccepted { get; set; }

    /// <summary>Python <c>_reset_season_observe_state</c>。</summary>
    public void ResetSeasonObserveState()
    {
        SeasonObserveClicked = false;
        SeasonObserveLastSignature = null;
        SeasonObserveUnchangedCount = 0;
        SeasonObserveExhausted = false;
    }

    /// <summary>ResetAll 调用：清掉本批次的单局状态（任务级状态除外）。</summary>
    private void ResetProgressState()
    {
        ResetSeasonObserveState();
        StorageDeleteClickedAt = null;
        TraumaCenterMemberClickedAt = null;
    }

    /// <summary>
    /// reset_layer_status 不碰 task 上的临时标记：_season_observe_* 和 _pending_shop_removal
    /// 都原样保留到下一层。ResetLayer 先取快照、ResetAll 之后再写回。
    /// </summary>
    private LayerPersistentProgress CaptureLayerPersistentProgress()
        => new(
            SeasonObserveClicked,
            SeasonObserveLastSignature,
            SeasonObserveUnchangedCount,
            SeasonObserveExhausted,
            PendingShopRemoval);

    private void RestoreLayerPersistentProgress(LayerPersistentProgress keep)
    {
        SeasonObserveClicked = keep.SeasonObserveClicked;
        SeasonObserveLastSignature = keep.SeasonObserveLastSignature;
        SeasonObserveUnchangedCount = keep.SeasonObserveUnchangedCount;
        SeasonObserveExhausted = keep.SeasonObserveExhausted;
        PendingShopRemoval = keep.PendingShopRemoval;
    }

    private readonly record struct LayerPersistentProgress(
        bool SeasonObserveClicked,
        string? SeasonObserveLastSignature,
        int SeasonObserveUnchangedCount,
        bool SeasonObserveExhausted,
        bool PendingShopRemoval);
}

/// <summary>
/// Python <c>is_frame_stuck</c>：画面缩到 1/4、转灰度，和上一帧逐像素比较，灰度差 ＞ 30 的像素
/// 占比 ≥ 8% 就算画面变化；距上次变化 ≥ 10 秒判定为卡住。
/// </summary>
/// <remarks>
/// 已有的 <c>FrameSignature</c>（64×36 采样）和 <c>MeasureRegionChange</c>（16×8 网格均值）都是
/// 「平均亮度差」，和 Python 的「变化像素占比」不是同一个量，阈值没法直接对应，所以这里按
/// Python 的算法单独实现。cv2.resize 的 INTER_LINEAR 在整数倍 1/4 缩小时等于取每个 4×4 块中间
/// 2×2 像素的平均，这里照此计算。
/// </remarks>
internal sealed class ChaosFrameStuckTracker
{
    /// <summary>Python handle_stuck_log 传入的 stuck_threshold_seconds。</summary>
    public static readonly TimeSpan StuckThreshold = TimeSpan.FromSeconds(10);

    /// <summary>Python change_threshold 默认值。</summary>
    public const double ChangeRatioThreshold = 0.08;

    /// <summary>Python cv2.threshold(diff, 30, ...)。</summary>
    public const int PixelDifferenceThreshold = 30;

    private byte[]? _previousGray;
    private int _previousWidth;
    private int _previousHeight;

    /// <summary>Python <c>_last_change_time</c>；还没观察过任何一帧时为 null。</summary>
    public DateTimeOffset? LastChangeAt { get; private set; }

    /// <summary>最近一次观察的时间。</summary>
    public DateTimeOffset LastObservedAt { get; private set; }

    /// <summary>最近一次观察的变化像素占比；没有可比较的上一帧时为 null。</summary>
    public double? LastChangeRatio { get; private set; }

    /// <summary>最近一次观察的结论：画面已经连续 10 秒几乎不变。</summary>
    public bool IsStuck { get; private set; }

    /// <summary>
    /// Python 处理器里直接写 <c>task._last_change_time = time.time()</c>（例如面具卡牌页长按检测、
    /// 刷新、跳过之后），避免自己花掉的时间被当成画面卡住。
    /// </summary>
    public void MarkChanged(DateTimeOffset now) => LastChangeAt = now;

    /// <summary>Python <c>int(time.time() - task._last_change_time)</c>。</summary>
    public int StuckSeconds
        => LastChangeAt is { } changedAt
            ? (int)Math.Max(0, (LastObservedAt - changedAt).TotalSeconds)
            : 0;

    /// <summary>
    /// 每帧调用一次，返回本帧是否判定为卡住（Python is_frame_stuck 的返回值）。
    /// <paramref name="now"/> 对应 Python 的 time.time()（处理这一帧时的当前时间）。
    /// </summary>
    public bool Observe(BgraFrame? frame, DateTimeOffset now)
    {
        if (LastChangeAt is null)
        {
            // 第一次调用：_last_change_time = 现在，_prev_frame_gray = 空。
            LastChangeAt = now;
            _previousGray = null;
        }

        LastObservedAt = now;
        if (frame is null || frame.Width < 4 || frame.Height < 4)
        {
            // Python：本帧没有画面时直接返回 False，不更新任何状态。
            LastChangeRatio = null;
            IsStuck = false;
            return false;
        }

        var width = frame.Width / 4;
        var height = frame.Height / 4;
        var gray = DownscaleGray(frame, width, height);
        LastChangeRatio = null;
        if (_previousGray is not null
            && _previousWidth == width
            && _previousHeight == height)
        {
            var changed = 0;
            for (var index = 0; index < gray.Length; index++)
            {
                if (Math.Abs(gray[index] - _previousGray[index]) > PixelDifferenceThreshold)
                {
                    changed++;
                }
            }

            var ratio = (double)changed / gray.Length;
            LastChangeRatio = ratio;
            if (ratio >= ChangeRatioThreshold)
            {
                LastChangeAt = now;
            }
        }

        _previousGray = gray;
        _previousWidth = width;
        _previousHeight = height;
        IsStuck = now - LastChangeAt!.Value >= StuckThreshold;
        return IsStuck;
    }

    private static byte[] DownscaleGray(BgraFrame frame, int width, int height)
    {
        var gray = new byte[width * height];
        var pixels = frame.Pixels;
        var stride = frame.Stride;
        for (var y = 0; y < height; y++)
        {
            var row1 = Math.Min(frame.Height - 1, (y * 4) + 1) * stride;
            var row2 = Math.Min(frame.Height - 1, (y * 4) + 2) * stride;
            for (var x = 0; x < width; x++)
            {
                var column1 = Math.Min(frame.Width - 1, (x * 4) + 1) * 4;
                var column2 = Math.Min(frame.Width - 1, (x * 4) + 2) * 4;
                var blue = (pixels[row1 + column1] + pixels[row1 + column2]
                            + pixels[row2 + column1] + pixels[row2 + column2]) / 4.0;
                var green = (pixels[row1 + column1 + 1] + pixels[row1 + column2 + 1]
                             + pixels[row2 + column1 + 1] + pixels[row2 + column2 + 1]) / 4.0;
                var red = (pixels[row1 + column1 + 2] + pixels[row1 + column2 + 2]
                           + pixels[row2 + column1 + 2] + pixels[row2 + column2 + 2]) / 4.0;
                gray[(y * width) + x] = (byte)Math.Clamp(
                    Math.Round((0.299 * red) + (0.587 * green) + (0.114 * blue)),
                    0,
                    255);
            }
        }

        return gray;
    }
}

/// <summary>
/// Python <c>task.info</c> 信息面板：按写入顺序保存「键 → 显示值」。
/// </summary>
internal sealed class ChaosStatusPanel
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    public IReadOnlyList<string> Keys => _order;

    public bool TryGetValue(string key, out string value)
    {
        if (_values.TryGetValue(key, out var stored))
        {
            value = stored;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public string? this[string key] => _values.TryGetValue(key, out var value) ? value : null;

    /// <summary>Python <c>_info_set_if_changed</c>：已有这个键且值相同就不写，返回是否写入。</summary>
    public bool SetIfChanged(string key, string value)
    {
        if (_values.TryGetValue(key, out var existing)
            && string.Equals(existing, value, StringComparison.Ordinal))
        {
            return false;
        }

        Set(key, value);
        return true;
    }

    /// <summary>Python <c>task.info_set</c>：不比较，直接写。</summary>
    public void Set(string key, string value)
    {
        if (!_values.ContainsKey(key))
        {
            _order.Add(key);
        }

        _values[key] = value;
    }
}
