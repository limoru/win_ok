using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W6：等待过程截图在真实游戏截图上的体积和耗时（报告里一晚的体积估算用这组数）。
/// 设置环境变量 KES_W6_FRAMES_OUT 时把测得的数写进那个文件。
/// </summary>
[Collection(nameof(W6HeavyTestsCollection))]
[Trait("Category", TestCategories.Slow)]
public sealed class BranchCollectFrameStoreScreenshotTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kes-collect-frames-real", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void RealScreenshotsBecomeSmallGrayPngsInTheBackground()
    {
        var images = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "TestAssets"), "*.png", SearchOption.AllDirectories)
            .Select(Load)
            .Where(frame => frame.Width == 1600 && frame.Height == 900)
            .ToArray();
        Assert.True(images.Length >= 5, $"只有 {images.Length} 张 1600×900 截图");

        // 缩小 + 编码的耗时（后台线程上的活）。
        var watch = Stopwatch.StartNew();
        foreach (var frame in images)
        {
            BranchCollectFrameImage.DownscaleToGray(frame, BranchCollectFrameStore.ImageWidth, out _, out _);
        }

        var downscaleMs = watch.Elapsed.TotalMilliseconds / images.Length;

        using var store = new BranchCollectFrameStore(Path.Combine(_root, BranchCollectFrameStore.DirectoryName)) { IsEnabled = true };
        var enqueue = Stopwatch.StartNew();
        var result = store.TryEnqueue(new BranchCollectFrameBatch(
            "WIN-01",
            "RUN-1",
            new DateTimeOffset(2026, 12, 28, 23, 48, 2, TimeSpan.FromHours(8)),
            "flash-effect",
            "选择 target 卡牌",
            118,
            images.Select((frame, index) => new BranchCollectFrameShot(index, index * 300L, frame)).ToArray()));
        var enqueueMs = enqueue.Elapsed.TotalMilliseconds;
        Assert.Equal(BranchCollectFrameEnqueueStatus.Queued, result.Status);
        var written = Stopwatch.StartNew();
        Assert.True(store.WaitForIdle(TimeSpan.FromSeconds(60)));
        var perImageMs = written.Elapsed.TotalMilliseconds / images.Length;

        var files = Directory.GetFiles(Path.Combine(_root, BranchCollectFrameStore.DirectoryName), "*.png", SearchOption.AllDirectories);
        Assert.Equal(images.Length, files.Length);
        var sizes = files.Select(path => new FileInfo(path).Length).ToArray();
        var report = new StringBuilder();
        report.AppendLine(
            $"{images.Length} 张 1600×900 → 960×540 灰度 PNG：平均 {sizes.Average() / 1024:0} KB（{sizes.Min() / 1024:0}–{sizes.Max() / 1024:0} KB），"
            + $"缩小 {downscaleMs:0} ms/张，缩小 + 编码 + 写盘 {perImageMs:0} ms/张（后台线程），入队 {enqueueMs:0.00} ms（帧循环线程）");
        output.WriteLine(report.ToString());
        var path = Environment.GetEnvironmentVariable("KES_W6_FRAMES_OUT");
        if (!string.IsNullOrWhiteSpace(path))
        {
            File.AppendAllText(path, report.ToString(), new UTF8Encoding(false));
        }

        Assert.True(sizes.Average() < 400 * 1024, report.ToString());
        Assert.True(enqueueMs < 50, report.ToString());
    }

    private static BgraFrame Load(string path)
    {
        using var color = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(color.Empty(), path);
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }
}
