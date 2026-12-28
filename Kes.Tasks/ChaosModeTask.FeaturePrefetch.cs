using System.Diagnostics;
using Automation.Core.Dispatching;
using Automation.Core.Vision;

namespace Kes.Tasks;

// 路由前并行预取模板匹配。
//
// 每帧路由（FrameRouter.ResolveCandidates）按优先级串行求值全部路由条件，其中 24–30 次 FindFeatures
// 几乎占满路由耗时，而 OpenCV MatchTemplate 是单线程的。这里记下路由条件求值期间发出的查询键
// （特征名、区域、阈值、尺度），下一帧在路由之前把最近几轮出现过的键并行算好，放进本帧
// ChaosModeFrameClassification 的暂存区；随后照常串行求值路由条件，第一次查询某个键时直接取用。
//
// 结果不变的依据：
// - 预取与 FindFeatures 调用同一个 ComputeFeatures（同一帧、同一参数）；只对实现了
//   IConcurrentFeatureMatcher 的匹配器（确定性、可并发）启用，测试替身保持原来的串行调用。
// - 路由顺序、优先级、谓词和处理器都不变；没被查询的预取结果不会被任何代码看到。
// - 运行时模板（目标主战员头像、刻印角标）在处理器里注册。注册会让匹配器的 TemplateRevision 变化，
//   读取暂存结果时版本号与预取前不同就整批作废、照常串行计算，所以「同一帧先预取、后注册」时
//   注册之后的查询仍用新模板。
// - 预取只在 OCR 结束之后、路由之前运行，不与 OCR 同时跑。
public sealed partial class ChaosModeTask
{
    /// <summary>最多记住多少个查询键（超出时淘汰最久没出现的）。</summary>
    internal const int FeaturePrefetchKeyLimit = 64;

    /// <summary>一个键在最近这么多轮路由求值里都没出现就淘汰。</summary>
    internal const int FeaturePrefetchRecentRounds = 8;

    /// <summary>设为 0 / false / off 时关闭预取（诊断用，启动前设置）。</summary>
    internal const string FeaturePrefetchEnvironmentVariable = "KES_FEATURE_PREFETCH";

    /// <summary>预取并行度：物理核数左右，2–6。</summary>
    internal static int FeaturePrefetchParallelism { get; } =
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    private readonly FeaturePrefetchKeySet<FeatureQueryKey> _featurePrefetchKeys =
        new(FeaturePrefetchKeyLimit, FeaturePrefetchRecentRounds);

    /// <summary>
    /// 预取开关。默认开启（环境变量 <see cref="FeaturePrefetchEnvironmentVariable"/> 可关）；
    /// 匹配器不是 <see cref="IConcurrentFeatureMatcher"/> 时无论开关都不预取。
    /// </summary>
    internal bool FeaturePrefetchEnabled { get; set; } = IsFeaturePrefetchEnabledByEnvironment();

    /// <summary>最近一次路由阶段的预取统计；匹配器不支持或开关关闭时为 null。</summary>
    internal FeaturePrefetchStats? LastFeaturePrefetch { get; private set; }

    /// <summary>测试/诊断钩子：路由阶段起每次 FindFeatures 的键与结果（含处理器的查询）。</summary>
    internal Action<ChaosFeatureQueryTrace>? FeatureQueryObserver { get; set; }

    /// <summary>测试/诊断钩子：每帧路由结束、写入 page.Observation.RouteIds 之后调用。</summary>
    internal Action<ChaosRouteTrace>? RouteObserver { get; set; }

