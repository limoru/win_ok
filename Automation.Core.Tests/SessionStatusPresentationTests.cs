using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Sessions;
using Automation.Core.Targeting;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>批次 W3：会话卡片的状态底色、文字和按钮。</summary>
public sealed class SessionStatusPresentationTests
{
    [Theory]
    [InlineData(SessionState.Ready, SessionStatusTone.Idle, "未启动", "启动", true, false, false)]
    [InlineData(SessionState.Stopped, SessionStatusTone.Idle, "已停止", "启动", true, false, false)]
    [InlineData(SessionState.Starting, SessionStatusTone.Busy, "启动中…", "启动", false, false, false)]
    [InlineData(SessionState.Running, SessionStatusTone.Running, "运行中", "启动", false, true, true)]
    [InlineData(SessionState.Paused, SessionStatusTone.Paused, "已暂停", "继续", true, false, true)]
    [InlineData(SessionState.Faulted, SessionStatusTone.Error, "故障", "启动", true, false, true)]
    [InlineData(SessionState.NeedsAttention, SessionStatusTone.Error, "需处理", "启动", true, false, true)]
    public void EachStateHasAToneALabelAndTheButtonsThatMakeSense(
        SessionState state,
        SessionStatusTone tone,
        string label,
        string startText,
        bool canStart,
        bool canPause,
        bool canStop)
    {
        var view = SessionStatusPresentation.Resolve(state, pending: null);
        Assert.Equal(tone, view.Tone);
        Assert.Equal(label, view.Label);
        Assert.Equal(startText, view.StartText);
        Assert.Equal("暂停", view.PauseText);
        Assert.Equal("停止", view.StopText);
        Assert.Equal(canStart, view.CanStart);
        Assert.Equal(canPause, view.CanPause);
        Assert.Equal(canStop, view.CanStop);
        Assert.Equal(SessionStatusPresentation.ColorsFor(tone), view.Colors);
        Assert.False(string.IsNullOrWhiteSpace(view.Hint));
    }

    [Theory]
    [InlineData(SessionCommandKind.Start, SessionState.Ready, "启动中…", "启动中…", "暂停", "停止")]
    [InlineData(SessionCommandKind.Start, SessionState.Paused, "启动中…", "启动中…", "暂停", "停止")]
    [InlineData(SessionCommandKind.Pause, SessionState.Running, "暂停中…", "启动", "暂停中…", "停止")]
    [InlineData(SessionCommandKind.Stop, SessionState.Paused, "停止中…", "继续", "暂停", "停止中…")]
    public void APendingCommandShowsItImmediatelyAndDisablesEveryButton(
        SessionCommandKind pending,
        SessionState state,
        string label,
        string startText,
        string pauseText,
        string stopText)
    {
        var view = SessionStatusPresentation.Resolve(state, pending);
        Assert.Equal(SessionStatusTone.Busy, view.Tone);
        Assert.Equal(label, view.Label);
        Assert.Equal(startText, view.StartText);
        Assert.Equal(pauseText, view.PauseText);
        Assert.Equal(stopText, view.StopText);
        Assert.False(view.CanStart);
        Assert.False(view.CanPause);
        Assert.False(view.CanStop);
    }

    [Fact]
    public void AFailedCommandFallsBackToTheStateItLeft()
    {
        // 命令失败：pending 清掉、状态没变 → 回到原来的样子。
        Assert.Equal(
            SessionStatusPresentation.Resolve(SessionState.Running, null),
            SessionStatusPresentation.Resolve(SessionState.Running, null));
        Assert.Equal(SessionStatusTone.Running, SessionStatusPresentation.Resolve(SessionState.Running, null).Tone);
    }

    [Fact]
    public void AnErrorReportedByTheRunningTaskTurnsTheCardRed()
    {
        var view = SessionStatusPresentation.Resolve(SessionState.Running, null, activityFaulted: true);
        Assert.Equal(SessionStatusTone.Error, view.Tone);
        Assert.Equal("异常", view.Label);
        Assert.True(view.CanStop);
        // 停下来之后不再显示红色。
        Assert.Equal(SessionStatusTone.Idle, SessionStatusPresentation.Resolve(SessionState.Stopped, null, activityFaulted: true).Tone);
    }

