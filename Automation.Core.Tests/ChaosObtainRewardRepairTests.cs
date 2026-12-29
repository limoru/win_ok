using Kes.Tasks;
using Xunit;
using static Automation.Core.Tests.W2Scene;

namespace Automation.Core.Tests;

/// <summary>
/// 批次 W2（实机 2026-12-28 23:54）：「获得奖励」页点「领取」后画面慢慢渐变、文字不变，帧总线要等满 4 帧
/// 才 repair 重点（a 机日志 [repair] route=obtain-reward 13 次）。现在只对 obtain-reward 缩到 2 帧，其它路由仍是 4 帧。
/// 用生产配置（帧总线、同步派发）逐帧驱动。
/// </summary>
public sealed class ChaosObtainRewardRepairTests
{
    [Theory]
    [InlineData("obtain-reward", 2)]
    [InlineData("leave", 4)]
    [InlineData("event-task", 4)]
    [InlineData("rest", 4)]
    [InlineData(null, 4)]
    public void OnlyObtainRewardUsesTheShortRepairWindow(string? routeId, int frames)
        => Assert.Equal(frames, ChaosModeTask.GetRepairAfterSuppressedFrames(routeId));

    [Fact]
    public async Task ObtainRewardIsClickedAgainAfterTwoUnchangedFrames()
    {
        // 「获得」按钮 OCR 中心 (0.929, 0.925)，与实机点击位置 (0.922~0.928, 0.916~0.917) 同一个按钮。
        var (task, context, input) = Create(LineAt("获得", 0.929, 0.925, 72, 34));
        await using var _ = task;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        AssertPoint(Assert.Single(input.Clicks), 0.929, 0.925);

        // 页面不变的两帧只验证、不重复决策。
        await task.RunOnceAsync(context, CancellationToken.None);
        await task.RunOnceAsync(context, CancellationToken.None);
        Assert.Single(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("本帧只验证不重复决策（2/2）", StringComparison.Ordinal));

        // 第 3 帧：repair，重新点「领取」（原来要到第 5 帧）。
        await task.RunOnceAsync(context, CancellationToken.None);
        Assert.Equal(2, input.Clicks.Count);
        AssertPoint(input.Clicks[1], 0.929, 0.925);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("[repair] route=obtain-reward 预期变化 2 帧未出现", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OtherRoutesStillWaitFourFramesBeforeRepair()
    {
        var (task, context, input) = Create(LineAt("离开", 0.945, 0.918, 70, 34));
        await using var _ = task;

        Assert.True(await task.RunOnceAsync(context, CancellationToken.None));
        Assert.Single(input.Clicks);

        for (var frame = 0; frame < 4; frame++)
        {
            await task.RunOnceAsync(context, CancellationToken.None);
        }

        Assert.Single(input.Clicks);
        Assert.Contains(context.GetRecentLogs(), log => log.Contains("本帧只验证不重复决策（4/4）", StringComparison.Ordinal));

        await task.RunOnceAsync(context, CancellationToken.None);
        Assert.Equal(2, input.Clicks.Count);
        Assert.Contains(
            context.GetRecentLogs(),
            log => log.Contains("[repair] route=leave 预期变化 4 帧未出现", StringComparison.Ordinal));
    }

    private static (ChaosModeTask Task, Automation.Core.Runtime.TaskContext Context, W2InputSink Input) Create(
        Automation.Core.Vision.OcrTextLine button)
    {
        var input = new W2InputSink();
        var context = Context(
            new W2FrameSource(UniformFrame()),
            input,
            new W2OcrProvider(Ocr(button)),
            new W2FeatureMatcher());
        return (new ChaosModeTask(useFrameDispatchBus: true, synchronousFrameBus: true), context, input);
    }
}
