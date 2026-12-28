using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

/// <summary>
/// 路由前并行预取模板匹配（ChaosModeTask.FeaturePrefetch.cs）：路由与处理器看到的 FindFeatures 结果、
/// 选中的路由、RouteIds、点击与日志都必须与不预取时完全相同。
/// </summary>
public sealed class ChaosFeaturePrefetchTests(ITestOutputHelper output)
{
    // ------------------------------------------------------------------ 键集合

    [Fact]
    public void KeySetStartsEmptyAndForgetsKeysNotSeenInTheLastRounds()
    {
        var keys = new FeaturePrefetchKeySet<string>(capacity: 64, recentRounds: 8);
        Assert.Empty(keys.Snapshot());

        keys.Remember(["a", "b"]);
        Assert.Equal(["a", "b"], keys.Snapshot());

        // "a" 每轮都出现；"b" 之后再也不出现：第 1 轮记下，第 2–8 轮仍保留（最近 8 轮），第 9 轮淘汰。
        for (var round = 2; round <= 8; round++)
        {
            keys.Remember(["a"]);
            Assert.True(keys.Contains("b"), $"round {round}");
        }

        keys.Remember(["a"]);
        Assert.False(keys.Contains("b"));
        Assert.True(keys.Contains("a"));
        Assert.Equal(1, keys.Count);
    }

    [Fact]
    public void KeySetIsCappedAndEvictsTheLongestUnseenKeysFirst()
    {
        var keys = new FeaturePrefetchKeySet<string>(capacity: 64, recentRounds: 8);
        keys.Remember(Enumerable.Range(0, 50).Select(index => $"old{index}"));
        keys.Remember(Enumerable.Range(0, 30).Select(index => $"new{index}"));

        Assert.Equal(64, keys.Count);
        // 本轮出现的 30 个全部保留；上一轮的 50 个只留 34 个，先加入的留下。
        Assert.All(Enumerable.Range(0, 30), index => Assert.True(keys.Contains($"new{index}")));
        Assert.All(Enumerable.Range(0, 34), index => Assert.True(keys.Contains($"old{index}")));
        Assert.All(Enumerable.Range(34, 16), index => Assert.False(keys.Contains($"old{index}")));

        // 一轮就超过上限：只留先出现的 64 个。
        var single = new FeaturePrefetchKeySet<string>(capacity: 64, recentRounds: 8);
        single.Remember(Enumerable.Range(0, 100).Select(index => $"k{index}"));
        Assert.Equal(64, single.Count);
        Assert.True(single.Contains("k63"));
        Assert.False(single.Contains("k64"));
        Assert.Equal(64, ChaosModeTask.FeaturePrefetchKeyLimit);
        Assert.Equal(8, ChaosModeTask.FeaturePrefetchRecentRounds);
    }

    [Fact]
    public void KeySetSnapshotPutsUnmeasuredAndSlowKeysFirst()
    {
        var keys = new FeaturePrefetchKeySet<string>(capacity: 64, recentRounds: 8);
        keys.Remember(["fast", "slow", "unknown", "medium"]);
        keys.RecordCost("fast", 2);
        keys.RecordCost("slow", 40);
        keys.RecordCost("medium", 10);
        keys.RecordCost("evicted", 99);

        Assert.Equal(["unknown", "slow", "medium", "fast"], keys.Snapshot());
        Assert.False(keys.Contains("evicted"));
    }

    [Fact]
    public void ParallelismFollowsProcessorCount()
    {
        Assert.Equal(
            Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
            ChaosModeTask.FeaturePrefetchParallelism);
    }

