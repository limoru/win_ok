using Automation.Core.Configuration;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W6（实机 2026-12-28 23:48:02 / 09 / 12）：动画页面（闪光效果页、休息页）点击前的第一道复核
/// （决策帧超过 500 ms 时重新截图核对）不再按整屏差异判断换页，改比固定界面文字（锚点）的笔画像素。
/// 合成画面：背景 + 卡面区域整体变亮 39（整屏差异 ≈ 39，原来阈值 35 会拦），锚点「查看原件」不动 → 点；
/// 锚点文字没了（真正换页）→ 拦；没有锚点时按动画页面整屏阈值 50；非动画页面照旧按 35 拦。
/// </summary>
public sealed class AnimatedClickAnchorTests
{
    private const int Width = 1600;
    private const int Height = 900;

    // 「查看原件」框：LineRel(0.890, 0.051, 80×24) → (1384, 34)-(1464, 58)。
    private const int AnchorX = 1384;
    private const int AnchorY = 34;
    private const int AnchorWidth = 80;
    private const int AnchorHeight = 24;

    [Fact]
    public void StrokesThatStayPutIgnoreTheBackgroundAndStrokesThatVanishCount()
    {
        var before = Page(background: 40, anchor: true);
        var animated = Page(background: 79, anchor: true);
        var replaced = Page(background: 79, anchor: false);

        var same = FrameAnchorDifference.Measure(before, animated, AnchorX, AnchorY, AnchorWidth, AnchorHeight);
        var gone = FrameAnchorDifference.Measure(before, replaced, AnchorX, AnchorY, AnchorWidth, AnchorHeight);
        var flat = FrameAnchorDifference.Measure(before, animated, 10, 400, 80, 24);

        Assert.Equal(0, same.Change);
        Assert.Equal(AnchorWidth / 2 * AnchorHeight, same.StrokePixels);
        Assert.InRange(gone.Change, 150, 152);
        // 没有文字（对比度不够）的区域不算锚点。
        Assert.True(double.IsNaN(flat.Change));
        // 尺寸不同不可比。
        Assert.True(double.IsNaN(FrameAnchorDifference.Measure(before, new BgraFrame(10, 10, new byte[400]), 0, 0, 5, 5).Change));
    }

    [Fact]
    public void AnchorsAreTheFixedTextsOfTheAnimatedPagesOnly()
    {
        IReadOnlyList<OcrTextLine> lines =
        [
            Box("驱魔之势", 0.188, 0.237, 0.089, 0.054),
            Box("查看原件", 0.861, 0.032, 0.062, 0.038),
            Box("闪光：卡利戈", 0.420, 0.856, 0.160, 0.057),
            // 选卡页右上角的「长按卡牌以查看信息。」不在闪光效果页底部那个位置，不算。
            Box("长按卡牌以查看信息。", 0.8019, 0.0289, 0.1475, 0.0356),
            // 休息页的「德朗商店」跟着场景晃，不算；右下角按钮算。
            Box("德朗商店", 0.325, 0.112, 0.076, 0.042),
            Box("派遣支援", 0.884, 0.903, 0.078, 0.047)
        ];

        var anchors = ChaosModeTask.FindAnimatedPageAnchors(lines, Width, Height);

        Assert.Equal(["查看原件", "闪光：卡利戈", "派遣支援"], anchors.Select(line => line.Text).ToArray());
        // 冒号写成半角也认。
        Assert.Single(ChaosModeTask.FindAnimatedPageAnchors([Box("闪光:瑟克洛斯", 0.41, 0.857, 0.181, 0.053)], Width, Height));
    }

    [Fact]
    public async Task FlashTargetClickPassesWhenOnlyTheAnimationChanged()
    {
        // 实机 23:48:02.176：帧龄 756 ms、整屏差异 39.2 被第一道复核拦下。这里整屏差异 ≈ 39，锚点不动。
        var harness = FlashHarness(withAnchor: true, fresh: Page(background: 79, anchor: true));

        Assert.True(await harness.RunAsync());

        var click = Assert.Single(harness.Input.Clicks);
        Assert.InRange(click.X, 0.70 - 0.0975 - 0.004, 0.70 - 0.0975 + 0.004);
        Assert.True(harness.Logged("[click] verify-anchor-ok msg=\"选择 target 卡牌\""));
        Assert.True(harness.Logged("动画页面按锚点判断：「查看原件」0.0，平均 0.0 ≤ 40（整屏差异 39.0 不作数）"));
        Assert.False(harness.Logged("verify-changed"));
        Assert.Equal(0, harness.State.ConsecutiveStaleClickBlocks);
    }