    internal static bool IsFeaturePrefetchEnabledByEnvironment()
    {
        var value = Environment.GetEnvironmentVariable(FeaturePrefetchEnvironmentVariable)?.Trim();
        return !(string.Equals(value, "0", StringComparison.Ordinal)
                 || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 帧路由：（可选）并行预取 → 串行求值全部路由条件（与 <c>_frameRouter.ResolveCandidates</c> 相同）→
    /// 记下这一轮的查询键供下一帧预取。只用于每帧的路由阶段；处理器里再次求值路由不经过这里。
    /// </summary>
    private IReadOnlyList<FrameRoute<ChaosModePage>> ResolveFrameRoutes(ChaosModePage page)
    {
        var classification = page.Classification;
        classification.Observer = FeatureQueryObserver;
        var matcher = FeaturePrefetchEnabled
            ? page.Context.FeatureMatcher as IConcurrentFeatureMatcher
            : null;
        if (matcher is null)
        {
            LastFeaturePrefetch = null;
            return _frameRouter.ResolveCandidates(page);
        }

        var started = Stopwatch.GetTimestamp();
        var keys = _featurePrefetchKeys.Snapshot();
        IReadOnlyList<(FeatureQueryKey Key, double ElapsedMs)> computed = keys.Count == 0
            ? []
            : classification.Prefetch(keys, matcher, FeaturePrefetchParallelism);
        var prefetchMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        foreach (var (key, elapsedMs) in computed)
        {
            _featurePrefetchKeys.RecordCost(key, elapsedMs);
        }

        classification.BeginRouteQueries();
        try
        {
            return _frameRouter.ResolveCandidates(page);
        }
        finally
        {
            var (queries, prefetchedUsed) = classification.EndRouteQueries();
            _featurePrefetchKeys.Remember(queries);
            LastFeaturePrefetch = new FeaturePrefetchStats(
                page.FrameSequence,
                keys.Count,
                computed.Count,
                prefetchedUsed,
                queries.Count,
                prefetchMs);
        }
    }
}

/// <summary>一帧路由阶段的预取统计。</summary>
/// <param name="FrameSequence">帧序号。</param>
/// <param name="Keys">预取前记住的键数（第一帧为 0）。</param>
/// <param name="Computed">实际并行算好的键数（本帧已缓存的、抛异常的不算）。</param>
/// <param name="UsedByRoutes">路由条件求值时直接取用了预取结果的键数。</param>
/// <param name="RouteQueries">路由条件求值期间查询的不同键数。</param>
/// <param name="PrefetchMs">预取耗时（毫秒，含在帧日志的 routeMs 里）。</param>
internal sealed record FeaturePrefetchStats(
    long FrameSequence,
    int Keys,
    int Computed,
    int UsedByRoutes,
    int RouteQueries,
    double PrefetchMs);

/// <summary>一次 FindFeatures：帧序号、键（特征|区域|阈值|尺度）、结果、是否取自预取。</summary>
internal readonly record struct ChaosFeatureQueryTrace(
    long FrameSequence,
    string Query,
    IReadOnlyList<FeatureBox> Result,
    bool Prefetched);

/// <summary>一帧路由的结果：page.Observation.RouteIds 与（帧总线路径的）消费者 id。</summary>
internal sealed record ChaosRouteTrace(
    long FrameSequence,
    IReadOnlyList<string> RouteIds,
    string? ConsumerId,
    FeaturePrefetchStats? Prefetch);

/// <summary>
/// 预取用的查询键集合：记住最近 <c>recentRounds</c> 轮路由求值里出现过的键，最多 <c>capacity</c> 个。
/// 超出上限时先淘汰最后一次出现最早的键（同一轮的按首次加入顺序，后加入的先淘汰）。
/// <see cref="Snapshot"/> 按上次预取耗时从长到短排（没测过的在最前），让并行领取时长任务先开始。
/// </summary>
internal sealed class FeaturePrefetchKeySet<TKey>
    where TKey : notnull
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = [];
    private readonly int _capacity;
    private readonly int _recentRounds;
    private long _round;
    private long _nextOrder;

    public FeaturePrefetchKeySet(int capacity, int recentRounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(recentRounds, 1);
        _capacity = capacity;
        _recentRounds = recentRounds;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public bool Contains(TKey key)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(key);
        }
    }

    /// <summary>当前要预取的键，按上次耗时从长到短（未知耗时最前），同耗时按加入顺序。</summary>
    public IReadOnlyList<TKey> Snapshot()
    {
        lock (_gate)
        {
            return _entries
                .OrderByDescending(pair => double.IsNaN(pair.Value.CostMs) ? double.PositiveInfinity : pair.Value.CostMs)
                .ThenBy(pair => pair.Value.Order)
                .Select(pair => pair.Key)
                .ToArray();
        }
    }

    /// <summary>记下一轮路由求值查询过的键，并淘汰过期/超限的键。</summary>
    public void Remember(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_gate)
        {
            _round++;
            foreach (var key in keys)
            {
                if (_entries.TryGetValue(key, out var entry))
                {
                    entry.LastSeenRound = _round;
                }
                else
                {
                    _entries[key] = new Entry { LastSeenRound = _round, Order = _nextOrder++, CostMs = double.NaN };
                }
            }

            var expired = _entries
                .Where(pair => _round - pair.Value.LastSeenRound >= _recentRounds)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var key in expired)
            {
                _entries.Remove(key);
            }

            if (_entries.Count > _capacity)
            {
                var overflow = _entries
                    .OrderBy(pair => pair.Value.LastSeenRound)
                    .ThenByDescending(pair => pair.Value.Order)
                    .Take(_entries.Count - _capacity)
                    .Select(pair => pair.Key)
                    .ToArray();
                foreach (var key in overflow)
                {
                    _entries.Remove(key);
                }
            }
        }
    }

    /// <summary>记下一个键最近一次预取的耗时（键已被淘汰时忽略）。</summary>
    public void RecordCost(TKey key, double elapsedMs)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                entry.CostMs = elapsedMs;
            }
        }
    }

    private sealed class Entry
    {
        public long LastSeenRound { get; set; }
        public long Order { get; init; }
        public double CostMs { get; set; }
    }
}