    [Fact]
    public void TemplateRevisionChangesOnlyWhenRuntimeTemplatesChange()
    {
        var matcher = new TemplateFeatureMatcher(FeatureTemplateCatalog.FromTemplates([]));
        Assert.IsAssignableFrom<IConcurrentFeatureMatcher>(matcher);
        Assert.Equal(0, matcher.TemplateRevision);

        var first = new RuntimeFeatureTemplate("target_member", 2, 2, Enumerable.Repeat((byte)10, 16).ToArray());
        matcher.RegisterRuntimeTemplate("target_member", first);
        Assert.Equal(1, matcher.TemplateRevision);

        // 同一张图重复注册：模板集合不变，版本号不变。
        matcher.RegisterRuntimeTemplate("target_member", first with { Pixels = first.Pixels.ToArray() });
        Assert.Equal(1, matcher.TemplateRevision);

        matcher.RegisterRuntimeTemplate(
            "target_member",
            new RuntimeFeatureTemplate("target_member", 2, 2, Enumerable.Repeat((byte)200, 16).ToArray()));
        Assert.Equal(2, matcher.TemplateRevision);
    }

    // ------------------------------------------------------------------ 任务：记录匹配器场景

    [Trait("Category", TestCategories.Slow)]
    [Fact]
    public async Task FirstFrameHasNoPrefetchAndLaterFramesPrefetchKeysSeenBefore()
    {
        var run = await RunScenarioAsync(prefetch: true, concurrentMatcher: true, frameBus: true);

        Assert.Equal(ScenarioPages.Length, run.Routes.Count);
        var first = run.Routes[0];
        Assert.NotNull(first.Prefetch);
        Assert.Equal(0, first.Prefetch!.Keys);
        Assert.Equal(0, first.Prefetch.Computed);
        Assert.Equal(0, first.Prefetch.UsedByRoutes);
        Assert.True(first.Prefetch.RouteQueries > 0);
        Assert.DoesNotContain(run.Queries, query => query.Frame == first.FrameSequence && query.Prefetched);
        // 第一帧没有预取调用：每个键只在被查询时调用一次，查询过的键都调用过。
        var firstFrameKeys = run.Queries
            .Where(query => query.Frame == first.FrameSequence)
            .Select(query => query.Query)
            .Distinct()
            .ToArray();
        var firstFrameCalls = run.CallsByFrame[first.FrameSequence].ToArray();
        Assert.Equal(firstFrameCalls.Length, firstFrameCalls.Distinct().Count());
        Assert.All(firstFrameKeys, key => Assert.Contains(key, firstFrameCalls));

        var second = run.Routes[1];
        Assert.NotNull(second.Prefetch);
        Assert.Equal(first.Prefetch.RouteQueries, second.Prefetch!.Keys);
        Assert.True(second.Prefetch.Computed > 0);
        Assert.True(second.Prefetch.UsedByRoutes > 0);
        var prefetchedInSecond = run.Queries
            .Where(query => query.Frame == second.FrameSequence && query.Prefetched)
            .Select(query => query.Query)
            .ToArray();
        Assert.NotEmpty(prefetchedInSecond);
        Assert.All(prefetchedInSecond, query => Assert.Contains(query, firstFrameKeys));

        // 同一页（第 1、2 帧都是事件页）：路由查询的键全部预取到，第二帧每个查询过的键只算一次。
        var secondFrameKeys = run.Queries
            .Where(query => query.Frame == second.FrameSequence)
            .Select(query => query.Query)
            .Distinct()
            .ToArray();
        Assert.All(
            secondFrameKeys,
            key => Assert.Equal(1, run.CallsByFrame[second.FrameSequence].Count(call => call == key)));

        // 之后每一帧都有预取，且预取的键数不超过上限。
        Assert.All(run.Routes.Skip(1), trace =>
        {
            Assert.NotNull(trace.Prefetch);
            Assert.InRange(trace.Prefetch!.Keys, 1, ChaosModeTask.FeaturePrefetchKeyLimit);
        });
    }

