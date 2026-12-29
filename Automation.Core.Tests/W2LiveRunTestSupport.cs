using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W2（实机 2026-12-28/29 问题修复）测试共用的场景工具：1600×900 画面，坐标都用相对坐标。
/// </summary>
internal static class W2Scene
{
    public const int Width = 1600;
    public const int Height = 900;

    /// <summary>按中心点和像素宽高造一行 OCR。</summary>
    public static OcrTextLine LineAt(string text, double centerX, double centerY, int width = 160, int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((centerX * Width) - (width / 2d)),
                (int)Math.Round((centerY * Height) - (height / 2d)),
                width,
                height));

    /// <summary>按采集记录里的相对框（左、上、宽、高）造一行 OCR。</summary>
    public static OcrTextLine LineBox(string text, double left, double top, double width, double height)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round(left * Width),
                (int)Math.Round(top * Height),
                (int)Math.Round(width * Width),
                (int)Math.Round(height * Height)));

    public static FeatureBox Box(string name, double centerX, double centerY, double confidence = 0.99, int width = 40, int height = 20)
        => new(
            name,
            (int)Math.Round((centerX * Width) - (width / 2d)),
            (int)Math.Round((centerY * Height) - (height / 2d)),
            width,
            height,
            confidence);

    public static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), lines.Length == 0 ? 0 : 0.99, lines);

    /// <summary>单色画面（BGR 都是 <paramref name="value"/>）。不同取值用来区分「不同页面」。</summary>
    public static BgraFrame UniformFrame(byte value = 0)
    {
        var pixels = new byte[Width * Height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = value;
            pixels[index + 1] = value;
            pixels[index + 2] = value;
            pixels[index + 3] = 255;
        }

        return new BgraFrame(Width, Height, pixels);
    }

    public static TaskContext Context(
        IFrameSource frames,
        IInputSink input,
        IOcrProvider ocr,
        IFeatureMatcher matcher,
        IReadOnlyDictionary<string, object>? config = null,
        string sessionId = "w2-live-run-test")
        => new(
            sessionId,
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            frames,
            input,
            taskConfig: config,
            ocr: ocr,
            featureMatcher: matcher);

    public static IReadOnlyDictionary<string, object> Config(params (string Key, object Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    public static void AssertPoint(RelativePoint actual, double x, double y, double tolerance = 0.004)
    {
        Assert.InRange(actual.X, x - tolerance, x + tolerance);
        Assert.InRange(actual.Y, y - tolerance, y + tolerance);
    }

    public static bool IsNear(RelativePoint actual, double x, double y, double tolerance = 0.004)
        => Math.Abs(actual.X - x) <= tolerance && Math.Abs(actual.Y - y) <= tolerance;
}

/// <summary>
/// 模拟实时截图：每次取帧（包括「立即截图」）都给 <see cref="Current"/> 画面、新序号、当前时间戳
/// （序号全局递增，同一个任务跨多个上下文时帧序号不回退）。测试在每一步前设置 <see cref="Current"/>
/// 表示「游戏现在显示的页面」。支持立即截图：机器忙时帧龄超过 500ms，点击前要重新截一张核对，
/// 不支持的源会让点击被放弃。
/// </summary>
internal sealed class W2FrameSource(BgraFrame frame) : IFrameSource, IFrameSourceCaptureNow
{
    private static long _sequence = 50_000;

    public BgraFrame Current { get; set; } = frame;

    public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<FrameLease>(Next());

    public ValueTask<FrameLease> WaitNextAsync(
        long afterSequence,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<FrameLease>(Next());

    public ValueTask<FrameLease?> CaptureNowAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<FrameLease?>(Next());

    private W2FrameLease Next() => new(Current, Interlocked.Increment(ref _sequence));
}

internal sealed class W2FrameLease(BgraFrame frame, long sequence)
    : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
{
    public BgraFrame Frame { get; } = frame;

    public override void Dispose()
    {
    }
}

/// <summary>按画面决定 OCR 结果（不同页面用不同单色画面区分）。</summary>
internal sealed class W2OcrProvider(Func<BgraFrame, OcrFrameResult> recognize) : IOcrProvider
{
    public W2OcrProvider(OcrFrameResult result)
        : this(_ => result)
    {
    }

    public OcrFrameResult Recognize(BgraFrame frame) => recognize(frame);
}

/// <summary>按搜索区域（框中心）和阈值（缺省 0.8）过滤的模板匹配器；特征可以按画面给。</summary>
internal sealed class W2FeatureMatcher(Func<BgraFrame, IReadOnlyList<FeatureBox>> boxes) : IFeatureMatcher
{
    public W2FeatureMatcher(params FeatureBox[] boxes)
        : this(_ => boxes)
    {
    }

    public IReadOnlyList<FeatureBox> Find(
        BgraFrame frame,
        string featureName,
        FeatureSearchRegion? region = null,
        double? threshold = null)
        => boxes(frame)
            .Where(box => string.Equals(box.FeatureName, featureName, StringComparison.Ordinal))
            .Where(box => box.Confidence >= (threshold ?? 0.8))
            .Where(box => region is not { } searchRegion
                          || (box.CenterX(frame.Width) >= searchRegion.Left
                              && box.CenterX(frame.Width) <= searchRegion.Right
                              && box.CenterY(frame.Height) >= searchRegion.Top
                              && box.CenterY(frame.Height) <= searchRegion.Bottom))
            .ToArray();
}

internal sealed class W2InputSink : IInputSink
{
    private readonly object _gate = new();
    private readonly List<RelativePoint> _clicks = [];

    public IReadOnlyList<RelativePoint> Clicks
    {
        get
        {
            lock (_gate)
            {
                return _clicks.ToArray();
            }
        }
    }

    public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _clicks.Add(point);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask SwipeAsync(
        RelativePoint from,
        RelativePoint to,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    public ValueTask ScrollAsync(
        RelativePoint point,
        int wheelNotches,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

/// <summary>random.choice 固定选第 N 个（超出范围时取最后一个）。</summary>
internal sealed class W2FixedRandom(int pick) : Random
{
    public override int Next(int maxValue) => Math.Min(pick, maxValue - 1);
}