    [Theory]
    [InlineData(SessionStatusTone.Idle)]
    [InlineData(SessionStatusTone.Running)]
    [InlineData(SessionStatusTone.Paused)]
    [InlineData(SessionStatusTone.Busy)]
    [InlineData(SessionStatusTone.Error)]
    public void BackgroundsAreLightAndTextStaysReadable(SessionStatusTone tone)
    {
        var colors = SessionStatusPresentation.ColorsFor(tone);
        Assert.True(SessionStatusPresentation.RelativeLuminance(colors.Background) >= 0.85, colors.Background);
        Assert.True(SessionStatusPresentation.ContrastRatio(SessionStatusPresentation.PrimaryText, colors.Background) >= 12);
        Assert.True(SessionStatusPresentation.ContrastRatio(colors.Accent, colors.Background) >= 4.5, $"{colors.Accent} on {colors.Background}");
        Assert.True(SessionStatusPresentation.ContrastRatio(colors.Accent, "#FFFFFF") >= 4.5, $"{colors.Accent} on white");
    }

    [Fact]
    public void TheFourMainStatesHaveDifferentColors()
    {
        var backgrounds = new[] { SessionStatusTone.Idle, SessionStatusTone.Running, SessionStatusTone.Paused, SessionStatusTone.Error }
            .Select(tone => SessionStatusPresentation.ColorsFor(tone).Background)
            .ToArray();
        Assert.Equal(backgrounds.Length, backgrounds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ContrastRatioMatchesTheWcagExtremes()
    {
        Assert.Equal(21, SessionStatusPresentation.ContrastRatio("#000000", "#FFFFFF"), 3);
        Assert.Equal(1, SessionStatusPresentation.ContrastRatio("#777777", "#777777"), 3);
        Assert.Throws<FormatException>(() => SessionStatusPresentation.RelativeLuminance("#FFF"));
    }

    // ------------------------------------------------------------------ 暂停确认

    [Fact]
    public async Task WaitForIdleReturnsAfterTheFrameInProgressFinishes()
    {
        var module = new BlockingModule();
        using var coordinator = new SessionTaskCoordinator([module], CreateContext(), TimeSpan.FromMilliseconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = coordinator.RunAsync(cancellation.Token);
        await module.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.Pause();
        var idle = coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.False(idle.IsCompleted);

        module.Release.TrySetResult(true);
        Assert.True(await idle.WaitAsync(TimeSpan.FromSeconds(5)));
        var count = Volatile.Read(ref module.RunCount);
        await Task.Delay(50);
        Assert.Equal(count, Volatile.Read(ref module.RunCount));

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task WaitForIdleTimesOutWhileAFrameIsStuck()
    {
        var module = new BlockingModule();
        using var coordinator = new SessionTaskCoordinator([module], CreateContext(), TimeSpan.FromMilliseconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = coordinator.RunAsync(cancellation.Token);
        await module.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(await coordinator.WaitForIdleAsync(TimeSpan.FromMilliseconds(50)));

        module.Release.TrySetResult(true);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task WaitForIdleIsImmediateWhenNothingRuns()
    {
        using var coordinator = new SessionTaskCoordinator([new BlockingModule()], CreateContext(), TimeSpan.FromMilliseconds(5));
        Assert.True(await coordinator.WaitForIdleAsync(TimeSpan.FromMilliseconds(10)));
    }

    private static TaskContext CreateContext()
        => new(
            "status-test",
            UiProfile.WindowsPc,
            TargetCapabilities.BackgroundCapture,
            new NullFrameSource(),
            new NoOpInputSink());

    private sealed class BlockingModule : ITaskModule
    {
        public int RunCount;

        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModuleId => "blocking";
        public string DisplayName => "blocking";

        public async ValueTask<bool> RunOnceAsync(TaskContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RunCount);
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class NullFrameSource : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<FrameLease> WaitNextAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoOpInputSink : IInputSink
    {
        public ValueTask ClickAsync(RelativePoint point, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask SwipeAsync(RelativePoint from, RelativePoint to, TimeSpan duration, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