    [Trait("Category", TestCategories.Slow)]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrefetchDoesNotChangeQueryResultsRoutesClicksOrLogs(bool frameBus)
    {
        var on = await RunScenarioAsync(prefetch: true, concurrentMatcher: true, frameBus);
        var off = await RunScenarioAsync(prefetch: false, concurrentMatcher: true, frameBus);

        Assert.Contains(on.Queries, query => query.Prefetched);
        Assert.DoesNotContain(off.Queries, query => query.Prefetched);
        Assert.All(off.Routes, trace => Assert.Null(trace.Prefetch));
        AssertSameBehaviour(off, on);
        Assert.NotEmpty(on.Inputs);
    }

    [Trait("Category", TestCategories.Slow)]
    [Fact]
    public async Task TemplateRegistrationAfterPrefetchDiscardsThePrefetchedResults()
    {
        // 模拟「同一帧先预取、后注册运行时模板」：第 2 帧路由的第一次查询返回后，匹配器的模板版本号变化，
        // 结果也随之变化。不预取时之后的查询都用新模板算；预取时暂存的旧结果必须作废。
        static void BumpOnSecondFrame(ScenarioRun run, ChaosFeatureQueryTrace trace)
        {
            // 第 1 帧的路由已结束（处理器的查询仍属于第 1 帧），这是第 2 帧路由的第一次查询。
            if (run.Routes.Count == 1 && trace.FrameSequence > run.Routes[0].FrameSequence && !run.Bumped)
            {
                run.Bumped = true;
                run.Matcher.BumpRevision();
            }
        }

        var on = await RunScenarioAsync(prefetch: true, concurrentMatcher: true, frameBus: true, BumpOnSecondFrame);
        var off = await RunScenarioAsync(prefetch: false, concurrentMatcher: true, frameBus: true, BumpOnSecondFrame);

        Assert.True(on.Bumped);
        Assert.True(off.Bumped);
        var secondFrame = on.Routes[1].FrameSequence;
        // 版本号变化之后第 2 帧不再取用任何预取结果。
        var secondFrameQueries = on.Queries.Where(query => query.Frame == secondFrame).ToArray();
        Assert.True(secondFrameQueries.Length > 1);
        Assert.DoesNotContain(secondFrameQueries.Skip(1), query => query.Prefetched);
        // 下一帧照常预取（用新版本号）。
        Assert.Contains(on.Queries, query => query.Frame > secondFrame && query.Prefetched);
        AssertSameBehaviour(off, on);
    }

    [Trait("Category", TestCategories.Slow)]
    [Fact]
    public async Task TestDoubleMatcherIsNeverPrefetched()
    {
        var enabled = await RunScenarioAsync(prefetch: true, concurrentMatcher: false, frameBus: true);
        var disabled = await RunScenarioAsync(prefetch: false, concurrentMatcher: false, frameBus: true);

        Assert.DoesNotContain(enabled.Queries, query => query.Prefetched);
        Assert.All(enabled.Routes, trace => Assert.Null(trace.Prefetch));
        // 匹配器的调用顺序与关闭预取时逐次相同。
        Assert.Equal(disabled.Calls, enabled.Calls);
        AssertSameBehaviour(disabled, enabled);
    }

    // ------------------------------------------------------------------ 真实截图 + TemplateFeatureMatcher

