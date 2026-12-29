using System.Diagnostics;
using System.Text;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 找得到 Python 才运行的测试（xunit 2 没有运行时 Skip，用特性在发现阶段决定）。
/// 查找顺序：环境变量 KES_PYTHON、C:\CDK-AI\ok_tmp\venv\Scripts\python.exe、PATH 里的 python.exe（不含 WindowsApps 占位程序）。
/// </summary>
public sealed class PythonFactAttribute : FactAttribute
{
    public PythonFactAttribute()
    {
        if (PythonLocator.Find() is null)
        {
            Skip = "找不到 Python（可设置环境变量 KES_PYTHON）。";
        }
    }
}

internal static class PythonLocator
{
    private static readonly Lazy<string?> Cached = new(Locate);

    public static string? Find() => Cached.Value;

    private static string? Locate()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("KES_PYTHON"),
            @"C:\CDK-AI\ok_tmp\venv\Scripts\python.exe"
        };
        candidates.AddRange(
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(directory => !directory.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(directory => Path.Combine(directory.Trim(), "python.exe")));
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }
}

/// <summary>
/// C# 写出的采集记录（真实的 BranchCollectRecorder 和 BranchCollectFiles 压缩）能被
/// tools\collect-report\report.py 读懂：退出码 0，跳转表数字正确。
/// </summary>
[Trait("Category", TestCategories.Slow)]
public sealed class BranchCollectReportScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "kes-collect-report-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [PythonFact]
    public void ReportScriptReadsRecordsWrittenByTheRecorder()
    {
        var script = FindReportScript();
        var collect = Path.Combine(_root, "logs", "collect");
        Directory.CreateDirectory(collect);
        var yesterday = new DateTime(2026, 12, 27);
        var today = yesterday.AddDays(1);
        WriteDay(collect, yesterday, "run-1", 20);
        WriteDay(collect, today, "run-2", 15);
        // 用真实的整理逻辑把昨天的文件压成 .jsonl.gz：脚本要能读 gzip。
        Assert.Equal(1, BranchCollectFiles.Maintain(collect, today).Compressed);
        Assert.True(File.Exists(Path.Combine(collect, BranchCollectFiles.GetFileName(yesterday) + ".gz")));

        var output = Path.Combine(_root, "report.md");
        var (exitCode, stdout, stderr) = Run(PythonLocator.Find()!, script, collect, "-o", output);

        Assert.True(exitCode == 0, $"exit={exitCode}{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
        var report = File.ReadAllText(output, Encoding.UTF8);
        Assert.Contains("- 天数：2（2026-12-27 ~ 2026-12-28）", report, StringComparison.Ordinal);
        Assert.Contains("- 运行次数：2（run 记录 2 条）", report, StringComparison.Ordinal);
        Assert.Contains("frame 记录：140 条；action 记录：105 条", report, StringComparison.Ordinal);
        Assert.Contains("| skip | skip | 检测到跳过按钮 | 35 | shared-confirmation | 100.0% | - | 可信 |", report, StringComparison.Ordinal);
        Assert.Contains("| shared-confirmation | shared-confirmation | 点击确认 (#.#, #.#) | 35 | continue | 100.0% | - | 可信 |", report, StringComparison.Ordinal);
        Assert.Contains("| probe-center | 35 |", report, StringComparison.Ordinal);
        Assert.Contains("| reuse | 35 |", report, StringComparison.Ordinal);
        Assert.Contains("same 指向缺失帧（行未知）：0", report, StringComparison.Ordinal);
        Assert.Contains("## 5. 预估收益（估算）", report, StringComparison.Ordinal);

        // 批次 W6：v2 的 settle 记录、时间拆分、动作后第一个有路由的帧。
        Assert.Contains("- settle 记录（v2，点击后等待）：70 条；格式版本：v2 317 条", report, StringComparison.Ordinal);
        Assert.Contains("| wait（取帧等待） | 140 | 112.0 s |", report, StringComparison.Ordinal);
        Assert.Contains("## 7. 跳转表（动作 → 动作后第一个有路由的帧）", report, StringComparison.Ordinal);
        Assert.Contains("| skip | skip | 检测到跳过按钮 | 35 | shared-confirmation | 100.0% | - | 1 | 850 | 可信 |", report, StringComparison.Ordinal);
        Assert.Contains("- 共 70 条；结果：early 35，full 35；轮询结束原因：settled 35，deadline 35。", report, StringComparison.Ordinal);
        Assert.Contains("| skip | skip | 检测到跳过按钮 | 35 | 35 / 0 / 0 / 0 | 3 | 370 / 370 | 370 / 370（35） | 528 / 528 | 3.4 s | 3.4 s |", report, StringComparison.Ordinal);
        Assert.Contains("| shared-confirmation | shared-confirmation | 点击确认 (#.#, #.#) | 35 | 0 / 35 / 0 / 0 | 1 | 205 / 205 | 205 / 205（35） | 1855 / 1855 | 28.0 s | 28.0 s |", report, StringComparison.Ordinal);

        // 批次 W7：action 的 in、frame 的 cap（复用识别的帧不写）、settle 轮询第 6 项。
        Assert.Contains("## 9. 输入与抓帧耗时（in / cap）", report, StringComparison.Ordinal);
        Assert.Contains("- 带 in 的 action：105 条（click 70，key 35）；输入通道带细分的 70 条；发出方式：post 70，- 35。", report, StringComparison.Ordinal);
        Assert.Contains("读了进程路径（pq ≥ 1）的 70 / 70 次，进程路径中位 / p90 797.0 / 797.0 ms", report, StringComparison.Ordinal);
        Assert.Contains("| click | res（找窗口） | 70 | 801.0 / 801.0 | 56.1 s | 99.9% |", report, StringComparison.Ordinal);
        Assert.Contains("| click | 合计 | 70 | 801.5 / 801.5 | 56.1 s | 100.0% |", report, StringComparison.Ordinal);
        Assert.Contains("| key | rest（输入通道其余） | 35 | 1.2 / 1.2 | 0.0 s | 100.0% |", report, StringComparison.Ordinal);
        Assert.Contains("| 决策帧 | PrintWindow | 70 | interval 70 | 805.2 / 805.2 | 797.0 / 797.0 | 0 / - | 38.5 / 38.5 | 9.1 / 9.1 | 0.4 / 0.4 | 853.2 / 853.2 | 3.0 / 3.0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 决策帧 | BitBlt | 35 | now 35 | 805.2 / 805.2 | 797.0 / 797.0 | 35 / 41.5 | 4.0 / 4.0 | 3.5 / 3.5 | 0.4 / 0.4 | 854.6 / 854.6 | 1.0 / 1.0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 轮询帧 | PrintWindow | 140 | now 140 | 0.0 / 801.0 |", report, StringComparison.Ordinal);
        Assert.Contains("- 输入：最大的一段是 res（找窗口），105 次合计 56.1 s（其中读进程路径 55.8 s），占输入总耗时 56.1 s 的 99.9%；去掉可省约 56.1 s。", report, StringComparison.Ordinal);
        Assert.Contains("- 决策帧：抓帧里最大的一段是 res（找窗口），105 帧合计 84.5 s；按 min(帧等待, 这一段) 估算帧等待可省约 84.0 s（全部帧等待 112.0 s 的 75.0%）。", report, StringComparison.Ordinal);
        Assert.Contains("- 轮询帧：最大的一段是 res（找窗口），140 张合计 28.0 s，每张中位 0.0 ms。", report, StringComparison.Ordinal);
        Assert.Contains("- 合计估算：输入 + 决策帧等待约可省 140.1 s（估算）。", report, StringComparison.Ordinal);
    }

    /// <summary>实机第一晚那样：每次找窗口都读一次游戏进程路径（797 ms）。</summary>
    private static readonly WindowResolveStats SlowResolve = new(801.0, false, 143, 21, 3.2, 1, 797.0, 797.9, true);

    private static readonly WindowResolveStats FixedResolve = new(0.0, true, 0, 0, 0, 0, 0, 0, true);

    /// <summary>点击：PostMessage，找窗口 801 ms；col 不写（CollectStartedTimestamp = 0），结果与运行快慢无关。</summary>
    private static readonly BranchCollectInputTiming ClickTiming = new()
    {
        Kind = InputCallKinds.Click,
        LogMs = 0.1,
        CallMs = 801.4,
        MarkMs = 0.0,
        Sink = new InputCallStats(1, InputCallKinds.Click, InputCallMethods.Post, 0.0, 801.0, SlowResolve, 0.2, null, 801.3),
        SampleMs = 0.1,
        TotalMs = 801.6
    };

    /// <summary>按键：输入通道不提供细分（测试替身那样）。</summary>
    private static readonly BranchCollectInputTiming KeyTiming = new()
    {
        Kind = InputCallKinds.Key,
        CallMs = 1.2,
        MarkMs = 0.0,
        TotalMs = 1.2
    };

    private static readonly FrameCaptureStats FullCapture = new(
        "PrintWindow", FrameCaptureWakes.Interval, 3.0, 100, 805.2, SlowResolve with { TotalMs = 805.2 }, 38.5, 9.1, null, 853.2);

    private static readonly FrameCaptureStats ProbeCapture = new(
        "BitBlt", FrameCaptureWakes.Now, 1.0, 100, 805.2, SlowResolve with { TotalMs = 805.2 }, 4.0, 3.5, 41.5, 854.6);

    private static readonly FrameCaptureStats FastPollCapture = new(
        "PrintWindow", FrameCaptureWakes.Now, 2.0, 100, 0.0, FixedResolve, 45.0, 9.0, null, 58.0);

    private static readonly FrameCaptureStats SlowPollCapture = new(
        "PrintWindow", FrameCaptureWakes.Now, 0.5, 100, 801.0, SlowResolve, 38.5, 9.1, null, 849.0);

    /// <summary>
    /// 每个循环：skip 页（整屏）→ 点跳过 → 中心确认（局部探测）→ 点确认 → 继续页（整屏）→ 点继续 →
    /// 继续页复用识别（同样的行，写 same）。
    /// </summary>
    private static void WriteDay(string directory, DateTime day, string runId, int cycles)
    {
        var recorder = new BranchCollectRecorder();
        var clock = new DateTimeOffset(day.AddHours(20), TimeZoneInfo.Local.GetUtcOffset(day.AddHours(20)));
        var lines = new List<string>
        {
            recorder.BuildRun(new BranchCollectRunInfo(clock, "WIN-01", runId, "test", 8, 3, "threads=3 batch=0", true, 800, true, "简体中文", "不启用赛季内容"))
        };
        long sequence = 0;
        OcrTextLine[] continuePage =
        [
            new("获得奖励", 0.99, new OcrTextRegion(700, 120, 200, 40)),
            new("继续", 0.99, new OcrTextRegion(800, 820, 80, 30))
        ];
        for (var cycle = 0; cycle < cycles; cycle++)
        {
            clock = clock.AddMilliseconds(900);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "full", "skip", 560, 180, 360,
                [new OcrTextLine("跳过", 0.98, new OcrTextRegion(1485, 810, 60, 30)), new OcrTextLine("战斗结束", 0.99, new OcrTextRegion(700, 60, 200, 40))], FullCapture)));
            clock = clock.AddMilliseconds(200);
            lines.Add(recorder.BuildAction(new BranchCollectActionInfo(clock, "WIN-01", runId, sequence, "skip", "skip", "检测到跳过按钮", 0.947, 0.917, true, ClickTiming)));
            // 批次 W6：点跳过之后提前结束的等待（370 ms 开始变化并且已经是最后的样子，460 ms 停稳）。
            lines.Add(recorder.BuildSettle(Settle(
                recorder,
                runId,
                clock,
                sequence,
                [new(280, 3.1, double.NaN, 60, 30.0, FastPollCapture), new(370, 28.0, 25.1, 60, 2.0, FastPollCapture), new(460, 30.2, 1.4, 60, 0, FastPollCapture)],
                BranchCollectSettleStop.Settled,
                BranchCollectSettleEnd.Early,
                finalMs: 460,
                finalChange: (30.2, 1.4),
                finalCaptureMs: 60,
                waitMs: 525)));

            clock = clock.AddMilliseconds(850);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "probe-center", "shared-confirmation", 110, 40, 60,
                [new OcrTextLine("确认", 0.99, new OcrTextRegion(740, 640, 80, 25)), new OcrTextLine("取消", 0.99, new OcrTextRegion(940, 640, 80, 25))], ProbeCapture)));
            clock = clock.AddMilliseconds(150);
            lines.Add(recorder.BuildAction(new BranchCollectActionInfo(clock, "WIN-01", runId, sequence, "shared-confirmation", "shared-confirmation", "点击确认 (0.487, 0.725)", 0.487, 0.725, false, ClickTiming)));
            // 实机第一晚那样：设定 300 ms 只来得及轮询一张（抓帧 850 ms），那一张已经是最后的样子，但还是等满。
            lines.Add(recorder.BuildSettle(Settle(
                recorder,
                runId,
                clock,
                sequence,
                [new(205, 37.7, double.NaN, 850, 1.0, SlowPollCapture)],
                BranchCollectSettleStop.Deadline,
                BranchCollectSettleEnd.Full,
                finalMs: 1068,
                finalChange: (38.0, 1.1),
                finalCaptureMs: 800,
                waitMs: 1852)));

            clock = clock.AddMilliseconds(880);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "full", "continue", 440, 160, 240, continuePage, FullCapture)));
            clock = clock.AddMilliseconds(900);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "reuse", "continue", 0, null, null, continuePage)));
            clock = clock.AddMilliseconds(200);
            lines.Add(recorder.BuildAction(new BranchCollectActionInfo(clock, "WIN-01", runId, sequence, "continue", "continue", "检测到继续按钮", 0.525, 0.928, false, KeyTiming)));
        }

        File.WriteAllText(
            Path.Combine(directory, BranchCollectFiles.GetFileName(day)),
            string.Join("\n", lines) + "\n",
            new UTF8Encoding(false));
    }

    /// <summary>动作之后的等待；ams 固定 3 ms（取到帧 = 3 + waitMs），最后那一帧是下一帧（seq + 1）。</summary>
    private static BranchCollectSettleInfo Settle(
        BranchCollectRecorder recorder,
        string runId,
        DateTimeOffset inputAt,
        long sequence,
        BranchCollectSettlePoll[] polls,
        string stop,
        string end,
        double finalMs,
        (double FromDecision, double FromPrevious) finalChange,
        double finalCaptureMs,
        double waitMs)
        => new()
        {
            SessionId = "WIN-01",
            RunId = runId,
            InputAt = inputAt,
            DecisionSequence = sequence,
            DecisionCapturedAt = inputAt.AddMilliseconds(-1100),
            Action = recorder.FindInputAction("WIN-01", runId, inputAt),
            AcquireStartedAt = inputAt.AddMilliseconds(3),
            SettleMs = 300,
            Adaptive = true,
            MinimumMs = 200,
            Polls = polls,
            Stop = stop,
            End = end,
            FinalSequence = sequence + 1,
            FinalCapturedAt = inputAt.AddMilliseconds(finalMs),
            FinalChangeFromDecision = finalChange.FromDecision,
            FinalChangeFromPrevious = finalChange.FromPrevious,
            FinalCaptureMs = finalCaptureMs,
            WaitMs = waitMs,
            ImageSkip = BranchCollectSettleImageSkip.Off
        };

    private static BranchCollectFrameInfo Frame(
        string runId,
        long sequence,
        DateTimeOffset capturedAt,
        string source,
        string route,
        double ocrMs,
        double? detectMs,
        double? recognizeMs,
        IReadOnlyList<OcrTextLine> lines,
        FrameCaptureStats? capture = null)
        => new()
        {
            SessionId = "WIN-01",
            RunId = runId,
            Sequence = sequence,
            CapturedAt = capturedAt,
            Width = 1600,
            Height = 900,
            Stable = true,
            Source = source,
            Route = route,
            Routes = [route],
            Publish = "Published",
            Fingerprint = $"fp-{route}",
            Change = 20,
            WaitMs = 800,
            OcrMs = ocrMs,
            DetectMs = detectMs,
            RecognizeMs = recognizeMs,
            RouteMs = 70,
            PredicatesMs = 65,
            Boxes = detectMs is null ? null : lines.Count,
            LineCount = recognizeMs is null ? null : lines.Count,
            Capture = capture,
            Lines = lines
        };

    private static string FindReportScript()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "tools", "collect-report", "report.py");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("tools\\collect-report\\report.py not found above " + AppContext.BaseDirectory);
    }

    private static (int ExitCode, string Stdout, string Stderr) Run(string python, params string[] arguments)
    {
        var start = new ProcessStartInfo(python)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("report.py did not finish in 60 s");
        }

        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
