using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Vision.Onnx;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

/// <summary>
/// 用真实游戏截图 + 真实 OCR 的结果构建 frame 记录，量每帧字节数和构建 + 序列化耗时
/// （报告里的体积估算用这组数字）。
/// </summary>
[Trait("Category", TestCategories.Slow)]
public sealed class BranchCollectRealScreenshotTests(ITestOutputHelper output)
{
    [Fact]
    public void RealScreenshotFrameRecordsAreSmallAndCheap()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var images = Directory.GetFiles(assets, "*.png", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(images);
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;

        var recorder = new BranchCollectRecorder();
        var started = DateTimeOffset.Now;
        long totalBytes = 0;
        var totalLines = 0;
        var buildTicks = 0L;
        const int Repeats = 50;
        var report = new StringBuilder();
        var records = new StringBuilder();
        for (var index = 0; index < images.Length; index++)
        {
            var frame = LoadBgraFrame(images[index]);
            var recognized = ocr.Recognize(frame);
            var stats = ocr.LastCall;
            var info = new BranchCollectFrameInfo
            {
                SessionId = "WIN-01",
                RunId = "WIN-01-1-20261228140305123",
                Sequence = index + 1,
                CapturedAt = started.AddSeconds(index),
                Width = frame.Width,
                Height = frame.Height,
                Stable = true,
                Source = BranchCollectSource.Full,
                Route = "select-card",
                Routes = ["select-card", "confirm"],
                Publish = "Published",
                Fingerprint = Automation.Core.Arbitration.PageFingerprint.FromOcr(recognized, frame.Width, frame.Height).Value,
                Change = 31.2,
                WaitMs = 812,
                OcrMs = stats.TotalMs,
                DetectMs = stats.DetectMs,
                RecognizeMs = stats.RecognizeMs,
                RouteMs = 76,
                PredicatesMs = 70,
                Boxes = stats.BoxCount,
                LineCount = stats.LineCount,
                Lines = recognized.Lines
            };

            var line = recorder.BuildFrame(info);
            using (JsonDocument.Parse(line))
            {
            }

            records.AppendLine(line);

            // 计时：同一帧重复构建（每次换 seq / 时间，避免 same 去重短路）。
            var watch = Stopwatch.StartNew();
            for (var repeat = 0; repeat < Repeats; repeat++)
            {
                recorder.BuildFrame(info with
                {
                    RunId = "timing-" + (repeat % 2),
                    Sequence = 1000 + repeat
                });
            }

            watch.Stop();
            buildTicks += watch.ElapsedTicks;
            var bytes = Encoding.UTF8.GetByteCount(line) + 2;
            totalBytes += bytes;
            totalLines += recognized.Lines.Count;
            report.AppendLine(
                $"{Path.GetFileName(images[index])}: {frame.Width}x{frame.Height} lines={recognized.Lines.Count} bytes={bytes} "
                + $"build={watch.Elapsed.TotalMilliseconds * 1000 / Repeats:0} us");
        }

        var averageBytes = totalBytes / (double)images.Length;
        var averageUs = buildTicks * 1_000_000d / Stopwatch.Frequency / (images.Length * Repeats);
        report.AppendLine(
            $"average: {averageBytes:0} bytes/frame, {totalLines / (double)images.Length:0.0} lines/frame, build+serialize {averageUs:0} us/frame");
        output.WriteLine(report.ToString());
        var measurement = Environment.GetEnvironmentVariable("KES_COLLECT_MEASURE_OUT");
        if (!string.IsNullOrWhiteSpace(measurement))
        {
            File.WriteAllText(measurement, report.ToString(), new UTF8Encoding(false));
            File.WriteAllText(measurement + ".records.jsonl", records.ToString(), new UTF8Encoding(false));
        }

        Assert.True(averageUs < 1000, report.ToString());
    }

    private static BgraFrame LoadBgraFrame(string path)
    {
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty());
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        Assert.True(bgra.IsContinuous());

        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }
}
