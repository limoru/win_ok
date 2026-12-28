using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>⚙「存档保留条件」（存档价值（TB）/ 装备满足 / 卡牌满足）。</summary>
public sealed class ChaosArchiveRetentionTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    // 1920×1080 模板位置按 1600×900 缩放后的三个垃圾桶。
    private static readonly FeatureBox Trash1 = new("deletecards", 519, 704, 36, 44, 0.95);
    private static readonly FeatureBox Trash2 = new("deletecards2", 1028, 706, 36, 44, 0.95);
    private static readonly FeatureBox Trash3 = new("deletecards3", 1533, 706, 36, 42, 0.95);
    private static readonly FeatureBox[] Trashes = [Trash1, Trash2, Trash3];

    // ------------------------------------------------------------------ 纯逻辑

    [Theory]
    [InlineData(null, ChaosArchiveRetentionMode.ArchiveValue)]
    [InlineData("", ChaosArchiveRetentionMode.ArchiveValue)]
    [InlineData("存档价值（TB）", ChaosArchiveRetentionMode.ArchiveValue)]
    [InlineData("随便写的", ChaosArchiveRetentionMode.ArchiveValue)]
    [InlineData("装备满足", ChaosArchiveRetentionMode.Equipment)]
    [InlineData(" 卡牌满足 ", ChaosArchiveRetentionMode.Cards)]
    public void ParseModeDefaultsToArchiveValue(string? value, ChaosArchiveRetentionMode expected)
        => Assert.Equal(expected, ChaosArchiveRetentionLogic.ParseMode(value));

    [Fact]
    public void SchemaOffersTheThreeChoicesNextToTheTargetMemberWithArchiveValueAsDefault()
    {
        var group = ChaosModeConfigSchema.Instance.Groups.Single(candidate => candidate.DisplayName == "刷取目标");
        var keys = group.Options.Select(option => option.Key).ToArray();
        Assert.Equal(["刷存档主战员", ChaosArchiveRetentionLogic.ModeKey, "保留大于多少TB的存档"], keys);
        var mode = group.Options.Single(option => option.Key == ChaosArchiveRetentionLogic.ModeKey);
        Assert.Equal(ChaosArchiveRetentionLogic.ArchiveValueChoice, mode.DefaultValue);
        Assert.Equal(["存档价值（TB）", "装备满足", "卡牌满足"], mode.Choices);
        var threshold = group.Options.Single(option => option.Key == "保留大于多少TB的存档");
        Assert.Equal(62000, Convert.ToInt32(threshold.DefaultValue));
    }

    [Fact]
    public void EquipmentIsSatisfiedWhenEverySlotHoldsAListedItemAndEmptyListsAreUnrestricted()
    {
        var verdict = ChaosArchiveRetentionLogic.EvaluateEquipment(
            [("蚀化臂铠", ""), ("任意装备", ""), ("异象石碑", "")],
            [["蚀化臂铠"], [], ["异象石碑", "别的"]],
            engravingKeywords: null);
        Assert.True(verdict.Satisfied);
        Assert.Empty(verdict.Problems);
        Assert.Contains("1号位「蚀化臂铠」", verdict.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void EquipmentFailsWhenASlotIsEmptyOrHoldsAnUnlistedItem()
    {
        var verdict = ChaosArchiveRetentionLogic.EvaluateEquipment(
            [("蚀化臂铠", ""), ("", ""), ("破旧盾牌", "")],
            [["蚀化臂铠"], ["拷问工具箱"], ["异象石碑"]],
            engravingKeywords: null);
        Assert.False(verdict.Satisfied);
        Assert.Equal(
            ["2号位装备「空」不在装备2号位优先级（拷问工具箱）里", "3号位装备「破旧盾牌」不在装备3号位优先级（异象石碑）里"],
            verdict.Problems);
    }

    [Fact]
    public void EquipmentWithEngravingEnabledAlsoNeedsATargetEngravingInEverySlot()
    {
        IReadOnlyList<string?> keywords = ["伤害提升"];
        var withEngraving = ChaosArchiveRetentionLogic.EvaluateEquipment(
            [("蚀化臂铠", "攻击时伤害提升10%"), ("拷问工具箱", "伤害提升5%"), ("异象石碑", "伤害提升")],
            [["蚀化臂铠"], ["拷问工具箱"], ["异象石碑"]],
            keywords);
        Assert.True(withEngraving.Satisfied);

        var missing = ChaosArchiveRetentionLogic.EvaluateEquipment(
            [("蚀化臂铠", "攻击时伤害提升10%"), ("拷问工具箱", "防御"), ("异象石碑", "伤害提升")],
            [["蚀化臂铠"], ["拷问工具箱"], ["异象石碑"]],
            keywords);
        Assert.False(missing.Satisfied);
        Assert.Equal(["2号位「拷问工具箱」没有命中任何目标刻印"], missing.Problems);
    }

    [Fact]
    public void CardsNeedAtLeastOneRecordedFlash()
    {
        var verdict = ChaosArchiveRetentionLogic.EvaluateCards([], ["剑雨"]);
        Assert.False(verdict.Satisfied);
        Assert.Equal("本局没有记录到「闪光卡牌列表」里的卡牌闪光", verdict.Summary);
    }

    [Fact]
    public void CardsAreSatisfiedWhenEveryListedFlashHitsAnyPriorityEntry()
    {
        var verdict = ChaosArchiveRetentionLogic.EvaluateCards(
            [
                Flash("剑雨", "剑雨感应：生成2张极光剑", "剑雨感应：生成2张极光剑"),
                Flash("一缕光芒", "伤害216%", "缕光芒216%"),
                // 不在闪光卡牌列表里的卡（别的主战员的卡）不参与判断。
                Flash("水之伞", "随便", null)
            ],
            ["剑雨", "缕光芒"]);
        Assert.True(verdict.Satisfied);
        Assert.Contains("剑雨✓", verdict.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("水之伞", verdict.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void CardsFailWhenAnyListedFlashMissesThePriority()
    {
        var verdict = ChaosArchiveRetentionLogic.EvaluateCards(
            [Flash("剑雨", "剑雨感应：生成2张极光剑", "剑雨感应"), Flash("展开极光", "伤害70%", null)],
            ["剑雨", "展开极光"]);
        Assert.False(verdict.Satisfied);
        var problem = Assert.Single(verdict.Problems);
        Assert.Equal("「展开极光」的闪光「伤害70%」没有命中闪光优先级", problem);
    }

    [Fact]
    public void CardsCountTheGameTargetCardAndUseAllFlashesWhenTheListIsEmpty()
    {
        var target = new ChaosFlashRecord("剑雨", "目标闪光", null, ChaosFlashRecord.TargetSource);
        Assert.True(ChaosArchiveRetentionLogic.EvaluateCards([target], []).Satisfied);
        Assert.False(ChaosArchiveRetentionLogic.EvaluateCards([target, Flash("水之伞", "x", null)], []).Satisfied);
    }

    [Theory]
    [InlineData(new[] { false, true, false }, new double[] { 0, 0, 0 }, 1)]
    [InlineData(new[] { true, true, false }, new double[] { 0, 0, 0 }, null)]
    [InlineData(new[] { false, true, false }, new double[] { 0.9, 0.62, 0 }, null)]
    [InlineData(new[] { false, true, false }, new double[] { 0, 0.9, 0.62 }, 1)]
    [InlineData(new[] { false, false, false }, new double[] { 0.75, 0.5, 0 }, 0)]
    [InlineData(new[] { false, false, false }, new double[] { 0.65, 0, 0 }, null)]
    [InlineData(new[] { false, false, false }, new double[] { 0.8, 0.75, 0 }, null)]
    [InlineData(new[] { false, false, false }, new double[] { 0, 0, 0 }, null)]
    public void IdentifyTargetColumnNeedsAUniqueNameOrAClearAvatar(bool[] names, double[] scores, int? expected)
    {
        var columns = names
            .Select((name, index) => new ChaosArchiveColumnEvidence(name, scores[index] > 0 ? scores[index] : null))
            .ToArray();
        Assert.Equal(expected, ChaosArchiveRetentionLogic.IdentifyTargetColumn(columns));
    }

    // ------------------------------------------------------------------ 单局记录

    [Fact]
    public void AFreshStateIsNotObservedFromStartUntilAMissionReset()
    {
        var state = new ChaosRunState();
        Assert.False(state.MissionObservedFromStart);
        Assert.Null(state.ResolveFinishedRunEvidence());
        state.ResetMission();
        Assert.True(state.MissionObservedFromStart);
    }

    [Fact]
    public void LayerResetKeepsFlashRecordsAndTheObservedFlag()
    {
        var state = new ChaosRunState();
        state.ResetMission();
        state.RecordFlash(Flash("剑雨", "描述", "剑雨"));
        state.EquipmentNames[0] = "蚀化臂铠";
        state.ResetLayer();
        Assert.True(state.MissionObservedFromStart);
        Assert.True(state.FlashRecords.ContainsKey("剑雨"));
        Assert.Equal("蚀化臂铠", state.EquipmentNames[0]);
    }

    [Fact]
    public void MissionResetSnapshotsTheFinishedRunForTheArchivePage()
    {
        var state = new ChaosRunState();
        state.ResetMission();
        state.NodeCount = 4;
        state.EquipmentNames[1] = "拷问工具箱";
        state.RecordFlash(Flash("剑雨", "描述", "剑雨"));

        // 「探险结果」：单局状态被重置，但「存储数据收集完成」还要判断刚结束的那一局。
        state.ResetMission();
        Assert.Empty(state.FlashRecords);
        Assert.Equal(string.Empty, state.EquipmentNames[1]);
        var evidence = Assert.IsType<ChaosArchiveEvidence>(state.ResolveFinishedRunEvidence());
        Assert.True(evidence.ObservedFromStart);
        Assert.Equal("拷问工具箱", evidence.EquipmentNames[1]);
        Assert.Equal("剑雨", Assert.Single(evidence.Flashes).CardName);

        // 「进入」新一局：没有进度的重置不覆盖快照。
        state.ResetMission();
        Assert.Equal("拷问工具箱", state.ResolveFinishedRunEvidence()!.EquipmentNames[1]);

        // 新一局有进度后用当前记录。
        state.NodeCount = 1;
        Assert.Equal(string.Empty, state.ResolveFinishedRunEvidence()!.EquipmentNames[1]);
    }

    [Fact]
    public void TheRunInProgressWhenTheTaskStartedIsNotObservedFromStart()
    {
        var state = new ChaosRunState { NodeCount = 3 };
        state.EquipmentNames[0] = "蚀化臂铠";
        state.ResetMission();
        Assert.False(state.ResolveFinishedRunEvidence()!.ObservedFromStart);
    }

    // ------------------------------------------------------------------ 「存储数据收集完成」页面

    [Fact]
    public async Task ArchiveValueModeIsUnchanged()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "50000TB"), ValueLine(Trash2, "90000TB")),
            input,
            matcher: TrashMatcher(Trash1, Trash2));
        var task = new ChaosModeTask();
        await task.RunOnceAsync(context, CancellationToken.None);
        AssertSingleClickAt(input, Center(Trash1));
    }

    [Fact]
    public async Task EquipmentSatisfiedKeepsTheTargetArchiveAndDeletesAnother()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(
                ValueLine(Trash1, "90000TB"),
                ValueLine(Trash2, "10TB"),
                ValueLine(Trash3, "90000TB"),
                LineAt("海德玛丽", 0.20, 0.30, width: 120)),
            input,
            Config(ChaosArchiveRetentionLogic.EquipmentChoice),
            TrashMatcher(Trashes));
        var task = ObservedTask();
        SetTargetEquipment(task.RunState, "蚀化臂铠", "拷问工具箱", "异象石碑");
        await task.RunOnceAsync(context, CancellationToken.None);
        // 第 1 个是刷存档主战员（价值再高也不看），删第 2 个。
        AssertSingleClickAt(input, Center(Trash2));
        Assert.NotNull(task.RunState.StorageDeleteClickedAt);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("存档是第1个，保留它", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EquipmentNotSatisfiedDeletesEveryArchiveEvenWithHighValue()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "99999TB"), ValueLine(Trash2, "99999TB"), LineAt("海德玛丽", 0.20, 0.30, width: 120)),
            input,
            Config(ChaosArchiveRetentionLogic.EquipmentChoice),
            TrashMatcher(Trash1, Trash2));
        var task = ObservedTask();
        SetTargetEquipment(task.RunState, "蚀化臂铠", "破旧盾牌", "异象石碑");
        await task.RunOnceAsync(context, CancellationToken.None);
        AssertSingleClickAt(input, Center(Trash1));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("2号位装备「破旧盾牌」不在装备2号位优先级", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SatisfiedButUnidentifiedTargetKeepsAllArchives()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "10TB"), ValueLine(Trash2, "10TB")),
            input,
            Config(ChaosArchiveRetentionLogic.EquipmentChoice),
            TrashMatcher(Trash1, Trash2));
        var task = ObservedTask();
        SetTargetEquipment(task.RunState, "蚀化臂铠", "拷问工具箱", "异象石碑");
        await task.RunOnceAsync(context, CancellationToken.None);
        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("认不出哪一个是刷存档主战员「海德玛丽」的存档", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AvatarTemplateIdentifiesTheTargetArchiveWhenTheNameIsNotRead()
    {
        var input = new RecordingInputSink();
        var avatar = new FeatureBox("target_member", 1200, 200, 100, 100, 0.85);
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "10TB"), ValueLine(Trash2, "10TB"), ValueLine(Trash3, "10TB")),
            input,
            Config(ChaosArchiveRetentionLogic.CardsChoice, ("闪光卡牌列表", new[] { "剑雨" })),
            TrashMatcher([.. Trashes, avatar]));
        var task = ObservedTask();
        task.RunState.NodeCount = 3;
        task.RunState.RecordFlash(Flash("剑雨", "剑雨感应：生成2张极光剑", "剑雨感应"));
        await task.RunOnceAsync(context, CancellationToken.None);
        // 头像在第 3 列（x≈0.78），保留第 3 个，先删第 1 个。
        AssertSingleClickAt(input, Center(Trash1));
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("存档是第3个", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CardsNotSatisfiedDeleteTheTargetArchiveToo()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "99999TB"), LineAt("海德玛丽", 0.20, 0.30, width: 120)),
            input,
            Config(ChaosArchiveRetentionLogic.CardsChoice, ("闪光卡牌列表", new[] { "剑雨" })),
            TrashMatcher(Trash1));
        var task = ObservedTask();
        task.RunState.NodeCount = 3;
        task.RunState.RecordFlash(Flash("剑雨", "随机到的效果", null));
        await task.RunOnceAsync(context, CancellationToken.None);
        AssertSingleClickAt(input, Center(Trash1));
    }

    [Fact]
    public async Task ARunNotObservedFromItsStartKeepsAllArchives()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "10TB"), LineAt("海德玛丽", 0.20, 0.30, width: 120)),
            input,
            Config(ChaosArchiveRetentionLogic.EquipmentChoice),
            TrashMatcher(Trash1));
        // 任务中途接手：没有经历过单局重置。
        var task = new ChaosModeTask();
        SetTargetEquipment(task.RunState, "破旧盾牌", "", "");
        await task.RunOnceAsync(context, CancellationToken.None);
        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("不是从这一局开头就在运行", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnreadableArchiveValueIsNeverDeleted()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash2, "10TB"), LineAt("海德玛丽", 0.50, 0.30, width: 120)),
            input,
            Config(ChaosArchiveRetentionLogic.EquipmentChoice),
            TrashMatcher(Trash1, Trash2));
        var task = ObservedTask();
        SetTargetEquipment(task.RunState, "蚀化臂铠", "拷问工具箱", "异象石碑");
        await task.RunOnceAsync(context, CancellationToken.None);
        // 第 2 个是刷存档主战员；第 1 个读不到价值，不删。
        Assert.Empty(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("deletecards未识别到存档价值", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSnapshotFromTheExpeditionResultIsUsed()
    {
        var input = new RecordingInputSink();
        var context = CreateContext(
            PageOcr(ValueLine(Trash1, "10TB"), ValueLine(Trash2, "10TB"), LineAt("海德玛丽", 0.50, 0.30, width: 120)),
            input,
            Config(ChaosArchiveRetentionLogic.EquipmentChoice),
            TrashMatcher(Trash1, Trash2));
        var task = ObservedTask();
        SetTargetEquipment(task.RunState, "蚀化臂铠", "拷问工具箱", "异象石碑");
        task.RunState.ResetMission();
        await task.RunOnceAsync(context, CancellationToken.None);
        AssertSingleClickAt(input, Center(Trash1));
    }

    // ------------------------------------------------------------------ 辅助方法

    private static ChaosFlashRecord Flash(string card, string description, string? matched)
        => new(card, description, matched, matched is null ? ChaosFlashRecord.RandomSource : ChaosFlashRecord.PrioritySource);

    /// <summary>经历过一次单局重置（程序从这一局开头就在运行）。</summary>
    private static ChaosModeTask ObservedTask()
    {
        var task = new ChaosModeTask();
        task.RunState.ResetMission();
        return task;
    }

    private static void SetTargetEquipment(ChaosRunState state, string first, string second, string third)
    {
        state.EquipmentNames[0] = first;
        state.EquipmentNames[1] = second;
        state.EquipmentNames[2] = third;
    }

    private static Dictionary<string, object> Config(string mode, params (string Key, object Value)[] extra)
    {
        var config = new Dictionary<string, object> { [ChaosArchiveRetentionLogic.ModeKey] = mode };
        foreach (var (key, value) in extra)
        {
            config[key] = value;
        }

        return config;
    }

    private static RelativePoint Center(FeatureBox box)
        => new((box.X + (box.Width / 2d)) / FrameWidth, (box.Y + (box.Height / 2d)) / FrameHeight);

    private static OcrTextLine ValueLine(FeatureBox trash, string text)
    {
        var center = Center(trash);
        return LineAt(text, center.X - 0.107, center.Y - 0.025, width: 100);
    }

    private static OcrFrameResult PageOcr(params OcrTextLine[] extra)
        => CreateOcr([LineAt("存储数据收集完成", 0.505, 0.111, width: 300), .. extra]);

    private static RegionFeatureMatcher TrashMatcher(params FeatureBox[] boxes) => new(boxes);

    private static void AssertSingleClickAt(RecordingInputSink input, RelativePoint expected)
    {
        var click = Assert.Single(input.Clicks);
        Assert.True(
            Math.Abs(click.X - expected.X) <= 0.002 && Math.Abs(click.Y - expected.Y) <= 0.002,
            $"点击 ({click.X:0.000}, {click.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})");
    }

    private static TaskContext CreateContext(
        OcrFrameResult ocr,
        RecordingInputSink input,
        IReadOnlyDictionary<string, object>? config = null,
        IFeatureMatcher? matcher = null)
        => new(
            "archive-retention-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
            new StaticFrameSource(new TestBgraFrameLease(CreateFrame())),
            input,
            taskConfig: config,
            ocr: new StaticOcrProvider(ocr),
            taskConfigSchema: ChaosModeConfigSchema.Instance,
            featureMatcher: matcher ?? new RegionFeatureMatcher([]));

    private static OcrFrameResult CreateOcr(params OcrTextLine[] lines)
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
        for (var index = 3; index < pixels.Length; index += 4)
        {
            pixels[index] = 255;
        }

        return new BgraFrame(FrameWidth, FrameHeight, pixels);
    }

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);
    }

    private sealed class TestBgraFrameLease(BgraFrame frame)
        : FrameLease(1, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
    {
        public BgraFrame Frame { get; } = frame;

        public override void Dispose()
        {
        }
    }

    private sealed class StaticOcrProvider(OcrFrameResult result) : IOcrProvider
    {
        public OcrFrameResult Recognize(BgraFrame frame) => result;
    }

    /// <summary>按特征名返回框；带区域时只返回中心落在区域内的框，带阈值时过滤置信度。</summary>
    private sealed class RegionFeatureMatcher(IReadOnlyList<FeatureBox> boxes) : IFeatureMatcher
    {
        public IReadOnlyList<FeatureBox> Find(
            BgraFrame frame,
            string featureName,
            FeatureSearchRegion? region = null,
            double? threshold = null)
            => boxes
                .Where(box => box.FeatureName == featureName)
                .Where(box => threshold is null || box.Confidence >= threshold)
                .Where(box =>
                {
                    if (region is null)
                    {
                        return true;
                    }

                    var x = box.CenterX(frame.Width);
                    var y = box.CenterY(frame.Height);
                    return x >= region.Left && x <= region.Right && y >= region.Top && y <= region.Bottom;
                })
                .ToArray();
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public List<RelativePoint> Clicks { get; } = [];

        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default)
        {
            Clicks.Add(point);
            return ValueTask.CompletedTask;
        }

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