    [Fact]
    public async Task FlashTargetClickIsBlockedWhenTheAnchorTextIsGone()
    {
        // 真正换页（闪光页已经切到「点击屏幕可关闭」或战斗）：右上角「查看原件」没了。
        var harness = FlashHarness(withAnchor: true, fresh: Page(background: 79, anchor: false));

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Clicks);
        Assert.True(harness.Logged("[click] verify-anchor-changed msg=\"选择 target 卡牌\""));
        Assert.True(harness.Logged("判定已换页，放弃本次点击，等新帧重新判断（连续第 1 次）"));
        Assert.Equal(1, harness.State.ConsecutiveStaleClickBlocks);
        Assert.True(harness.State.LastClickBlocked);
    }

    [Fact]
    public async Task ThirdConsecutiveAnchorChangeStillClicksSoThePageCannotStall()
    {
        var harness = FlashHarness(withAnchor: true, fresh: Page(background: 79, anchor: false));
        harness.State.ConsecutiveStaleClickBlocks = 2;

        Assert.True(await harness.RunAsync());

        Assert.Single(harness.Input.Clicks);
        Assert.True(harness.Logged("[click] verify-anchor-force"));
        Assert.True(harness.Logged("为避免停摆仍执行点击「选择 target 卡牌」"));
        Assert.Equal(0, harness.State.ConsecutiveStaleClickBlocks);
    }

    [Theory]
    [InlineData(79, true)]
    [InlineData(106, false)]
    public async Task WithoutAnchorsTheAnimatedPageUsesTheHigherScreenThreshold(byte freshBackground, bool clicks)
    {
        // 「查看原件」认出来了，但决策帧上那一块没有可比的笔画（对比度不够）：没有可用锚点，
        // 按动画页面整屏阈值判断，整屏差异 39 ≤ 50 放行，66 > 50 拦下。
        var harness = FlashHarness(
            withAnchor: true,
            fresh: Page(background: freshBackground, anchor: false),
            decision: Page(background: 40, anchor: false));

        Assert.True(await harness.RunAsync());

        Assert.Equal(clicks ? 1 : 0, harness.Input.Clicks.Count);
        Assert.True(harness.Logged(clicks ? "[click] verify-animated-ok" : "[click] verify-animated-changed"));
        Assert.True(harness.Logged("动画页面没有可用锚点，按动画页面整屏阈值判断"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RestClickComparesTheFixedBottomRightButton(bool dialogOpened, bool clicks)
    {
        // 休息页整个场景左右晃（这里整屏变亮 39），右下角「派遣支援」按钮不动 → 点；
        // 中心确认弹窗已经盖上来（整屏变暗，按钮文字也暗了）→ 拦。
        var matcher = new RegionFeatureMatcher();
        matcher.AddRel("rest", 0.267, 0.70);
        IReadOnlyList<OcrTextLine> lines = [LineRel("免费", 0.25, 0.78), Box("派遣支援", 0.884, 0.903, 0.078, 0.047)];
        var decision = Page(background: 40, anchor: false);
        PaintStripes(decision, RestButtonX, RestButtonY, RestButtonWidth, RestButtonHeight, 240);
        var fresh = Page(background: dialogOpened ? (byte)15 : (byte)79, anchor: false);
        PaintStripes(fresh, RestButtonX, RestButtonY, RestButtonWidth, RestButtonHeight, dialogOpened ? (byte)110 : (byte)240);
        var frames = new ScriptedFrames(index => index == 0 ? decision : fresh)
        {
            Age = TimeSpan.FromMilliseconds(800),
            Peeked = fresh
        };
        var harness = new Harness(frames, matcher, Ocr([.. lines]));
        harness.State.FlashOrRest = true;

        Assert.True(await harness.RunAsync());

        Assert.Equal(clicks ? 1 : 0, harness.Input.Clicks.Count);
        Assert.True(harness.Logged(clicks
            ? "[click] verify-anchor-ok msg=\"检测到休息界面，点击休息\""
            : "[click] verify-anchor-changed msg=\"检测到休息界面，点击休息\""));
        Assert.True(harness.Logged("动画页面按锚点判断：「派遣支援」"));
    }

    [Fact]
    public async Task NonAnimatedClicksStillUseTheScreenThreshold()
    {
        // 「离开」不是动画页面：整屏差异 39 > 35 照旧放弃，即使画面上有「查看原件」也不看锚点。
        IReadOnlyList<OcrTextLine> lines =
        [
            LineRel("离开", 0.945, 0.918, width: 70, height: 40),
            LineRel("查看原件", 0.890, 0.051)
        ];
        var harness = new Harness(
            new ScriptedFrames(index => index == 0 ? Page(background: 40, anchor: true) : Page(background: 79, anchor: true)) { Age = TimeSpan.FromMilliseconds(800) },
            new RegionFeatureMatcher(),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Empty(harness.Input.Clicks);
        Assert.True(harness.Logged("[click] verify-changed msg=\"检测到离开按钮\""));
        Assert.False(harness.Logged("verify-anchor"));
        Assert.False(harness.Logged("verify-animated"));
    }

    [Fact]
    public async Task CloseScreenClickIsTreatedAsAnimatedSinceTheLiveRun1229()
    {
        // 实机 2026-12-29：「点击屏幕可关闭」页被拦 22 次、8 秒内全部重点成功，按动画页面处理：
        // 没有锚点规则时用整屏阈值 50，差异 39 放行。
        IReadOnlyList<OcrTextLine> lines = [LineRel("点击屏幕可关闭", 0.501, 0.936, width: 195, height: 36)];
        var harness = new Harness(
            new ScriptedFrames(index => index == 0 ? Page(background: 40, anchor: true) : Page(background: 79, anchor: true)) { Age = TimeSpan.FromMilliseconds(800) },
            new RegionFeatureMatcher(),
            Ocr([.. lines]));

        Assert.True(await harness.RunAsync());

        Assert.Single(harness.Input.Clicks);
        Assert.True(harness.Logged("verify-animated"));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>闪光效果页（同 ChaosSelectCardFlashFixTests）：三张大卡 + target 特征；第 0 次取帧是决策帧（帧龄 800 ms），第 1 次是复核截图。</summary>
    private static Harness FlashHarness(bool withAnchor, BgraFrame fresh, BgraFrame? decision = null)
    {
        var matcher = new RegionFeatureMatcher();
        var lines = new List<OcrTextLine>();
        if (withAnchor)
        {
            lines.Add(LineRel("查看原件", 0.890, 0.051));
        }

        BigCard(matcher, lines, "attack", 0.10, 0.30, "斩击", "攻击", "斩击描述一");
        BigCard(matcher, lines, "skill", 0.40, 0.30, "剑雨", "技能", "剑雨描述二");
        BigCard(matcher, lines, "enhance", 0.70, 0.30, "防御", "强化", "防御描述三");
        matcher.AddRel("target", 0.70, 0.25);
        decision ??= Page(background: 40, anchor: true);
        var frames = new ScriptedFrames(index => index == 0 ? decision : fresh)
        {
            Age = TimeSpan.FromMilliseconds(800),
            Peeked = fresh
        };
        return new Harness(frames, matcher, Ocr([.. lines]), ("闪光优先级", new[] { "剑雨描述二" }));
    }

    /// <summary>
    /// 合成画面：整屏是 <paramref name="background"/> 的灰，卡面区域再亮 60；<paramref name="anchor"/> 时在「查看原件」框里画
    /// 隔列的白色竖条（笔画，亮度 230）。背景从 40 变 79：整屏签名差异约 39，笔画像素不变。
    /// </summary>
    private static BgraFrame Page(byte background, bool anchor)
    {
        var pixels = new byte[Width * Height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = background;
            pixels[index + 1] = background;
            pixels[index + 2] = background;
            pixels[index + 3] = 255;
        }

        var frame = new BgraFrame(Width, Height, pixels);
        Paint(frame, 160, 225, 1280, 450, (byte)Math.Min(255, background + 60));
        if (anchor)
        {
            for (var column = 0; column < AnchorWidth; column += 2)
            {
                Paint(frame, AnchorX + column, AnchorY, 1, AnchorHeight, 230);
            }
        }

        return frame;
    }

    // 休息页右下角「派遣支援」框：collect 数据 (0.884, 0.903) 起、0.078 × 0.047。
    private const int RestButtonX = 1414;
    private const int RestButtonY = 813;
    private const int RestButtonWidth = 125;
    private const int RestButtonHeight = 42;

    private static void PaintStripes(BgraFrame frame, int x, int y, int width, int height, byte value)
    {
        for (var column = 0; column < width; column += 2)
        {
            Paint(frame, x + column, y, 1, height, value);
        }
    }

    private static void Paint(BgraFrame frame, int x, int y, int width, int height, byte value)
    {
        for (var row = y; row < y + height; row++)
        {
            var offset = ((row * Width) + x) * 4;
            for (var column = 0; column < width; column++)
            {
                frame.Pixels[offset] = value;
                frame.Pixels[offset + 1] = value;
                frame.Pixels[offset + 2] = value;
                offset += 4;
            }
        }
    }

    private static void BigCard(
        RegionFeatureMatcher matcher,
        List<OcrTextLine> lines,
        string feature,
        double x,
        double y,
        string name,
        string type,
        string description)
    {
        matcher.AddRel(feature, x, y);
        lines.Add(LineRel(name, x + 0.065, y - 0.0405));
        lines.Add(LineRel(type, x + 0.0605, y + 0.002, width: 60));
        lines.Add(LineRel(description, x + 0.0465, y + 0.3045, width: 120));
    }

    private static OcrTextLine LineRel(string text, double x, double y, int width = 80, int height = 24)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round(x * Width) - (width / 2),
                (int)Math.Round(y * Height) - (height / 2),
                width,
                height));

    private static OcrTextLine Box(string text, double left, double top, double width, double height)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round(left * Width),
                (int)Math.Round(top * Height),
                (int)Math.Round(width * Width),
                (int)Math.Round(height * Height)));

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private sealed class Harness
    {
        public Harness(
            ScriptedFrames frames,
            IFeatureMatcher matcher,
            OcrFrameResult ocr,
            params (string Key, object Value)[] config)
        {
            Context = new TaskContext(
                "w6-animated-click",
                UiProfile.WindowsPc,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                frames,
                Input,
                taskConfig: config.ToDictionary(entry => entry.Key, entry => entry.Value),
                ocr: new FixedOcr(ocr),
                featureMatcher: matcher);
        }

        public RecordingInput Input { get; } = new();

        public TaskContext Context { get; }

        public ChaosModeTask Task { get; } = new();

        public ChaosRunState State => Task.RunState;

        public async Task<bool> RunAsync()
            => await Task.RunOnceAsync(Context, CancellationToken.None);

        public bool Logged(string text)
            => Context.GetRecentLogs().Any(log => log.Contains(text, StringComparison.Ordinal));
    }

    private sealed class FixedOcr(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    /// <summary>按取帧次数给画面（第 0 次是决策帧）；拍摄时间 = 现在 − <see cref="Age"/>；<see cref="Peeked"/> 是第二道检查看到的帧。</summary>
    private sealed class ScriptedFrames(Func<int, BgraFrame> frameAt)
        : IFrameSource, IFrameSourceCaptureNow, IFrameSourceSnapshot
    {
        private int _captures;
        private long _sequence = 1000;

        public TimeSpan Age { get; set; } = TimeSpan.Zero;

        public BgraFrame? Peeked { get; set; }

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

        public FrameLease? TryPeekLatest()
            => Peeked is { } peeked ? new Lease(peeked, _sequence + 1, DateTimeOffset.Now) : null;

        private Lease Next()
        {
            var frame = frameAt(_captures++);
            return new Lease(frame, ++_sequence, DateTimeOffset.Now - Age);
        }
    }

    private sealed class Lease(BgraFrame frame, long sequence, DateTimeOffset capturedAt)
        : FrameLease(sequence, capturedAt, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class RegionFeatureMatcher : IFeatureMatcher
    {
        private readonly Dictionary<string, List<FeatureBox>> _boxes = new(StringComparer.Ordinal);

        public RegionFeatureMatcher AddRel(string name, double x, double y, double confidence = 0.99, int size = 40)
        {
            if (!_boxes.TryGetValue(name, out var list))
            {
                list = [];
                _boxes[name] = list;
            }

            list.Add(new FeatureBox(
                name,
                (int)Math.Round(x * Width) - (size / 2),
                (int)Math.Round(y * Height) - (size / 2),
                size,
                size,
                confidence));
            return this;
        }

        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
        {
            if (!_boxes.TryGetValue(featureName, out var list))
            {
                return [];
            }

            return list
                .Where(box => region is null
                              || (box.CenterX(frame.Width) >= region.Left
                                  && box.CenterX(frame.Width) <= region.Right
                                  && box.CenterY(frame.Height) >= region.Top
                                  && box.CenterY(frame.Height) <= region.Bottom))
                .Where(box => threshold is null || box.Confidence >= threshold.Value)
                .ToArray();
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

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
