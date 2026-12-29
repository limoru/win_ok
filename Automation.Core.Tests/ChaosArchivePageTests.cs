using System.Text.Json;
using Automation.Core.Configuration;
using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Automation.Core.Vision;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W3：「存储数据收集完成」页按队伍位次认刷存档主战员的存档，以及存档记录。
/// 批次 W5（用户 2026-12-29「删除存档后其余存档可能左移，这个不可能」）：按固定列号认列
/// （deletecards / deletecards2 / deletecards3 = 第 1 / 2 / 3 列），删掉了按 TB 认列、TB 相同 / 丢失就停止的规则。
/// 页面用合成 OCR + 按区域返回的特征框，三列垃圾桶位置取自实机截图（1600×900）。
/// </summary>
public sealed class ChaosArchivePageTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    // 实机截图 issues/capture-20261228-234235.png 上 deletecards 模板的命中框。
    private static readonly FeatureBox Trash1 = new("deletecards", 517, 707, 36, 42, 0.96);
    private static readonly FeatureBox Trash2 = new("deletecards", 1026, 707, 36, 42, 0.97);
    private static readonly FeatureBox Trash3 = new("deletecards", 1531, 707, 36, 42, 0.97);

    // ------------------------------------------------------------------ 纯逻辑

    [Theory]
    [InlineData("100/150pt", 100, 150)]
    [InlineData("0/150pt", 0, 150)]
    [InlineData("0 / 150 PT", 0, 150)]
    [InlineData("@100/150pt", 100, 150)]
    public void PointsTextIsParsed(string text, int current, int maximum)
    {
        Assert.True(ChaosArchivePageLayout.TryParsePoints(text, out var parsedCurrent, out var parsedMaximum));
        Assert.Equal(current, parsedCurrent);
        Assert.Equal(maximum, parsedMaximum);
    }

    [Theory]
    [InlineData("150pt")]
    [InlineData("32220 TB")]
    [InlineData("")]
    public void TextWithoutAFractionIsNotPoints(string text)
        => Assert.False(ChaosArchivePageLayout.TryParsePoints(text, out _, out _));

    [Fact]
    public void IconSampleMeasuresBrightnessSaturationAndBrightPixels()
    {
        var frame = CreateFrame();
        // 左半个框涂成纯黄（亮、饱和），右半个保持黑。
        var box = new ChaosArchiveBox(0.5, 0.5, 0.51, 0.51);
        for (var y = 450; y < 459; y++)
        {
            for (var x = 800; x < 816; x++)
            {
                var offset = (y * frame.Stride) + (x * 4);
                if (x < 808)
                {
                    frame.Pixels[offset] = 0;
                    frame.Pixels[offset + 1] = 255;
                    frame.Pixels[offset + 2] = 255;
                }
            }
        }

        var sample = ChaosArchivePageLayout.MeasureIcon(frame, box);
        Assert.NotNull(sample);
        Assert.InRange(sample.Luma, 100, 120);
        Assert.InRange(sample.Saturation, 127, 128);
        Assert.InRange(sample.BrightRatio, 0.49, 0.51);
    }

    // ------------------------------------------------------------------ 单局记录：队伍位次

    [Fact]
    public void TeamPositionIsRecordedOnceAndAConflictMakesItUnknown()
    {
        var state = new ChaosRunState();
        state.ResetMission();
        Assert.Null(state.TargetMemberPosition);
        Assert.Equal(ChaosTargetPositionObservation.Recorded, state.ObserveTargetMemberPosition(2));
        Assert.Equal(ChaosTargetPositionObservation.Unchanged, state.ObserveTargetMemberPosition(2));
        Assert.Equal(2, state.TargetMemberPosition);
        Assert.True(state.HasMissionProgress);

        Assert.Equal(ChaosTargetPositionObservation.Conflict, state.ObserveTargetMemberPosition(0));
        Assert.Null(state.TargetMemberPosition);
        Assert.True(state.TargetMemberPositionConflict);
        Assert.Equal(2, state.FirstObservedTargetMemberPosition);
        // 冲突之后不再记录，也不会「恢复」。
        Assert.Equal(ChaosTargetPositionObservation.Ignored, state.ObserveTargetMemberPosition(2));
        Assert.Null(state.TargetMemberPosition);
        var evidence = state.CaptureArchiveEvidence();
        Assert.Null(evidence.TargetMemberPosition);
        Assert.True(evidence.TargetMemberPositionConflict);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void TeamPositionOutsideTheTeamIsIgnored(int position)
    {
        var state = new ChaosRunState();
        Assert.Equal(ChaosTargetPositionObservation.Ignored, state.ObserveTargetMemberPosition(position));
        Assert.Null(state.TargetMemberPosition);
    }

    [Fact]
    public void TeamPositionSurvivesLayersAndGoesIntoTheFinishedRunSnapshot()
    {
        var state = new ChaosRunState();
        state.ResetMission();
        state.ObserveTargetMemberPosition(2);
        state.ResetLayer();
        Assert.Equal(2, state.TargetMemberPosition);

        // 「探险结果」：单局重置，快照里带着位次；新一局清空。
        state.ResetMission();
        Assert.Null(state.TargetMemberPosition);
        Assert.Equal(2, state.ResolveFinishedRunEvidence()!.TargetMemberPosition);

        state.ObserveTargetMemberPosition(0);
        state.ResetLayer();
        Assert.Equal(0, state.TargetMemberPosition);
        Assert.Equal(0, state.ResolveFinishedRunEvidence()!.TargetMemberPosition);
    }

    [Fact]
    public void AConflictIsClearedByTheNextRun()
    {
        var state = new ChaosRunState();
        state.ResetMission();
        state.ObserveTargetMemberPosition(1);
        state.ObserveTargetMemberPosition(2);
        state.ResetMission();
        Assert.False(state.TargetMemberPositionConflict);
        Assert.True(state.ResolveFinishedRunEvidence()!.TargetMemberPositionConflict);
        Assert.Equal(ChaosTargetPositionObservation.Recorded, state.ObserveTargetMemberPosition(1));
    }

    // ------------------------------------------------------------------ 页面：按固定列号认列与删除

    [Fact]
    public async Task TeamPositionKeepsTheThirdArchiveAndDeletesTheFirst()
    {
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);

        harness.AssertSingleClick(Trash1);
        var visit = Assert.IsType<ChaosArchivePageVisit>(harness.Chaos.RunState.ArchivePage);
        Assert.Equal(2, visit.KeepColumn);
        Assert.Equal(68800, visit.KeepValue);
        Assert.Equal(2, visit.TargetColumn);
        Assert.Contains(harness.Logs, log => log.Contains("队伍第3号，它的存档是第3列（68800TB）", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterADeletionTheOtherArchivesKeepTheirColumns()
    {
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash1);

        // 删除确认之后第 1 列空了，第 2、3 列的存档还在原来的列（列号固定，不会左移）：删第 2 列。
        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash2);

        // 只剩要保留的第 3 列：不再点垃圾桶，交给通用按钮。
        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash3, "68800 TB")]);
        Assert.Empty(harness.Input.Clicks);
        var visit = harness.Chaos.RunState.ArchivePage!;
        Assert.Equal([1, 2, 3], visit.Columns.Select(column => column.Column).ToArray());
        Assert.Equal(
            [ChaosArchiveColumnAction.Delete, ChaosArchiveColumnAction.Delete, ChaosArchiveColumnAction.Keep],
            visit.Columns.Select(column => column.Action).ToArray());
        Assert.All(visit.Columns.Take(2), column => Assert.True(column.DeleteConfirmed));
        Assert.Empty(visit.Problems);
    }

    [Fact]
    public async Task ASameValueInAnotherColumnDoesNotMatter()
    {
        // 要保留的存档价值和另一列相同：按列号认，照常删别的列（不再有「TB 相同就停止删除」）。
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync([(Trash1, "68800 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash1);
        Assert.False(harness.Chaos.RunState.ArchivePage!.KeepStopped);
        Assert.DoesNotContain(harness.Logs, log => log.Contains("[warning]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeletingStartsWithoutAllThreeArchivesOnThePage()
    {
        // 只认出第 1、3 列：不用等三个都认全，第 1 列当帧就删；第 2 列之后认出来再删。
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash1);

        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash2);
        var visit = harness.Chaos.RunState.ArchivePage!;
        Assert.Equal([1, 2, 3], visit.Columns.Select(column => column.Column).ToArray());
        Assert.Equal(
            [ChaosArchiveColumnAction.Delete, ChaosArchiveColumnAction.Delete, ChaosArchiveColumnAction.Keep],
            visit.Columns.Select(column => column.Action).ToArray());
    }

    [Fact]
    public async Task TheKeptColumnMissingInAFrameDoesNotStopDeletingTheOthers()
    {
        // 要保留的第 3 列这一帧没认出垃圾桶：列号固定，照常删第 1 列，记录里写明。
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB")]);
        harness.AssertSingleClick(Trash1);
        Assert.Contains(harness.Logs, log => log.Contains("它的存档是第3列（本帧没认出这一列的垃圾桶）", StringComparison.Ordinal));
        var visit = harness.Chaos.RunState.ArchivePage!;
        var problem = Assert.Single(visit.Problems);
        Assert.Contains("要保留的刷存档主战员存档（第3列）在帧 #1 没认出垃圾桶", problem, StringComparison.Ordinal);
        // 第 3 列还没认出来：记录里只有第 1、2 列，keepTb 为空（原因在 problems 里）。
        Assert.Equal([1, 2], visit.Columns.Select(column => column.Column).ToArray());
        Assert.Equal(2, visit.KeepColumn);
        Assert.Null(visit.KeepValue);

        // 下一帧第 3 列认出来了：补进记录（列号固定），记成保留；照常删第 2 列。
        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash2);
        Assert.Equal([1, 2, 3], visit.Columns.Select(column => column.Column).ToArray());
        Assert.Equal(
            [ChaosArchiveColumnAction.Delete, ChaosArchiveColumnAction.Delete, ChaosArchiveColumnAction.Keep],
            visit.Columns.Select(column => column.Action).ToArray());
        Assert.Equal(68800, visit.KeepValue);
        Assert.Single(visit.Problems);
    }

    [Fact]
    public async Task NameEvidencePointingAtAnotherColumnKeepsAllArchives()
    {
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync(
            [(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")],
            LineAt("海德玛丽", 0.20, 0.30, width: 120));
        Assert.Empty(harness.Input.Clicks);
        Assert.Contains(harness.Logs, log => log.Contains("名字/头像指向第1列", StringComparison.Ordinal));
        var visit = harness.Chaos.RunState.ArchivePage!;
        Assert.True(visit.KeepStopped);
        Assert.Null(visit.KeepColumn);
        Assert.All(visit.Columns, column => Assert.Equal(ChaosArchiveColumnAction.Keep, column.Action));

        // 之后名字没读到也不再删（本页已停止删除）。
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        Assert.Empty(harness.Input.Clicks);
    }

    [Fact]
    public async Task NameEvidenceAgreeingWithThePositionIsFine()
    {
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync(
            [(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")],
            LineAt("海德玛丽", 0.85, 0.30, width: 120));
        harness.AssertSingleClick(Trash1);
    }

    [Fact]
    public async Task UnknownPositionWithoutNameOrAvatarKeepsAllArchives()
    {
        var harness = Harness.EquipmentSatisfied(position: null);
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        Assert.Empty(harness.Input.Clicks);
        Assert.Contains(harness.Logs, log => log.Contains("本局没有记下刷存档主战员的队伍位次", StringComparison.Ordinal));
        Assert.Contains(harness.Logs, log => log.Contains("认不出哪一个是刷存档主战员「海德玛丽」的存档", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConflictingTeamPositionFallsBackToTheName()
    {
        var harness = Harness.EquipmentSatisfied(position: 2);
        harness.Chaos.RunState.ObserveTargetMemberPosition(0);
        await harness.RunPageAsync(
            [(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")],
            LineAt("海德玛丽", 0.20, 0.30, width: 120));
        // 名字在第 1 列：保留第 1 列，先删第 2 列。
        harness.AssertSingleClick(Trash2);
        Assert.Contains(harness.Logs, log => log.Contains("队伍位次本局前后不一致", StringComparison.Ordinal));
        Assert.Contains(harness.Logs, log => log.Contains("存档是第1列，保留它", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AColumnFoundByNameStaysDecidedOnThePage()
    {
        // 位次未知、名字认出第 1 列之后，本页不再重新认列：下一帧名字没读到也照常删第 3 列。
        var harness = Harness.EquipmentSatisfied(position: null);
        await harness.RunPageAsync(
            [(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")],
            LineAt("海德玛丽", 0.20, 0.30, width: 120));
        harness.AssertSingleClick(Trash2);

        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash3);
        var visit = harness.Chaos.RunState.ArchivePage!;
        Assert.Equal(0, visit.KeepColumn);
        Assert.Equal("名字/头像", visit.TargetSource);
    }

    // ------------------------------------------------------------------ 存档记录

    [Fact]
    public async Task ARecordIsWrittenOnceAfterLeavingThePage()
    {
        var harness = Harness.EquipmentSatisfied(position: 2);
        await harness.RunPageAsync([(Trash1, "32220 TB", "0/150pt", false), (Trash2, "30420 TB", "0/150pt", false), (Trash3, "68800 TB", "100/150pt", true)]);
        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash2, "30420 TB", "0/150pt", false), (Trash3, "68800 TB", "100/150pt", true)]);
        harness.ConfirmDeleted();
        await harness.RunPageAsync([(Trash3, "68800 TB", "100/150pt", true)]);
        Assert.Empty(harness.Records);

        // 第一帧离开页面还不算（防一帧没读到标题）；第二帧写出，之后不再写。
        await harness.RunOffPageAsync();
        Assert.Empty(harness.Records);
        Assert.NotNull(harness.Chaos.RunState.ArchivePage);
        await harness.RunOffPageAsync();
        await harness.RunOffPageAsync();
        var record = Assert.Single(harness.Records);
        Assert.Null(harness.Chaos.RunState.ArchivePage);
        Assert.Single(harness.Screenshots.Requests);
        Assert.DoesNotContain(harness.Context.GetRecentLogs(), log => log.Contains("\"k\":\"archive\"", StringComparison.Ordinal));
        Assert.Contains(harness.Logs, log => log.Contains("存档记录：装备满足，达标", StringComparison.Ordinal));

        using var json = JsonDocument.Parse(record);
        var root = json.RootElement;
        Assert.Equal("archive", root.GetProperty("k").GetString());
        Assert.Equal("archive-page-test", root.GetProperty("sid").GetString());
        Assert.Equal("RUN-7", root.GetProperty("run").GetString());
        Assert.Equal("装备满足", root.GetProperty("mode").GetString());
        Assert.Equal("达标", root.GetProperty("verdict").GetString());
        Assert.Equal("海德玛丽", root.GetProperty("target").GetProperty("name").GetString());
        Assert.Equal(3, root.GetProperty("target").GetProperty("teamSlot").GetInt32());
        Assert.Equal(3, root.GetProperty("target").GetProperty("column").GetInt32());
        Assert.Equal("队伍位次", root.GetProperty("target").GetProperty("source").GetString());
        Assert.Equal(68800, root.GetProperty("keepTb").GetInt32());
        Assert.False(root.GetProperty("deleteStopped").GetBoolean());
        Assert.Equal(0, root.GetProperty("problems").GetArrayLength());
        Assert.Equal("diagnostics/archives/test.png", root.GetProperty("screenshot").GetString());
        var columns = root.GetProperty("columns").EnumerateArray().ToArray();
        Assert.Equal(3, columns.Length);
        Assert.Equal([32220, 30420, 68800], columns.Select(column => column.GetProperty("tb").GetInt32()).ToArray());
        Assert.Equal([0, 0, 100], columns.Select(column => column.GetProperty("pt").GetInt32()).ToArray());
        Assert.All(columns, column => Assert.Equal(150, column.GetProperty("ptMax").GetInt32()));
        Assert.Equal([false, false, true], columns.Select(column => column.GetProperty("best").GetBoolean()).ToArray());
        Assert.Equal([false, false, true], columns.Select(column => column.GetProperty("isTarget").GetBoolean()).ToArray());
        Assert.Equal(["删除", "删除", "保留"], columns.Select(column => column.GetProperty("action").GetString()!).ToArray());
        Assert.Equal([1, 2, 3], columns.Select(column => column.GetProperty("column").GetInt32()).ToArray());
        Assert.True(columns[0].GetProperty("deleteConfirmed").GetBoolean());
        Assert.True(columns[1].GetProperty("deleteConfirmed").GetBoolean());
        Assert.Equal(JsonValueKind.Object, columns[0].GetProperty("star").ValueKind);
        Assert.Equal(JsonValueKind.Object, columns[0].GetProperty("lock").ValueKind);
    }

    [Fact]
    public async Task ArchiveValueModeAlsoWritesARecord()
    {
        var harness = new Harness(new Dictionary<string, object> { ["保留大于多少TB的存档"] = 62000 });
        harness.Chaos.RunState.ResetMission();
        harness.Chaos.RunState.NodeCount = 3;
        harness.Chaos.RunState.ObserveTargetMemberPosition(1);
        await harness.RunPageAsync([(Trash1, "90000 TB"), (Trash2, "50000 TB"), (Trash3, "10 TB")]);
        harness.AssertSingleClick(Trash2);
        await harness.RunOffPageAsync();
        await harness.RunOffPageAsync();

        using var json = JsonDocument.Parse(Assert.Single(harness.Records));
        var root = json.RootElement;
        Assert.Equal("存档价值（TB）", root.GetProperty("mode").GetString());
        Assert.Equal("按存档价值", root.GetProperty("verdict").GetString());
        Assert.Equal(62000, root.GetProperty("threshold").GetInt32());
        Assert.Equal(2, root.GetProperty("target").GetProperty("column").GetInt32());
        // 存档价值模式不按刷存档主战员保留：keepTb 为空。
        Assert.Equal(JsonValueKind.Null, root.GetProperty("keepTb").ValueKind);
        var actions = root.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("action").GetString()!).ToArray();
        // 第 1 个高于阈值保留，第 2 个点了垃圾桶（离开前没确认），第 3 个还没轮到。
        Assert.Equal(["保留", "删除", "未处理"], actions);
    }

    [Fact]
    public async Task NotSatisfiedStillRecordsTheTargetColumnWithoutAKeepValue()
    {
        // 未达标：三个都删；记录里刷存档主战员的存档仍标成第 位次+1 列，keepTb 为空（没有按刷存档主战员保留）。
        var harness = Harness.EquipmentSatisfied(position: 2);
        harness.Chaos.RunState.EquipmentNames[1] = "破旧盾牌";
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        harness.AssertSingleClick(Trash1);
        await harness.RunOffPageAsync();
        await harness.RunOffPageAsync();

        using var json = JsonDocument.Parse(Assert.Single(harness.Records));
        var root = json.RootElement;
        Assert.Equal("未达标", root.GetProperty("verdict").GetString());
        Assert.Equal(3, root.GetProperty("target").GetProperty("column").GetInt32());
        Assert.Equal("队伍位次", root.GetProperty("target").GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("keepTb").ValueKind);
        var columns = root.GetProperty("columns").EnumerateArray().ToArray();
        Assert.Equal([false, false, true], columns.Select(column => column.GetProperty("isTarget").GetBoolean()).ToArray());
        Assert.Equal(["删除", "未处理", "未处理"], columns.Select(column => column.GetProperty("action").GetString()!).ToArray());
    }

    [Fact]
    public async Task ARunNotObservedFromStartRecordsIncompleteEvidence()
    {
        var harness = new Harness(new Dictionary<string, object> { [ChaosArchiveRetentionLogic.ModeKey] = ChaosArchiveRetentionLogic.EquipmentChoice });
        await harness.RunPageAsync([(Trash1, "32220 TB"), (Trash2, "30420 TB"), (Trash3, "68800 TB")]);
        Assert.Empty(harness.Input.Clicks);
        await harness.RunOffPageAsync();
        await harness.RunOffPageAsync();
        using var json = JsonDocument.Parse(Assert.Single(harness.Records));
        Assert.Equal("证据不全", json.RootElement.GetProperty("verdict").GetString());
        Assert.All(
            json.RootElement.GetProperty("columns").EnumerateArray(),
            column => Assert.Equal("保留", column.GetProperty("action").GetString()));
    }

    [Fact]
    public void ARicherFrameReplacesTheSnapshotOnlyBeforeAnyDeletion()
    {
        var visit = new ChaosArchivePageVisit(DateTimeOffset.Now, "装备满足");
        Assert.True(visit.UpdateSnapshot([Reading(1, 0.33, 32220), Reading(3, 0.97, null)], 1, DateTimeOffset.Now, null));
        Assert.Equal([1, 3], visit.Columns.Select(column => column.Column).ToArray());
        Assert.False(visit.UpdateSnapshot([Reading(1, 0.33, 32220), Reading(3, 0.97, null)], 2, DateTimeOffset.Now, null));
        Assert.True(visit.UpdateSnapshot([Reading(1, 0.33, 32220), Reading(2, 0.65, 30420), Reading(3, 0.97, 68800)], 3, DateTimeOffset.Now, null));
        Assert.Equal(3, visit.SnapshotFrameSequence);
        visit.MarkDelete(0, "x");
        Assert.False(visit.UpdateSnapshot([Reading(1, 0.33, 1), Reading(2, 0.65, 2), Reading(3, 0.97, 3)], 4, DateTimeOffset.Now, null));
        Assert.Equal([32220, 30420, 68800], visit.Columns.Select(column => column.Reading.Value ?? -1).ToArray());

        // 读不全的一帧不能确认删除；读全且少了 32220 才确认。
        visit.ConfirmDeletions([30420, null]);
        Assert.False(visit.Columns[0].DeleteConfirmed);
        visit.ConfirmDeletions([30420, 68800]);
        Assert.True(visit.Columns[0].DeleteConfirmed);
    }

    // ------------------------------------------------------------------ 辅助

    private static ChaosArchiveColumnReading Reading(int column, double x, int? value)
        => new(column, x, 0.81, value, value?.ToString(), null, null, null, false, null, null);

    private static RelativePoint Center(FeatureBox box)
        => new((box.X + (box.Width / 2d)) / FrameWidth, (box.Y + (box.Height / 2d)) / FrameHeight);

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

    /// <summary>一个任务对象跑多帧：每帧新建 TaskContext（新的帧序号），日志和输入累计在一起。</summary>
    private sealed class Harness(IReadOnlyDictionary<string, object> config)
    {
        private long _sequence;

        public ChaosModeTask Chaos { get; } = new();
        public RecordingInputSink Input { get; } = new();
        public RecordingLogSink LogSink { get; } = new();
        public RecordingScreenshotSink Screenshots { get; } = new();
        public TaskContext Context { get; private set; } = null!;
        public List<string> Logs => LogSink.Messages.Where(entry => entry.Tag != ArchiveRecordFiles.LogTag).Select(entry => $"[{entry.Tag ?? "info"}] {entry.Message}").ToList();
        public List<string> Records => LogSink.Messages.Where(entry => entry.Tag == ArchiveRecordFiles.LogTag).Select(entry => entry.Message).ToList();

        /// <summary>装备满足、达标、程序从本局开头运行、刷存档主战员「海德玛丽」在队伍第 position+1 号（null = 没记下位次）。</summary>
        public static Harness EquipmentSatisfied(int? position)
        {
            var harness = new Harness(new Dictionary<string, object>
            {
                [ChaosArchiveRetentionLogic.ModeKey] = ChaosArchiveRetentionLogic.EquipmentChoice,
                ["刷存档主战员"] = "海德玛丽"
            });
            var state = harness.Chaos.RunState;
            state.ResetMission();
            state.EquipmentNames[0] = "蚀化臂铠";
            state.EquipmentNames[1] = "拷问工具箱";
            state.EquipmentNames[2] = "异象石碑";
            if (position is { } teamPosition)
            {
                state.ObserveTargetMemberPosition(teamPosition);
            }

            return harness;
        }

        public Task<bool> RunPageAsync(IReadOnlyList<(FeatureBox Trash, string Value)> archives, params OcrTextLine[] extra)
            => RunPageAsync(archives.Select(archive => (archive.Trash, archive.Value, (string?)null, false)).ToArray(), extra);

        public async Task<bool> RunPageAsync(
            IReadOnlyList<(FeatureBox Trash, string Value, string? Points, bool Best)> archives,
            params OcrTextLine[] extra)
        {
            Input.Clicks.Clear();
            var lines = new List<OcrTextLine> { LineAt("存储数据收集完成", 0.505, 0.111, width: 300) };
            foreach (var (trash, value, points, best) in archives)
            {
                var center = Center(trash);
                lines.Add(LineAt(value, center.X - 0.10, center.Y - 0.026, width: 190));
                if (points is not null)
                {
                    lines.Add(LineAt(points, center.X - 0.226, center.Y - 0.152, width: 120));
                }

                if (best)
                {
                    lines.Add(LineAt("最佳", center.X - 0.055, center.Y - 0.072, width: 70));
                }
            }

            lines.AddRange(extra);
            return await RunAsync(lines, archives.Select(archive => archive.Trash).ToArray());
        }

        public Task<bool> RunOffPageAsync() => RunAsync([], []);

        /// <summary>二次确认点完、冷却过去（测试里直接清掉点垃圾桶的时间）。</summary>
        public void ConfirmDeleted() => Chaos.RunState.StorageDeleteClickedAt = null;

        public void AssertSingleClick(FeatureBox trash)
        {
            var click = Assert.Single(Input.Clicks);
            var expected = Center(trash);
            Assert.True(
                Math.Abs(click.X - expected.X) <= 0.002 && Math.Abs(click.Y - expected.Y) <= 0.002,
                $"点击 ({click.X:0.000}, {click.Y:0.000})，期望 ({expected.X:0.000}, {expected.Y:0.000})");
        }

        private async Task<bool> RunAsync(IReadOnlyList<OcrTextLine> lines, IReadOnlyList<FeatureBox> trashes)
        {
            var ocr = new OcrFrameResult(string.Join(" ", lines.Select(line => line.Text)), 0.99, lines.ToArray());
            // 三个垃圾桶特征各自只在自己那一列的模板区域里找；测试里同一个框对三个特征名都返回，由区域过滤。
            var boxes = trashes
                .SelectMany(trash => new[] { "deletecards", "deletecards2", "deletecards3" }
                    .Select(name => trash with { FeatureName = name }))
                .ToArray();
            Context = new TaskContext(
                "archive-page-test",
                UiProfile.WindowsPc,
                TargetCapabilities.BackgroundCapture | TargetCapabilities.BackgroundInput,
                new StaticFrameSource(new TestBgraFrameLease(CreateFrame(), ++_sequence)),
                Input,
                logSink: LogSink,
                taskConfig: config,
                ocr: new StaticOcrProvider(ocr),
                taskConfigSchema: ChaosModeConfigSchema.Instance,
                featureMatcher: new RegionFeatureMatcher(boxes),
                runId: "RUN-7",
                archiveScreenshots: Screenshots);
            return await Chaos.RunOnceAsync(Context, CancellationToken.None);
        }
    }

    private sealed class RecordingScreenshotSink : IArchiveScreenshotSink
    {
        public List<ArchiveScreenshotRequest> Requests { get; } = [];

        public string? Save(ArchiveScreenshotRequest request)
        {
            Requests.Add(request);
            return "diagnostics/archives/test.png";
        }
    }

    private sealed class RecordingLogSink : ITaskLogSink
    {
        public List<(string Message, string? Tag)> Messages { get; } = [];

        public void Log(string sessionId, string message, string? tag = null) => Messages.Add((message, tag));
    }

    private sealed class StaticFrameSource(FrameLease frame) : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(frame);
    }

    private sealed class TestBgraFrameLease(BgraFrame frame, long sequence)
        : FrameLease(sequence, DateTimeOffset.Now, frame.Width, frame.Height, "BGRA32"), IBgraFrameLease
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
