using System.Runtime.InteropServices;
using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Kes.Tasks;
using OpenCvSharp;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W1：实机 2026-12-28 23:32「赋予闪光」选卡页截图（issues/2026-12-28-flash-confirm/page.png，1616×939，
/// 带窗口边框和标题栏；客户区从 (8, 31) 起 1600×900）。真实 OCR + 真实模板：
/// 右下角提交按钮是「赋予闪光」（不是「确认」），截图上没选卡，按钮是灰的。
/// </summary>
[Trait("Category", TestCategories.Slow)]
public sealed class ChaosGrantFlashScreenshotTests
{
    private const string GrantFlashPrompt = "请选择1张要赋予闪光的卡牌。";

    [Fact]
    public void GrantFlashButtonIsRecognizedAtTheBottomRightAndIsGrey()
    {
        var frame = LoadClientArea();
        var recognized = Recognize(frame);

        var button = ChaosModeTask.FindSelectCardSubmitButton(
            recognized.Lines,
            frame.Width,
            frame.Height,
            ChaosModeTask.SelectCardSubmitWords("闪光"));

        Assert.True(button is not null, Describe(recognized));
        Assert.Equal("赋予闪光", button!.Text.Trim());
        var centerX = (button.Region.X + (button.Region.Width / 2d)) / frame.Width;
        var centerY = (button.Region.Y + (button.Region.Height / 2d)) / frame.Height;
        // 截图里按钮文字中心约 (0.93, 0.93)；按钮本体 x 0.814–0.986、y 0.897–0.963，固定热点 (0.921, 0.931) 在按钮上。
        Assert.InRange(centerX, 0.90, 0.97);
        Assert.InRange(centerY, 0.90, 0.96);
        Assert.False(ChaosModeTask.IsSelectCardSubmitButtonActive(frame, button));

        // 左边的「取消」不是提交按钮。
        Assert.Contains(recognized.Lines, line => line.Text.Trim() == "取消");
        Assert.Null(ChaosModeTask.FindSelectCardSubmitButton(
            recognized.Lines,
            frame.Width,
            frame.Height,
            ChaosModeTask.SelectCardSubmitWords("复制")));
    }

    [Fact]
    public async Task GreyGrantFlashButtonIsNotClickedOnTheRealPage()
    {
        var frame = LoadClientArea();
        var recognized = Recognize(frame);
        var harness = new Harness(frame, recognized, new Dictionary<string, object>
        {
            ["闪光卡牌列表"] = new[] { "剑鸣九霄" }
        });
        // 同一个选卡页上刚置了待确认（例如点卡没落地）：按钮还是灰的，这一帧不点。
        harness.State.PendingCardSelectionConfirm = true;
        harness.State.PendingCardSelectionConfirmPrompt = recognized.Lines
            .First(line => line.Text.Contains("赋予闪光的卡牌", StringComparison.Ordinal)).Text;
        harness.State.PendingCardSelectionConfirmFrameSequence = long.MaxValue / 2;

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Clicks);
        Assert.True(harness.Logged("检测到卡牌闪光选择，需选择1张"), harness.Dump());
        Assert.True(harness.Logged("底部「赋予闪光」按钮是灰的（未激活"), harness.Dump());
        Assert.False(harness.Logged("未识别到确认按钮"), harness.Dump());
    }

    [Fact]
    public async Task StalePendingConfirmFromTheCopyPageIsDroppedOnTheRealPage()
    {
        // 23:32:08 的情形：上一个复制页留下的待确认带到了这一页。
        var frame = LoadClientArea();
        var recognized = Recognize(frame);
        var harness = new Harness(frame, recognized, new Dictionary<string, object>
        {
            ["闪光卡牌列表"] = new[] { "剑鸣九霄" }
        });
        harness.State.PendingCardSelectionConfirm = true;
        harness.State.PendingCardSelectionConfirmPrompt = "请选择1张要复制的卡牌。";
        harness.State.PendingCardSelectionConfirmFrameSequence = long.MaxValue / 2;

        Assert.True(await harness.RunAsync());

        Assert.True(harness.Logged("留下的待确认状态不属于当前页面"), harness.Dump());
        Assert.False(harness.Logged("卡牌闪光已选中，等待确认按钮"), harness.Dump());
        // 不点底部按钮 / 固定热点；按新页面选卡，点的是卡组里的「剑鸣九霄」（名称约在 (0.511, 0.146)）。
        Assert.DoesNotContain(harness.Input.Clicks, click => click.Y > 0.87);
        var click = Assert.Single(harness.Input.Clicks);
        Assert.InRange(click.X, 0.47, 0.56);
        Assert.InRange(click.Y, 0.11, 0.20);
        Assert.Equal(GrantFlashPrompt, harness.State.PendingCardSelectionConfirmPrompt.Trim());
    }

    private static OcrFrameResult Recognize(BgraFrame frame)
    {
        Assert.True(PpOcrEngine.TryCreateDefault(out var engine, out var status), status);
        using var ocr = engine!;
        return ocr.Recognize(frame);
    }

    private static string Describe(OcrFrameResult recognized)
        => string.Join(" | ", recognized.Lines.Select(line =>
            $"{line.Text}@({line.Region.X},{line.Region.Y},{line.Region.Width},{line.Region.Height})"));

    /// <summary>读截图并裁掉窗口边框（客户区 (8, 31) 起 1600×900）。</summary>
    private static BgraFrame LoadClientArea()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestAssets", "W1", "grant-flash-page-window.png");
        Assert.True(File.Exists(path), path);
        using var window = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(window.Empty());
        Assert.Equal(1616, window.Cols);
        Assert.Equal(939, window.Rows);
        using var client = new Mat(window, new Rect(8, 31, 1600, 900));
        using var bgra = new Mat();
        Cv2.CvtColor(client, bgra, ColorConversionCodes.BGR2BGRA);
        Assert.True(bgra.IsContinuous());

        var pixels = new byte[checked(bgra.Rows * bgra.Cols * 4)];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new BgraFrame(bgra.Cols, bgra.Rows, pixels);
    }

    private sealed class Harness
    {
        public Harness(BgraFrame frame, OcrFrameResult recognized, IReadOnlyDictionary<string, object> config)
        {
            var catalog = FeatureTemplateCatalog.Load(ChaosFeatureAssets.GetDefaultPath());
            Context = new TaskContext(
                "w1-grant-flash-screenshot",
                UiProfile.WindowsPc,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                new StaticFrameSource(frame),
                Input,
                taskConfig: config,
                ocr: new StaticOcrProvider(recognized),
                featureMatcher: new TemplateFeatureMatcher(catalog));
        }

        public RecordingInput Input { get; } = new();

        public TaskContext Context { get; }

        public ChaosModeTask Task { get; } = new();

        public ChaosRunState State => Task.RunState;

        public async Task<bool> RunAsync()
            => await Task.RunOnceAsync(Context, CancellationToken.None);

        public bool Logged(string text)
            => Context.GetRecentLogs().Any(log => log.Contains(text, StringComparison.Ordinal));

        public string Dump() => string.Join(Environment.NewLine, Context.GetRecentLogs().TakeLast(40));
    }

    private sealed class StaticOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    private sealed class StaticFrameSource(BgraFrame frame) : IFrameSource, IFrameSourceCaptureNow
    {
        private long _sequence = 10_000;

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

        private Lease Next() => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class Lease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class RecordingInput : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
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
}