    [Trait("Category", TestCategories.Slow)]
    [Fact]
    public async Task RealScreenshotsRouteAndClickIdenticallyWithAndWithoutPrefetch()
    {
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;
        var catalog = FeatureTemplateCatalog.Load(ChaosFeatureAssets.GetDefaultPath());
        foreach (var name in RealScreenshots)
        {
            var frame = LoadBgraFrame(Path.Combine(AppContext.BaseDirectory, "TestAssets", "FrameBus", name));
            var recognized = ocr.Recognize(frame);
            var config = RealScreenshotConfig(name, frame, recognized, catalog);
            var on = await RunRealScreenshotAsync(name, frame, recognized, catalog, config, prefetch: true);
            var off = await RunRealScreenshotAsync(name, frame, recognized, catalog, config, prefetch: false);

            Assert.Equal(RealScreenshotFrames, on.Routes.Count);
            Assert.All(on.Routes.Skip(1), trace =>
            {
                Assert.NotNull(trace.Prefetch);
                Assert.True(trace.Prefetch!.Computed > 0, name);
                Assert.True(trace.Prefetch.UsedByRoutes > 0, name);
            });
            AssertSameBehaviour(off, on, name);
            output.WriteLine(
                $"{name}: routes={string.Join(" / ", on.Routes.Select(trace => trace.ConsumerId ?? "none"))} "
                + $"inputs={on.Inputs.Count} routeMs on={string.Join(",", on.RouteMs)} off={string.Join(",", off.RouteMs)} "
                + $"prefetch={string.Join(",", on.Routes.Select(trace => trace.Prefetch is { } p ? $"{p.Computed}/{p.UsedByRoutes}/{p.RouteQueries}:{p.PrefetchMs:0}ms" : "-"))}");
        }
    }

    // ------------------------------------------------------------------ 场景

    private static readonly string[] RealScreenshots =
    [
        "flash-effect-selection.png",
        "main-member-flash-confirm-inactive.png",
        "remove-card-selection.png",
        "remove-card-selection-after-card-selected.png"
    ];

    private const int RealScreenshotFrames = 3;

    /// <summary>每次 RunOnceAsync 前切换到的页面：事件、事件、确认框、事件、跳过、跳过、事件。</summary>
    private static readonly int[] ScenarioPages = [0, 0, 1, 0, 2, 2, 0];

