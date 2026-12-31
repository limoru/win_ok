using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W5（实机 2026-12-29 00:11:20–24，issues-1229\a\logs）：点刷存档主战员那一行后第一帧画面滞后，需要的装备被提炼。
/// <list type="number">
/// <item>00:11:20.749 帧 #33：「1号位装备「厄律西克同的破灭」(史诗) 优于当前装备「未知」(普通)，原因=品质史诗高于普通，
///   安装给刷存档主战员（第3号）」，点 (0.756, 0.767)。</item>
/// <item>00:11:23.354 帧 #36：画面和点击前一样，「确认按钮为灰色（未选中主战员），置信度=0.9887」→「回到选人重新选择」，
///   装备记录回退成「1号位：空」。</item>
/// <item>00:11:24.646 帧 #37：第 3 行已选中（「+30」），1 号位品质检测 RGB=(66, 52, 63) 识别成「传说」→
///   「1号位无需替换当前装备「」(品质史诗不高于传说)」→ 00:11:24.801 点「提炼」。</item>
/// </list>
/// 页面布局同 <see cref="ChaosUnneededEquipmentTeammateTests"/>（3 行等级标签中心 y = 340 / 470 / 600），不用真实截图和真实输入。
/// </summary>
public sealed class ChaosTargetMemberInstallLagTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;
    private const string Candidate = "厄律西克同的破灭";

    private static readonly int[] MemberTagTop = [330, 460, 590];
    private const int MemberTagLeft = 980;

    private static readonly RelativePoint RefinePoint = new(0.65, 0.93);
    private static readonly RelativePoint ConfirmPoint = new(0.921, 0.931);

    private static readonly Dictionary<string, object> Priorities = new()
    {
        ["装备1号位优先级"] = new[] { "蚀化臂铠" },
        ["装备2号位优先级"] = new[] { "拷问工具箱" },
        ["装备3号位优先级"] = new[] { "异象石碑" },
        // 这组测试的候选「厄律西克同的破灭」不在优先级里，按品质装给刷存档主战员（当时的规则）。用户 2026-12-31 起开着
        // 「不需要的装备分给队友」时不在优先级里的不给刷存档主战员，所以这里关掉开关，只测选人后画面滞后的处理。
        [ChaosEquipmentLogic.UnneededEquipmentToTeammateKey] = false
    };

    [Fact]
    public async Task LiveRun001120StaleGreyFrameAfterPickingTheTargetWaitsAndThenConfirms()
    {
        var scene = Scene.Create();

        // 帧 #33：1 号位实时取色「普通」，候选史诗 → 装给刷存档主战员（第 3 号），点那一行。
        Assert.True(await scene.RunAsync());
        AssertSingleClick(scene.Input, MemberClickPoint(2));
        Assert.Equal(Candidate, scene.Task.RunState.EquipmentNames[0]);
        Assert.Contains(scene.Logs, log => log.Contains("原因=品质史诗高于普通，安装给刷存档主战员（第3号）", StringComparison.Ordinal));

        // 帧 #36：画面还没刷新，确认按钮仍是灰色 → 先再等一帧，不回退装备记录。
        scene.ShowFooterConfirm(enabled: false);
        Assert.True(await scene.RunAsync());
        Assert.Single(scene.Input.Clicks);
        Assert.Contains(scene.Logs, log => log.Contains("选中刷存档主战员（第3号）后确认按钮仍为灰色，可能画面还没刷新，再等一帧", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Logs, log => log.Contains("回到选人重新选择", StringComparison.Ordinal));
        Assert.True(scene.Task.RunState.EquipmentInstallAwaitingConfirm);
        Assert.Equal(Candidate, scene.Task.RunState.EquipmentNames[0]);

        // 帧 #37：第 3 行已选中，高亮把 1 号位取色变成「传说」，确认按钮变橙色 → 点确认，不重新判定品质、不提炼。
        scene.PaintTargetSlot1("传说");
        scene.ShowFooterConfirm(enabled: true);
        Assert.True(await scene.RunAsync());
        Assert.Equal(2, scene.Input.Clicks.Count);
        AssertPoint(ConfirmPoint, scene.Input.Clicks[1], tolerance: 0.02);
        Assert.Equal(1, scene.Task.RunState.EquipmentInstallConfirmAttempts);
        Assert.Equal(Candidate, scene.Task.RunState.EquipmentNames[0]);
        Assert.DoesNotContain(scene.Input.Clicks, click => IsNear(click, RefinePoint));
        Assert.DoesNotContain(scene.Logs, log => log.Contains("点击「提炼」", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Logs, log => log.Contains("品质史诗不高于传说", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterTwoGreyFramesTheReselectionKeepsTheDecisionMadeBeforeTheClick()
    {
        // 连续 2 帧灰色才判定没选中、回退装备记录；回到选人那一帧该行已高亮（1 号位取色「传说」），
        // 仍按点击前的决定再点第 3 号，不判成「品质史诗不高于传说」、不提炼也不分给队友。
        var scene = Scene.Create();
        Assert.True(await scene.RunAsync());

        scene.ShowFooterConfirm(enabled: false);
        Assert.True(await scene.RunAsync());
        Assert.True(await scene.RunAsync());
        Assert.Contains(scene.Logs, log => log.Contains("安装装备确认按钮为灰色（未选中主战员），回到选人重新选择", StringComparison.Ordinal));
        Assert.Equal(string.Empty, scene.Task.RunState.EquipmentNames[0]);
        Assert.Equal("普通", scene.Task.RunState.EquipmentQualities[0]);

        scene.PaintTargetSlot1("传说");
        scene.HideFooterConfirm();
        Assert.True(await scene.RunAsync());

        Assert.Equal(2, scene.Input.Clicks.Count);
        AssertPoint(MemberClickPoint(2), scene.Input.Clicks[1]);
        Assert.Contains(scene.Logs, log => log.Contains("沿用点击前的决定（原因=品质史诗高于普通）", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Logs, log => log.Contains("品质史诗不高于传说", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Logs, log => log.Contains("分给第", StringComparison.Ordinal));
        Assert.Equal(Candidate, scene.Task.RunState.EquipmentNames[0]);
        // 装备位记录没有按高亮后的取色刷新：回退用的「点击前」品质仍是「普通」。
        Assert.Equal("普通", scene.Task.RunState.PendingEquipmentInstall!.PreviousQuality);
        Assert.Equal(1, scene.Task.RunState.TargetInstallDecision!.Reuses);
    }

    [Fact]
    public async Task TheKeptDecisionIsDroppedAfterTwoReusesAndTheCurrentScreenDecides()
    {
        // 安全阀：同一件装备按点击前的决定又点了 2 次还是灰色，第 4 次按当前画面重新判定（这里会判成不需要）。
        var scene = Scene.Create();
        scene.ShowFooterConfirm(enabled: false);
        Assert.True(await scene.RunAsync());
        scene.PaintTargetSlot1("传说");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.True(await scene.RunAsync()); // 第 1 帧灰色：等
            Assert.True(await scene.RunAsync()); // 第 2 帧灰色：回到选人
            Assert.True(await scene.RunAsync()); // 沿用决定再点第 3 号
        }

        Assert.True(await scene.RunAsync());
        Assert.True(await scene.RunAsync());
        Assert.Equal(3, scene.Input.Clicks.Count(click => IsNear(click, MemberClickPoint(2))));
        Assert.True(await scene.RunAsync());

        Assert.Contains(scene.Logs, log => log.Contains("已按点击前的决定点了3次刷存档主战员（第3号）仍没装上，这次按当前画面重新判定", StringComparison.Ordinal));
        Assert.Contains(scene.Logs, log => log.Contains("品质史诗不高于传说", StringComparison.Ordinal));
        Assert.Null(scene.Task.RunState.TargetInstallDecision);
    }

    [Fact]
    public async Task ADifferentEquipmentIsJudgedFromTheCurrentScreen()
    {
        // 记下的决定只属于这一件装备：换了一件（OCR 名不同）就按实时颜色重新判定。
        var scene = Scene.Create();
        Assert.True(await scene.RunAsync());
        scene.ShowFooterConfirm(enabled: false);
        Assert.True(await scene.RunAsync());
        Assert.True(await scene.RunAsync());
        Assert.NotNull(scene.Task.RunState.TargetInstallDecision);

        scene.ReplaceCandidate("蚀化臂铠");
        scene.HideFooterConfirm();
        Assert.True(await scene.RunAsync());
        Assert.DoesNotContain(scene.Logs, log => log.Contains("沿用点击前的决定", StringComparison.Ordinal));
        Assert.Equal("0|蚀化臂铠", scene.Task.RunState.TargetInstallDecision!.CandidateKey);
    }

    [Fact]
    public async Task InstallingTheEquipmentClearsTheKeptDecision()
    {
        var scene = Scene.Create();
        Assert.True(await scene.RunAsync());
        Assert.NotNull(scene.Task.RunState.TargetInstallDecision);

        // 确认之后离开安装页（换成别的页面）：装上了，决定清空。
        scene.ShowFooterConfirm(enabled: true);
        Assert.True(await scene.RunAsync());
        scene.LeaveInstallPage();
        // 确认之后 3 帧内只放行装备 / 获得奖励等路由（路由组「安装装备确认」）；之后「离开」页面的路由才认得出来。
        for (var frame = 0; frame < 5 && scene.Task.RunState.EquipmentInstallAwaitingConfirm; frame++)
        {
            await scene.RunAsync();
        }

        Assert.True(
            scene.Task.RunState.TargetInstallDecision is null,
            string.Join(Environment.NewLine, scene.Logs.TakeLast(15)));
        Assert.False(scene.Task.RunState.EquipmentInstallAwaitingConfirm);
    }

    [Fact]
    public void ResettingTheRunClearsTheKeptDecision()
    {
        var state = new ChaosRunState
        {
            TargetInstallDecision = new EquipmentTargetInstallDecision("0|x", 2, "刷存档主战员（第3号）", "x", [], null, "", "普通", "r", 0),
            TargetInstallGreyConfirmFrames = 1
        };

        state.ResetMission();

        Assert.Null(state.TargetInstallDecision);
        Assert.Equal(0, state.TargetInstallGreyConfirmFrames);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>获得装备页面（「请选择主战员」）：刷存档主战员第 3 号，1 号位空槽、取色「普通」，2/3 号位史诗。</summary>
    private sealed class Scene
    {
        private readonly BgraFrame _frame;
        private readonly List<OcrTextLine> _lines;
        private readonly Dictionary<string, IReadOnlyList<FeatureBox>> _features;
        private readonly MutableOcrProvider _ocr;

        private Scene(BgraFrame frame, List<OcrTextLine> lines, Dictionary<string, IReadOnlyList<FeatureBox>> features)
        {
            _frame = frame;
            _lines = lines;
            _features = features;
            _ocr = new MutableOcrProvider(Ocr([.. lines]));
            var config = new Dictionary<string, object>(Priorities) { ["刷存档主战员"] = "海德玛丽" };
            Context = new TaskContext(
                "target-member-install-lag-test",
                UiProfile.WindowsPc,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                new StaticFrameSource(frame),
                Input,
                taskConfig: config,
                ocr: _ocr,
                featureMatcher: new StaticFeatureMatcher(features));
            Task.RunState.EquipmentRandom = new FirstChoiceRandom();
        }

        public ChaosModeTask Task { get; } = new();
        public RecordingInputSink Input { get; } = new();
        public TaskContext Context { get; }
        public IReadOnlyList<string> Logs => Context.GetRecentLogs();

        public static Scene Create()
        {
            var frame = CreateFrame();
            SetQuality(frame, 0.117, 0.409, "史诗");
            PaintMemberSlot(frame, 2, 0, "普通");
            PaintMemberSlot(frame, 2, 1, "史诗");
            PaintMemberSlot(frame, 2, 2, "史诗");
            PaintMemberSlot(frame, 0, 0, "史诗");
            PaintMemberSlot(frame, 1, 0, "史诗");
            var lines = new List<OcrTextLine>
            {
                LineAt("装备", 0.499, 0.126, 84, 40),
                LineAt("请选择主战员", 0.921, 0.135, 170, 28),
                LineAt(Candidate, 0.343, 0.407, 200, 36),
                LineAt("发动自身攻击卡牌时，有5%概率打击次数增加1", 0.36, 0.58, 300, 30),
                LineAt("提炼", RefinePoint.X, RefinePoint.Y, 80),
                LineAt("安装", 0.78, RefinePoint.Y, 80)
            };
            var features = new Dictionary<string, IReadOnlyList<FeatureBox>>
            {
                ["leveltag"] = MemberTagTop
                    .Select((top, index) => new FeatureBox("leveltag", MemberTagLeft, top, 20, 20, 0.99 - (index * 0.01)))
                    .ToArray(),
                ["target_member_tiny"] = [new FeatureBox("target_member_tiny", 1040, MemberTagTop[2] + 3, 20, 20, 0.68)]
            };
            return new Scene(frame, lines, features);
        }

        public ValueTask<bool> RunAsync() => Task.RunOnceAsync(Context, CancellationToken.None);

        /// <summary>右下角出现「确认」：橙色（启用）或灰色（confirm_button_disabled）。</summary>
        public void ShowFooterConfirm(bool enabled)
        {
            _features.Remove("confirm_button");
            _features.Remove("confirm_button_disabled");
            var name = enabled ? "confirm_button" : "confirm_button_disabled";
            _features[name] = [ConfirmFeature(name)];
            PaintConfirm(_frame, enabled);
            SetLines(_lines.Where(line => line.Text != "确认").Append(LineAt("确认", ConfirmPoint.X, ConfirmPoint.Y, 60)));
        }

        public void HideFooterConfirm()
        {
            _features.Remove("confirm_button");
            _features.Remove("confirm_button_disabled");
            SetLines(_lines.Where(line => line.Text != "确认"));
        }

        /// <summary>刷存档主战员（第 3 号）1 号位的取色（选中高亮后实机读成「传说」）。</summary>
        public void PaintTargetSlot1(string quality) => PaintMemberSlot(_frame, 2, 0, quality);

        public void ReplaceCandidate(string name)
            => SetLines(_lines.Select(line => line.Text == Candidate ? LineAt(name, 0.343, 0.407, 200, 36) : line));

        /// <summary>换成别的页面（右下角只有「离开」，路由 leave）：没有安装装备界面的文字和特征。</summary>
        public void LeaveInstallPage()
        {
            _features.Clear();
            SetLines([LineAt("离开", 0.945, 0.918, 80)]);
        }

        private void SetLines(IEnumerable<OcrTextLine> lines)
        {
            var copy = lines.ToList();
            _lines.Clear();
            _lines.AddRange(copy);
            _ocr.Result = Ocr([.. copy]);
        }
    }

    private static FeatureBox ConfirmFeature(string featureName)
        => new(
            featureName,
            (int)(ConfirmPoint.X * FrameWidth) - 40,
            (int)(ConfirmPoint.Y * FrameHeight) - 20,
            80,
            40,
            0.95);

    private static (double X, double Y) MemberTagCenter(int member)
        => ((MemberTagLeft + 10) / (double)FrameWidth, (MemberTagTop[member] + 10) / (double)FrameHeight);

    private static RelativePoint MemberClickPoint(int member)
        => new(0.756, MemberTagCenter(member).Y);

    /// <summary>装备位检测点：空槽检测点涂成非空槽色，品质检测点按 <paramref name="quality"/> 涂色（同 W4 测试）。</summary>
    private static void PaintMemberSlot(BgraFrame frame, int member, int slot, string quality)
    {
        var (centerX, centerY) = MemberTagCenter(member);
        var probe = ChaosEquipmentLogic.MemberSlotProbePoints(centerX, centerY)[slot];
        SetPixel(frame, probe.EmptyX, probe.EmptyY, 100, 100, 100);
        SetQuality(frame, probe.QualityX, probe.QualityY, quality);
    }

    /// <summary>确认按钮模板框涂成橙色（启用，约 (246,147,63)）或灰色。</summary>
    private static void PaintConfirm(BgraFrame frame, bool enabled)
    {
        var left = (int)(ConfirmPoint.X * FrameWidth) - 40;
        var top = (int)(ConfirmPoint.Y * FrameHeight) - 20;
        var (red, green, blue) = enabled ? ((byte)246, (byte)147, (byte)63) : ((byte)90, (byte)90, (byte)90);
        for (var y = top; y < top + 40; y++)
        {
            for (var x = left; x < left + 80; x++)
            {
                var offset = (y * frame.Stride) + (x * 4);
                frame.Pixels[offset] = blue;
                frame.Pixels[offset + 1] = green;
                frame.Pixels[offset + 2] = red;
            }
        }
    }

    private static void SetQuality(BgraFrame frame, double x, double y, string quality)
    {
        var (red, green, blue) = quality switch
        {
            "普通" => ((byte)61, (byte)76, (byte)138),
            "史诗" => ((byte)160, (byte)88, (byte)69),
            "传说" => ((byte)200, (byte)200, (byte)200),
            _ => ((byte)15, (byte)15, (byte)15)
        };
        SetPixel(frame, x, y, red, green, blue);
    }

    private static void SetPixel(BgraFrame frame, double x, double y, byte red, byte green, byte blue)
    {
        var px = Math.Clamp((int)Math.Round(x * frame.Width), 0, frame.Width - 1);
        var py = Math.Clamp((int)Math.Round(y * frame.Height), 0, frame.Height - 1);
        var offset = (py * frame.Stride) + (px * 4);
        frame.Pixels[offset] = blue;
        frame.Pixels[offset + 1] = green;
        frame.Pixels[offset + 2] = red;
    }

    private static void AssertSingleClick(RecordingInputSink input, RelativePoint expected)
        => AssertPoint(expected, Assert.Single(input.Clicks));

    private static bool IsNear(RelativePoint actual, RelativePoint expected, double tolerance = 0.006)
        => Math.Abs(actual.X - expected.X) <= tolerance && Math.Abs(actual.Y - expected.Y) <= tolerance;

    private static void AssertPoint(RelativePoint expected, RelativePoint actual, double tolerance = 0.006)
        => Assert.True(
            IsNear(actual, expected, tolerance),
            $"点击 ({actual.X:0.000}, {actual.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})。");

    private static OcrFrameResult Ocr(params OcrTextLine[] lines)
        => new(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines);

    private static OcrTextLine LineAt(string text, double relativeX, double relativeY, int width = 160, int height = 30)
        => new(
            text,
            0.99,
            new OcrTextRegion(
                (int)Math.Round((relativeX * FrameWidth) - (width / 2d)),
                (int)Math.Round((relativeY * FrameHeight) - (height / 2d)),
                width,
                height));

    private static BgraFrame CreateFrame()
    {
        var pixels = new byte[FrameWidth * FrameHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 3] = 255;
        }

        return new BgraFrame(FrameWidth, FrameHeight, pixels);
    }

    private sealed class FirstChoiceRandom : Random
    {
        public override int Next(int maxValue) => 0;
    }

    /// <summary>同一张（可以被测试改写的）画面，每次取帧序号递增。</summary>
    private sealed class StaticFrameSource(BgraFrame frame) : IFrameSource
    {
        private long _sequence;

        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<FrameLease>(Next());

        private TestBgraFrameLease Next() => new(frame, Interlocked.Increment(ref _sequence));
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class MutableOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Result { get; set; } = result;

        public OcrFrameResult Recognize(BgraFrame frame) => Result;
    }

    private sealed class StaticFeatureMatcher(
        IReadOnlyDictionary<string, IReadOnlyList<FeatureBox>> boxes) : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => boxes.TryGetValue(featureName, out var matches) ? matches : [];
    }

    private sealed class RecordingInputSink : IInputSink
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
