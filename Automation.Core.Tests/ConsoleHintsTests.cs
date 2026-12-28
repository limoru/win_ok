using Automation.Core.Configuration;
using Automation.Core.Sessions;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ConsoleHintsTests
{
    [Fact]
    public void StartAndPauseHintsExplainWhyTheButtonsAreDisabledWithoutSessions()
    {
        Assert.Equal("还没有会话：打开游戏窗口后会自动添加会话，之后才能启动。", ConsoleHints.StartAllHint(0));
        Assert.Equal("启动全部 2 个会话。", ConsoleHints.StartAllHint(2));
        Assert.Equal("还没有会话，没有可暂停的任务。", ConsoleHints.PauseAllHint(0));
        Assert.Equal("暂停全部 1 个会话。", ConsoleHints.PauseAllHint(1));
    }

    [Fact]
    public void EmptyTargetListSaysWhyItIsEmpty()
    {
        var none = ConsoleHints.TargetListEmpty(0, "全部", null);
        Assert.Equal("未检测到游戏窗口", none.Title);
        Assert.Contains("自动添加会话", none.Hint, StringComparison.Ordinal);

        var filtered = ConsoleHints.TargetListEmpty(2, "模拟器", "  ");
        Assert.Equal("「模拟器」下没有窗口", filtered.Title);
        Assert.Equal("共检测到 2 个游戏窗口，切换到「全部」查看。", filtered.Hint);

        var searched = ConsoleHints.TargetListEmpty(3, "全部", " mumu ");
        Assert.Equal("没有匹配「mumu」的窗口", searched.Title);
        Assert.Equal("共检测到 3 个游戏窗口，清空搜索框可显示全部。", searched.Hint);

        var searchedNothing = ConsoleHints.TargetListEmpty(0, "全部", "abc");
        Assert.Equal("没有匹配「abc」的窗口", searchedNothing.Title);
        Assert.Contains("还没有检测到游戏窗口", searchedNothing.Hint, StringComparison.Ordinal);
    }
}

public sealed class TaskConfigEditingTests
{
    [Fact]
    public void SnapshotsWithTheSameValuesAreEquivalent()
    {
        var left = Snapshot(true, 3, "海德玛丽", ["复制", "信用点增加"], [new CountedListItem("剑幕", 2)]);
        var right = Snapshot(true, 3, "海德玛丽", ["复制", "信用点增加"], [new CountedListItem("剑幕", 2)]);

        Assert.True(TaskConfigSnapshotComparer.AreEquivalent(left, right));
        Assert.True(TaskConfigSnapshotComparer.AreEquivalent(left, left));
    }

    [Theory]
    [InlineData("bool")]
    [InlineData("int")]
    [InlineData("text")]
    [InlineData("list-order")]
    [InlineData("list-length")]
    [InlineData("counted")]
    [InlineData("missing-key")]
    public void AnyChangedValueMakesSnapshotsDifferent(string change)
    {
        var baseline = Snapshot(true, 3, "海德玛丽", ["复制", "信用点增加"], [new CountedListItem("剑幕", 2)]);
        var changed = change switch
        {
            "bool" => Snapshot(false, 3, "海德玛丽", ["复制", "信用点增加"], [new CountedListItem("剑幕", 2)]),
            "int" => Snapshot(true, 4, "海德玛丽", ["复制", "信用点增加"], [new CountedListItem("剑幕", 2)]),
            "text" => Snapshot(true, 3, "海德玛丽 ", ["复制", "信用点增加"], [new CountedListItem("剑幕", 2)]),
            "list-order" => Snapshot(true, 3, "海德玛丽", ["信用点增加", "复制"], [new CountedListItem("剑幕", 2)]),
            "list-length" => Snapshot(true, 3, "海德玛丽", ["复制"], [new CountedListItem("剑幕", 2)]),
            "counted" => Snapshot(true, 3, "海德玛丽", ["复制", "信用点增加"], [new CountedListItem("剑幕", 1)]),
            _ => new Dictionary<string, object>(baseline.Where(pair => pair.Key != "开关"), StringComparer.Ordinal)
        };

        Assert.False(TaskConfigSnapshotComparer.AreEquivalent(baseline, changed));
        Assert.False(TaskConfigSnapshotComparer.AreEquivalent(changed, baseline));
    }

    [Fact]
    public void StringsAreNotEqualToListsOfCharacters()
    {
        Assert.False(TaskConfigSnapshotComparer.ValuesEqual("ab", new[] { "a", "b" }));
        Assert.False(TaskConfigSnapshotComparer.ValuesEqual(null, "a"));
        Assert.True(TaskConfigSnapshotComparer.ValuesEqual(Array.Empty<string>(), new List<string>()));
        Assert.False(TaskConfigSnapshotComparer.AreEquivalent(null, Snapshot(true, 1, "", [], [])));
    }

    [Fact]
    public void SaveHintFollowsTheProfileStoreRules()
    {
        string[] existing = ["海德玛丽 · 不启用赛季内容", "新方案"];

        Assert.Equal("请先填写方案名称。", TaskConfigProfileSaveHint.Describe(null, "  ", existing));
        Assert.Equal("保存到当前方案「新方案」。", TaskConfigProfileSaveHint.Describe("新方案", " 新方案 ", existing));
        Assert.Equal(
            "保存到当前方案「新方案」，并改名为「凯隆」。",
            TaskConfigProfileSaveHint.Describe("新方案", "凯隆", existing));
        Assert.Equal("将覆盖已有方案「新方案」。", TaskConfigProfileSaveHint.Describe(null, "新方案", existing));
        Assert.Equal("将新建方案「新方案 2」。", TaskConfigProfileSaveHint.Describe(null, "新方案 2", existing));
    }

    [Fact]
    public void SaveHintMatchesExistingNamesIgnoringCase()
        => Assert.Equal("将覆盖已有方案「Default」。", TaskConfigProfileSaveHint.Describe(null, "default", ["Default"]));

    [Fact]
    public void IntegerRangeTexts()
    {
        Assert.Equal("范围 1–9", TaskConfigIntegerRange.Describe(1, 9));
        Assert.Equal("不小于 0", TaskConfigIntegerRange.Describe(0, null));
        Assert.Equal("不大于 5", TaskConfigIntegerRange.Describe(null, 5));
        Assert.Equal(string.Empty, TaskConfigIntegerRange.Describe(null, null));
        Assert.Equal("请输入整数（范围 1–9），当前输入不会保存。", TaskConfigIntegerRange.ErrorText(1, 9));
        Assert.Equal("请输入整数，当前输入不会保存。", TaskConfigIntegerRange.ErrorText(null, null));
    }

    private static Dictionary<string, object> Snapshot(
        bool flag,
        int number,
        string text,
        string[] list,
        CountedListItem[] counted)
        => new(StringComparer.Ordinal)
        {
            ["开关"] = flag,
            ["次数"] = number,
            ["主战员"] = text,
            ["任务优先级"] = list,
            ["移除卡牌列表"] = counted
        };
}
