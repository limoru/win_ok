using System.Collections.Concurrent;
using System.Diagnostics;
using Automation.Core.Arbitration;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>一次 <see cref="ChaosModeFrameClassification.FindFeatures"/> 的全部参数，也是每帧缓存的键。</summary>
    private readonly record struct FeatureQueryKey(
        string Name,
        RelativeRegion? Region,
        double? Threshold,
        FeatureScaleRange? Scales)
    {
        public override string ToString()
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var region = Region is { } r
                ? string.Create(culture, $"{r.Left:R},{r.Top:R},{r.Right:R},{r.Bottom:R}")
                : "-";
            var threshold = Threshold?.ToString("R", culture) ?? "-";
            var scales = Scales is { } s
                ? string.Create(culture, $"{s.Minimum:R}-{s.Maximum:R}/{s.Step:R}")
                : "-";
            return string.Join('|', Name, region, threshold, scales);
        }
    }

    private sealed class ChaosModeFrameClassification
    {
        private readonly ChaosModePage _page;
        private readonly Dictionary<FeatureQueryKey, IReadOnlyList<FeatureBox>> _features = [];

        // 路由前并行预取的结果（ChaosModeTask.FeaturePrefetch.cs）。第一次被查询时才移进 _features，
        // 读取时匹配器的模板版本号必须仍是预取前读到的值，否则整批作废、照常串行计算。
        private Dictionary<FeatureQueryKey, IReadOnlyList<FeatureBox>>? _prefetched;
        private IConcurrentFeatureMatcher? _prefetchMatcher;
        private long _prefetchRevision;
        private bool _prefetchAttempted;

        // 路由条件求值期间发出的查询键（含命中缓存的），供下一帧预取。
        private HashSet<FeatureQueryKey>? _routeQueries;
        private int _prefetchedUsedByRoutes;
        private readonly Dictionary<(double X, double Y), OcrTextLine?> _boxesAtPoint = [];
        private readonly Dictionary<RelativeRegion, IReadOnlyList<OcrTextLine>> _boxesByRegion = [];
        private IReadOnlyList<EventOption>? _eventOptions;
        private IReadOnlyList<RouteNode>? _routeNodes;
        private IReadOnlyList<ChaosCardInfo>? _cards;

        public ChaosModeFrameClassification(ChaosModePage page)
        {
            _page = page;
        }

        public OcrTextLine? FindBoxAtPoint(double relativeX, double relativeY)
        {
            var key = (relativeX, relativeY);
            if (_boxesAtPoint.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var result = FindBoxAtPointCore(relativeX, relativeY);
            _boxesAtPoint[key] = result;
            return result;
        }

        /// <summary>测试/诊断钩子：每次 FindFeatures 返回前调用（路由阶段开始时由任务挂上）。</summary>
        public Action<ChaosFeatureQueryTrace>? Observer { get; set; }

        public IReadOnlyList<FeatureBox> FindFeatures(
            string featureName,
            RelativeRegion? region = null,
            double? threshold = null,
            FeatureScaleRange? scales = null)
        {
            var key = new FeatureQueryKey(featureName, region, threshold, scales);
            _routeQueries?.Add(key);
            if (_features.TryGetValue(key, out var cached))
            {
                Observe(key, cached, prefetched: false);
                return cached;
            }

            if (TryTakePrefetched(key, out var prefetched))
            {
                _features[key] = prefetched;
                if (_routeQueries is not null)
                {
                    _prefetchedUsedByRoutes++;
                }

                Observe(key, prefetched, prefetched: true);
                return prefetched;
            }

            var matcher = _page.Context.FeatureMatcher;
            if (matcher is null)
            {
                _features[key] = [];
                Observe(key, _features[key], prefetched: false);
                return _features[key];
            }

            var result = ComputeFeatures(matcher, _page.Frame, key);
            _features[key] = result;
            Observe(key, result, prefetched: false);
            return result;
        }

        /// <summary>
        /// 路由前把 <paramref name="keys"/> 里本帧还没算过的查询用 <paramref name="parallelism"/> 个线程并行算好，
        /// 结果暂存，等第一次被 <see cref="FindFeatures"/> 查询时再取用。每帧只做一次。
        /// 调用参数与 <see cref="FindFeatures"/> 完全相同（同一个 <see cref="ComputeFeatures"/>），所以取用的结果与当场计算相同；
        /// 某个键抛异常就不暂存，留给串行路径照原样再算一次（异常照常抛出）。
        /// 返回实际算好的键和各自耗时（毫秒）。
        /// </summary>
        public IReadOnlyList<(FeatureQueryKey Key, double ElapsedMs)> Prefetch(
            IReadOnlyList<FeatureQueryKey> keys,
            IConcurrentFeatureMatcher matcher,
            int parallelism)
        {
            if (_prefetchAttempted || !ReferenceEquals(_page.Context.FeatureMatcher, matcher))
            {
                return [];
            }

            _prefetchAttempted = true;
            var pending = keys.Where(key => !_features.ContainsKey(key)).Distinct().ToArray();
            if (pending.Length == 0)
            {
                return [];
            }

            // 先读版本号再算：之后版本号变了（运行时注册了模板），这批结果全部作废。
            var revision = matcher.TemplateRevision;
            var frame = _page.Frame;
            var results = new IReadOnlyList<FeatureBox>?[pending.Length];
            var elapsed = new double[pending.Length];
            // NoBuffering：每个线程一次只取一个键，按传入顺序（耗时长的在前）领取，负载均衡。
            Parallel.ForEach(
                Partitioner.Create(Enumerable.Range(0, pending.Length), EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism) },
                index =>
                {
                    var started = Stopwatch.GetTimestamp();
                    try
                    {
                        results[index] = ComputeFeatures(matcher, frame, pending[index]);
                    }
                    catch (Exception)
                    {
                        results[index] = null;
                    }

                    elapsed[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                });

            var store = new Dictionary<FeatureQueryKey, IReadOnlyList<FeatureBox>>(pending.Length);
            var computed = new List<(FeatureQueryKey Key, double ElapsedMs)>(pending.Length);
            for (var index = 0; index < pending.Length; index++)
            {
                if (results[index] is { } result)
                {
                    store[pending[index]] = result;
                    computed.Add((pending[index], elapsed[index]));
                }
            }

            _prefetched = store;
            _prefetchMatcher = matcher;
            _prefetchRevision = revision;
            return computed;
        }

        /// <summary>开始记录路由条件求值期间的查询键。</summary>
        public void BeginRouteQueries()
        {
            _routeQueries = [];
            _prefetchedUsedByRoutes = 0;
        }

        /// <summary>结束记录，返回记录到的键和其中直接取用预取结果的个数。</summary>
        public (IReadOnlyCollection<FeatureQueryKey> Queries, int PrefetchedUsed) EndRouteQueries()
        {
            var queries = (IReadOnlyCollection<FeatureQueryKey>?)_routeQueries ?? [];
            _routeQueries = null;
            return (queries, _prefetchedUsedByRoutes);
        }

        private bool TryTakePrefetched(FeatureQueryKey key, out IReadOnlyList<FeatureBox> result)
        {
            result = [];
            if (_prefetched is null || _prefetched.Count == 0)
            {
                return false;
            }

            if (_prefetchMatcher is not { } matcher
                || !ReferenceEquals(_page.Context.FeatureMatcher, matcher)
                || matcher.TemplateRevision != _prefetchRevision)
            {
                // 预取之后注册了运行时模板：不预取时这些查询会用新模板算，所以剩下的全部作废。
                _prefetched = null;
                return false;
            }

            if (!_prefetched.Remove(key, out var found))
            {
                return false;
            }

            result = found;
            return true;
        }

        private void Observe(FeatureQueryKey key, IReadOnlyList<FeatureBox> result, bool prefetched)
            => Observer?.Invoke(new ChaosFeatureQueryTrace(_page.FrameSequence, key.ToString(), result, prefetched));

        /// <summary>FindFeatures 与预取共用的唯一一处匹配器调用。</summary>
        private static IReadOnlyList<FeatureBox> ComputeFeatures(
            IFeatureMatcher matcher,
            BgraFrame frame,
            FeatureQueryKey key)
        {
            var searchRegion = key.Region is null
                ? null
                : new FeatureSearchRegion(
                    key.Region.Value.Left,
                    key.Region.Value.Top,
                    key.Region.Value.Right,
                    key.Region.Value.Bottom);
            return (key.Scales is { } scaleRange
                    ? matcher.Find(frame, key.Name, searchRegion, key.Threshold, scaleRange)
                    : matcher.Find(frame, key.Name, searchRegion, key.Threshold))
                .ToArray();
        }

        public IReadOnlyList<OcrTextLine> FindOcrBoxes(RelativeRegion region)
        {
            if (_boxesByRegion.TryGetValue(region, out var cached))
            {
                return cached;
            }

            var result = _page.Recognized.Lines
                .Where(line => region.Contains(line, _page.Frame.Width, _page.Frame.Height))
                .ToArray();
            _boxesByRegion[region] = result;
            return result;
        }

        public IReadOnlyList<EventOption> EventOptions => _eventOptions ??= CreateEventOptions();

        public IReadOnlyList<RouteNode> RouteNodes => _routeNodes ??= CreateRouteNodes();

        public IReadOnlyList<ChaosCardInfo> Cards
        {
            get
            {
                if (_cards is not null)
                {
                    return _cards;
                }

                var matcher = _page.Context.FeatureMatcher;
                _cards = matcher is null
                    ? []
                    : ChaosCardRecognition
                        .Recognize(_page.Frame, _page.Recognized, matcher)
                        .ToArray();
                return _cards;
            }
        }

        private OcrTextLine? FindBoxAtPointCore(double relativeX, double relativeY)
        {
            if (_page.Frame.Width <= 0 || _page.Frame.Height <= 0)
            {
                return null;
            }

            var pixelX = relativeX * _page.Frame.Width;
            var pixelY = relativeY * _page.Frame.Height;
            OcrTextLine? best = null;
            foreach (var line in _page.Recognized.Lines)
            {
                var region = line.Region;
                if (pixelX < region.X
                    || pixelX > region.X + region.Width
                    || pixelY < region.Y
                    || pixelY > region.Y + region.Height)
                {
                    continue;
                }

                if (best is null
                    || (long)region.Width * region.Height
                       < (long)best.Region.Width * best.Region.Height)
                {
                    best = line;
                }
            }

            return best;
        }

        private IReadOnlyList<EventOption> CreateEventOptions()
        {
            // Python recognize_event_options (utils.py:687-697)：event1–event10，阈值见 EventOptionFeatureThresholds。
            var candidates = new List<EventFeature>();
            foreach (var (featureName, threshold) in EventOptionFeatureThresholds)
            {
                foreach (var box in FindFeatures(featureName, EventOptionsRegion, threshold))
                {
                    candidates.Add(new EventFeature(
                        featureName,
                        box.CenterX(_page.Frame.Width),
                        box.CenterY(_page.Frame.Height),
                        box.Confidence));
                }
            }

            var filtered = new List<EventFeature>(3);
            foreach (var candidate in candidates.OrderByDescending(item => item.Confidence))
            {
                if (filtered.Any(kept =>
                        Math.Sqrt(
                            Math.Pow(candidate.CenterX - kept.CenterX, 2)
                            + Math.Pow(candidate.CenterY - kept.CenterY, 2)) < 0.207))
                {
                    continue;
                }

                filtered.Add(candidate);
                if (filtered.Count >= 3)
                {
                    break;
                }
            }

            filtered.Sort((left, right) => left.CenterX.CompareTo(right.CenterX));
            var options = new List<EventOption>(filtered.Count);
            foreach (var candidate in filtered)
            {
                var descriptionRegion = new RelativeRegion(
                    Math.Clamp(candidate.CenterX - 0.119, 0, 1),
                    Math.Clamp(candidate.CenterY - 0.208, 0, 1),
                    Math.Clamp(candidate.CenterX + 0.122, 0, 1),
                    Math.Clamp(candidate.CenterY - 0.021, 0, 1));
                var description = RegionText(_page, descriptionRegion).Trim();
                // Python 只跳过空描述；C# 另跳过不含汉字的描述（有意差异：挡住底部 HUD 的拉丁字误识别）。
                if (description.Length == 0 || !ContainsCjk(description))
                {
                    continue;
                }

                var clickX = (descriptionRegion.Left + descriptionRegion.Right) / 2;
                var clickY = (descriptionRegion.Top + descriptionRegion.Bottom) / 2;
                options.Add(new EventOption(
                    candidate.FeatureName,
                    description,
                    candidate.CenterX,
                    candidate.CenterY,
                    new RelativePoint(clickX, clickY),
                    candidate.Confidence));
            }

            if (options.Count > 0)
            {
                // One screenshot state is enumerated once per frame; without this the same
                // option list is re-logged every frame the screen stays put.
                var stateKey = _page.Observation is null
                    ? string.Empty
                    : _page.Observation.StateKey.Value;
                if (_page.State.ShouldLogState("event-options", stateKey))
                {
                    _page.Context.LogInfo($"事件任务页面: 识别到{options.Count}个事件选项。");
                    foreach (var option in options)
                    {
                        _page.Context.LogInfo(
                            $"事件选项: 描述=「{option.Description}」，特征={option.FeatureName}，置信度={option.Confidence:0.0000}。");
                    }
                }
                else
                {
                    _page.Context.LogDebug(
                        $"事件页状态未变化（{options.Count} 个选项），跳过重复记录。");
                }
            }

            return options;
        }

        private IReadOnlyList<RouteNode> CreateRouteNodes()
        {
            var routeRegion = new RelativeRegion(0.656, 0.053, 0.977, 0.908);
            var nodes = new List<RouteNode>();
            foreach (var (featureName, nodeType) in new[]
                     {
                         ("safezone", "休息"),
                         ("enemy", "小怪"),
                         ("elite", "精英"),
                         ("event", "事件"),
                         ("settlement", "结算")
                     })
            {
                foreach (var box in FindFeatures(featureName, routeRegion))
                {
                    nodes.Add(new RouteNode(featureName, nodeType, box, []));
                }
            }

            return nodes;
        }
    }
}