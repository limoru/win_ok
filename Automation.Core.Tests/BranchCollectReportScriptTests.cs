using System.Diagnostics;
using System.Text;
using Automation.Core.Diagnostics;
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
    }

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
                [new OcrTextLine("跳过", 0.98, new OcrTextRegion(1485, 810, 60, 30)), new OcrTextLine("战斗结束", 0.99, new OcrTextRegion(700, 60, 200, 40))])));
            clock = clock.AddMilliseconds(200);
            lines.Add(recorder.BuildAction(new BranchCollectActionInfo(clock, "WIN-01", runId, sequence, "skip", "skip", "检测到跳过按钮", 0.947, 0.917, true)));

            clock = clock.AddMilliseconds(850);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "probe-center", "shared-confirmation", 110, 40, 60,
                [new OcrTextLine("确认", 0.99, new OcrTextRegion(740, 640, 80, 25)), new OcrTextLine("取消", 0.99, new OcrTextRegion(940, 640, 80, 25))])));
            clock = clock.AddMilliseconds(150);
            lines.Add(recorder.BuildAction(new BranchCollectActionInfo(clock, "WIN-01", runId, sequence, "shared-confirmation", "shared-confirmation", "点击确认 (0.487, 0.725)", 0.487, 0.725, false)));

            clock = clock.AddMilliseconds(880);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "full", "continue", 440, 160, 240, continuePage)));
            clock = clock.AddMilliseconds(900);
            lines.Add(recorder.BuildFrame(Frame(runId, ++sequence, clock, "reuse", "continue", 0, null, null, continuePage)));
            clock = clock.AddMilliseconds(200);
            lines.Add(recorder.BuildAction(new BranchCollectActionInfo(clock, "WIN-01", runId, sequence, "continue", "continue", "检测到继续按钮", 0.525, 0.928, false)));
        }

        File.WriteAllText(
            Path.Combine(directory, BranchCollectFiles.GetFileName(day)),
            string.Join("\n", lines) + "\n",
            new UTF8Encoding(false));
    }

    private static BranchCollectFrameInfo Frame(
        string runId,
        long sequence,
        DateTimeOffset capturedAt,
        string source,
        string route,
        double ocrMs,
        double? detectMs,
        double? recognizeMs,
        IReadOnlyList<OcrTextLine> lines)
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