    private static async Task<ScenarioRun> RunScenarioAsync(
        bool prefetch,
        bool concurrentMatcher,
        bool frameBus,
        Action<ScenarioRun, ChaosFeatureQueryTrace>? onQuery = null)
    {
        var pages = new[]
        {
            (Frame: UniformFrame(20), Ocr: EventOcr()),
            (Frame: UniformFrame(60), Ocr: ConfirmationOcr()),
            (Frame: UniformFrame(100), Ocr: SkipOcr())
        };
        var boxes = new Dictionary<BgraFrame, Dictionary<string, FeatureBox[]>>(ReferenceEqualityComparer.Instance)
        {
            [pages[0].Frame] = new()
            {
                ["event1"] = [new FeatureBox("event1", 400, 850, 50, 20, 0.96)],
                ["event2"] = [new FeatureBox("event2", 900, 850, 50, 20, 0.97)],
                ["taskreward"] = [new FeatureBox("taskreward", 1300, 80, 60, 30, 0.9)]
            },
            [pages[1].Frame] = new()
            {
                ["confirm_button"] = [new FeatureBox("confirm_button", 690, 490, 100, 45, 0.92)]
            },
            [pages[2].Frame] = new()
        };
        var matcher = concurrentMatcher ? new ConcurrentScriptedMatcher(boxes) : new ScriptedMatcher(boxes);
        var source = new SwitchableFrameSource(pages[0].Frame);
        var input = new RecordingInputSink();
        var logs = new RecordingLogSink();
        var context = new TaskContext(
            "feature-prefetch-" + Guid.NewGuid().ToString("N"),
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            source,
            input,
            logSink: logs,
            taskConfig: new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.StableModeKey] = frameBus,
                [ChaosModeConfigSchema.StableSettleDelayKey] = 200,
                ["必选任务优先级"] = new[] { "挑战敌人" }
            },
            ocr: new FrameOcrProvider(pages.ToDictionary<(BgraFrame Frame, OcrFrameResult Ocr), BgraFrame, OcrFrameResult>(
                page => page.Frame,
                page => page.Ocr,
                ReferenceEqualityComparer.Instance)),
            featureMatcher: matcher);
        var task = new ChaosModeTask(useFrameDispatchBus: frameBus)
        {
            FeaturePrefetchEnabled = prefetch
        };
        task.RunState.EventRandom = new Random(7);
        task.RunState.EquipmentRandom = new Random(7);
        var run = new ScenarioRun(matcher, input, logs);
        task.FeatureQueryObserver = trace =>
        {
            run.Queries.Add(new QueryRecord(trace.FrameSequence, trace.Query, Describe(trace.Result), trace.Prefetched));
            onQuery?.Invoke(run, trace);
        };
        task.RouteObserver = trace => run.Routes.Add(trace);
        // 匹配器调用按帧归类：每次 RunOnceAsync 之前记下「这一轮的决策帧序号」（下一张拍到的帧），
        // 这一轮里的预取和串行调用都记到这一帧。
        matcher.OnCall = key => run.CallsByFrame
            .GetOrAdd(Interlocked.Read(ref run.PendingFrame), _ => new ConcurrentQueue<string>())
            .Enqueue(key);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var pageIndex in ScenarioPages)
        {
            source.Current = pages[pageIndex].Frame;
            Interlocked.Exchange(ref run.PendingFrame, source.NextSequence);
            await task.RunOnceAsync(context, cancellation.Token);
        }

        await cancellation.CancelAsync();
        run.Calls.AddRange(matcher.Calls);
        return run;
    }

    private async Task<ScenarioRun> RunRealScreenshotAsync(
        string name,
        BgraFrame frame,
        OcrFrameResult recognized,
        FeatureTemplateCatalog catalog,
        Dictionary<string, object> config,
        bool prefetch)
    {
        var matcher = new TemplateFeatureMatcher(catalog);
        var input = new RecordingInputSink();
        var logs = new RecordingLogSink();
        var source = new SwitchableFrameSource(frame);
        var context = new TaskContext(
            "feature-prefetch-real-" + Guid.NewGuid().ToString("N"),
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            source,
            input,
            logSink: logs,
            taskConfig: config,
            taskConfigSchema: ChaosModeConfigSchema.Instance,
            ocr: new FrameOcrProvider(new Dictionary<BgraFrame, OcrFrameResult>(ReferenceEqualityComparer.Instance)
            {
                [frame] = recognized
            }),
            featureMatcher: matcher);
        var task = new ChaosModeTask(useFrameDispatchBus: true)
        {
            FeaturePrefetchEnabled = prefetch
        };
        if (name == "remove-card-selection-after-card-selected.png")
        {
            task.RunState.PendingRemovedCardCount = 1;
        }

        var run = new ScenarioRun(null, input, logs);
        task.FeatureQueryObserver = trace =>
            run.Queries.Add(new QueryRecord(trace.FrameSequence, trace.Query, Describe(trace.Result), trace.Prefetched));
        task.RouteObserver = trace => run.Routes.Add(trace);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        for (var index = 0; index < RealScreenshotFrames; index++)
        {
            await task.RunOnceAsync(context, cancellation.Token);
        }

        await cancellation.CancelAsync();
        foreach (var line in logs.Snapshot().Where(entry => entry.Tag == "analysis" && entry.Message.StartsWith("[frame] #", StringComparison.Ordinal)))
        {
            var match = Regex.Match(line.Message, @"routeMs=(\d+)");
            if (match.Success)
            {
                run.RouteMs.Add(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return run;
    }

    private static Dictionary<string, object> RealScreenshotConfig(
        string name,
        BgraFrame frame,
        OcrFrameResult recognized,
        FeatureTemplateCatalog catalog)
    {
        var config = new Dictionary<string, object>
        {
            [ChaosModeConfigSchema.StableSettleDelayKey] = 200
        };
        switch (name)
        {
            case "flash-effect-selection.png":
                var cards = ChaosCardRecognition.Recognize(frame, recognized, new TemplateFeatureMatcher(catalog));
                Assert.NotEmpty(cards);
                config["闪光优先级"] = new[] { cards[0].Name };
                break;
            case "remove-card-selection.png":
            case "remove-card-selection-after-card-selected.png":
                config["移除卡牌列表"] = Array.Empty<string>();
                config["优先移除基础牌"] = true;
                break;
        }

        return config;
    }

    /// <summary>
    /// 逐项比较两次运行：每帧（按第几次 RunOnceAsync 编号）的消费者与 RouteIds、路由起每次 FindFeatures 的键与结果、
    /// 全部输入（点击坐标、滚动、按键）和日志。
    /// 帧序号不直接比较：点击前「帧龄 &gt; 500 ms 就重新截图核对」是按真实时间判断的已有逻辑，
    /// 路由快慢（以及第一次运行的 JIT 预热）会让它多拍一张帧，只改变序号，不改变判断。
    /// </summary>
    private static void AssertSameBehaviour(ScenarioRun expected, ScenarioRun actual, string label = "")
    {
        Assert.True(expected.Routes.Count > 0, label);
        AssertSameLines("routes", RouteLines(expected), RouteLines(actual));
        AssertSameLines("feature queries", QueryLines(expected), QueryLines(actual));
        AssertSameLines("inputs", expected.Inputs, actual.Inputs);
        AssertSameLines("logs", StableLogs(expected.Logs), StableLogs(actual.Logs));

        void AssertSameLines(string what, IEnumerable<string> expectedLines, IEnumerable<string> actualLines)
        {
            var left = expectedLines.ToArray();
            var right = actualLines.ToArray();
            for (var index = 0; index < Math.Max(left.Length, right.Length); index++)
            {
                var expectedLine = index < left.Length ? left[index] : "<missing>";
                var actualLine = index < right.Length ? right[index] : "<missing>";
                Assert.True(
                    string.Equals(expectedLine, actualLine, StringComparison.Ordinal),
                    $"{label} {what}[{index}] differs (prefetch off vs on):{Environment.NewLine}off: {expectedLine}{Environment.NewLine}on:  {actualLine}");
            }
        }

        static IEnumerable<string> RouteLines(ScenarioRun run)
            => run.Routes.Select((trace, index) => $"{index}:{trace.ConsumerId}:{string.Join(",", trace.RouteIds)}");

        static IEnumerable<string> QueryLines(ScenarioRun run)
        {
            var ordinals = run.Routes
                .Select((trace, index) => (trace.FrameSequence, index))
                .ToDictionary(pair => pair.FrameSequence, pair => pair.index);
            return run.Queries.Select(query =>
                $"{(ordinals.TryGetValue(query.Frame, out var ordinal) ? ordinal : -1)}|{query.Query}|{query.Result}");
        }
    }

    /// <summary>
    /// 比较用的日志：去掉帧诊断/耗时/样本归档/分支 JSON（analysis、waste、performance、route-sample、branch、
    /// collect，带时间戳和会话 id）和
    /// 按真实时间触发的点击前核对（[click] verify-ok），耗时数字和帧序号换成占位符。
    /// </summary>
    private static IReadOnlyList<string> StableLogs(RecordingLogSink logs)
        => logs.Snapshot()
            .Where(entry => entry.Tag is not ("analysis" or "waste" or "performance" or "route-sample" or "branch" or "collect"))
            .Where(entry => !entry.Message.StartsWith("[performance]", StringComparison.Ordinal)
                            && !entry.Message.StartsWith("[click] verify-ok", StringComparison.Ordinal))
            .Select(entry =>
            {
                var message = Regex.Replace(entry.Message, @"\d+(\.\d+)?\s*(ms|毫秒|秒)", "#ms");
                message = Regex.Replace(message, @"#\d+", "#n");
                return $"{entry.Tag}:{message}";
            })
            .ToArray();

    private static string Describe(IReadOnlyList<FeatureBox> boxes)
        => string.Join(
            ";",
            boxes.Select(box => FormattableString.Invariant(
                $"{box.FeatureName}@{box.X},{box.Y},{box.Width},{box.Height}:{box.Confidence:R}")));

    private static OcrFrameResult EventOcr()
        => new(
            "获得资源 挑战敌人",
            0.99,
            [
                new OcrTextLine("获得资源", 0.99, new OcrTextRegion(260, 700, 180, 30)),
                new OcrTextLine("挑战敌人", 0.99, new OcrTextRegion(760, 700, 180, 30))
            ]);

    private static OcrFrameResult ConfirmationOcr()
        => new(
            "确认 取消",
            0.99,
            [
                new OcrTextLine("确认", 0.99, new OcrTextRegion(700, 500, 80, 25)),
                new OcrTextLine("取消", 0.99, new OcrTextRegion(900, 500, 80, 25))
            ]);

    private static OcrFrameResult SkipOcr()
        => new("跳过", 0.99, [new OcrTextLine("跳过", 0.99, new OcrTextRegion(1485, 810, 60, 30))]);

    private static BgraFrame UniformFrame(byte value, int width = 1600, int height = 900)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = value;
            pixels[index + 1] = value;
            pixels[index + 2] = value;
            pixels[index + 3] = 255;
        }

        return new BgraFrame(width, height, pixels);
    }

    private static BgraFrame LoadBgraFrame(string path)
    {
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty(), path);
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }

    private sealed record QueryRecord(long Frame, string Query, string Result, bool Prefetched);

    private sealed class ScenarioRun(ScriptedMatcher? matcher, RecordingInputSink input, RecordingLogSink logs)
    {
        public ScriptedMatcher Matcher { get; } = matcher!;
        public List<QueryRecord> Queries { get; } = [];
        public List<ChaosRouteTrace> Routes { get; } = [];
        public List<string> Calls { get; } = [];
        public ConcurrentDictionary<long, ConcurrentQueue<string>> CallsByFrame { get; } = new();
        public List<int> RouteMs { get; } = [];
        public IReadOnlyList<string> Inputs => input.Snapshot();
        public RecordingLogSink Logs { get; } = logs;
        public long PendingFrame;
        public bool Bumped { get; set; }
    }

    /// <summary>
    /// 确定性的记录匹配器：按帧（引用）和特征名给出固定的框，只返回中心落在搜索区域内、置信度不低于阈值的框。
    /// 置信度带一个由完整查询键决定的微小偏移，再减去 0.01 × 模板版本号，所以不同键、不同版本的结果都不同，
    /// 预取存取错了键或用了旧版本都会在逐项比较里暴露。
    /// </summary>
    private class ScriptedMatcher(IReadOnlyDictionary<BgraFrame, Dictionary<string, FeatureBox[]>> boxes) : IFeatureMatcher
    {
        private readonly ConcurrentQueue<string> _calls = new();
        private long _revision;

        public Action<string>? OnCall { get; set; }

        public IReadOnlyList<string> Calls => _calls.ToArray();

        public long Revision => Interlocked.Read(ref _revision);

        public void BumpRevision() => Interlocked.Increment(ref _revision);

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => FindCore(frame, featureName, region, threshold, null);

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region,
            double? threshold,
            FeatureScaleRange scales)
            => FindCore(frame, featureName, region, threshold, scales);

        private IReadOnlyList<FeatureBox> FindCore(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region,
            double? threshold,
            FeatureScaleRange? scales)
        {
            // 与 ChaosFeatureQueryTrace.Query 同一格式：特征|左,上,右,下|阈值|最小-最大/步长，缺省为 "-"。
            var key = string.Join(
                '|',
                featureName,
                region is null
                    ? "-"
                    : FormattableString.Invariant($"{region.Left:R},{region.Top:R},{region.Right:R},{region.Bottom:R}"),
                threshold is { } value ? FormattableString.Invariant($"{value:R}") : "-",
                scales is { } range
                    ? FormattableString.Invariant($"{range.Minimum:R}-{range.Maximum:R}/{range.Step:R}")
                    : "-");
            _calls.Enqueue(key);
            OnCall?.Invoke(key);
            if (!boxes.TryGetValue(frame, out var byName) || !byName.TryGetValue(featureName, out var candidates))
            {
                return [];
            }

            var offset = (StableHash(key) % 97) * 1e-6;
            var revision = Revision;
            var minimum = threshold ?? 0.8;
            var results = new List<FeatureBox>();
            foreach (var box in candidates)
            {
                var centerX = box.CenterX(frame.Width);
                var centerY = box.CenterY(frame.Height);
                if (region is not null
                    && (centerX < region.Left || centerX > region.Right || centerY < region.Top || centerY > region.Bottom))
                {
                    continue;
                }

                var confidence = box.Confidence - offset - (revision * 0.01);
                if (confidence >= minimum)
                {
                    results.Add(box with { Confidence = confidence });
                }
            }

            return results;
        }

        private static uint StableHash(string value)
        {
            var hash = 2166136261u;
            foreach (var character in value)
            {
                hash = (hash ^ character) * 16777619u;
            }

            return hash;
        }
    }

    private sealed class ConcurrentScriptedMatcher(IReadOnlyDictionary<BgraFrame, Dictionary<string, FeatureBox[]>> boxes)
        : ScriptedMatcher(boxes), IConcurrentFeatureMatcher
    {
        public long TemplateRevision => Revision;
    }

    /// <summary>每次拍帧都给新序号、新时间戳；像素是当前页面（由测试在每次 RunOnceAsync 前切换）。</summary>
    private sealed class SwitchableFrameSource(BgraFrame initial) : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence;

        public BgraFrame Current { get; set; } = initial;

        public long NextSequence => Interlocked.Read(ref _sequence) + 1;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        public ValueTask<FrameLease?> CaptureNowAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease?>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Next());

        private FrameLease Next() => new Lease(Current, Interlocked.Increment(ref _sequence));
    }

    private sealed class Lease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    /// <summary>整帧按帧引用返回固定结果；裁剪出来的小图（RecognizeSmallRegion）返回空结果。</summary>
    private sealed class FrameOcrProvider(IReadOnlyDictionary<BgraFrame, OcrFrameResult> results) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame)
            => results.TryGetValue(frame, out var result) ? result : new OcrFrameResult(string.Empty, 0, []);
    }

    private sealed class RecordingLogSink : ITaskLogSink
    {
        private readonly List<(string Message, string? Tag)> _entries = [];

        public void Log(string sessionId, string message, string? tag = null)
        {
            lock (_entries)
            {
                _entries.Add((message, tag));
            }
        }

        public IReadOnlyList<(string Message, string? Tag)> Snapshot()
        {
            lock (_entries)
            {
                return _entries.ToArray();
            }
        }
    }

    private sealed class RecordingInputSink : IInputSink
    {
        private readonly List<string> _inputs = [];

        public IReadOnlyList<string> Snapshot()
        {
            lock (_inputs)
            {
                return _inputs.ToArray();
            }
        }

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
            => Add(FormattableString.Invariant($"click {point.X:R},{point.Y:R}"));

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
            => Add(FormattableString.Invariant($"swipe {from.X:R},{from.Y:R}->{to.X:R},{to.Y:R}"));

        public ValueTask ScrollAsync(RelativePoint point, int wheelNotches, CancellationToken cancellationToken = default)
            => Add(FormattableString.Invariant($"scroll {point.X:R},{point.Y:R} {wheelNotches}"));

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => Add($"key {key}");

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => Add($"text {text}");

        private ValueTask Add(string value)
        {
            lock (_inputs)
            {
                _inputs.Add(value);
            }

            return ValueTask.CompletedTask;
        }
    }
}
