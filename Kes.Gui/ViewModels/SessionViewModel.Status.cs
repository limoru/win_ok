using System.Windows.Media;
using Automation.Core.Runtime;
using Automation.Core.Sessions;

namespace Kes.Gui.ViewModels;

/// <summary>
/// 会话卡片的状态底色与「启动 / 暂停 / 停止」的即时反馈。映射规则在
/// <see cref="SessionStatusPresentation"/>（Automation.Core，有单元测试）；这里只把它接到界面：
/// 点下按钮立刻记下 <see cref="PendingCommand"/>（显示「启动中… / 暂停中… / 停止中…」、三个按钮禁用），
/// 操作完成后清掉，按最终状态显示；操作失败时状态没变，自然回到原来的样子。
/// 不改变任务运行逻辑：暂停仍是 <see cref="SessionTaskCoordinator.Pause"/>，只是多等当前这一帧做完再显示「已暂停」。
/// </summary>
public sealed partial class SessionViewModel
{
    /// <summary>暂停后最多等多久确认当前这一帧做完（超时也显示已暂停：暂停标记已经生效）。</summary>
    private static readonly TimeSpan PauseConfirmTimeout = TimeSpan.FromSeconds(10);

    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private SessionCommandKind? _pendingCommand;

    /// <summary>已点下、还没完成的操作。</summary>
    public SessionCommandKind? PendingCommand
    {
        get => _pendingCommand;
        private set
        {
            if (_pendingCommand == value)
            {
                return;
            }

            _pendingCommand = value;
            OnPropertyChanged();
            NotifyStatusChanged();
        }
    }

    public SessionStatusView Status
        => SessionStatusPresentation.Resolve(State, PendingCommand, Activity.Kind == SessionActivityKind.Faulted);

    public SessionStatusTone StatusTone => Status.Tone;
    public string StatusLabel => Status.Label;
    public string StatusHint => Status.Hint;
    public string StartButtonText => Status.StartText;
    public string PauseButtonText => Status.PauseText;
    public string StopButtonText => Status.StopText;
    public bool CanStart => Status.CanStart;
    public bool CanPause => Status.CanPause;
    public bool CanStop => Status.CanStop;
    public Brush StatusBackgroundBrush => BrushFor(Status.Colors.Background);
    public Brush StatusBorderBrush => BrushFor(Status.Colors.Border);
    public Brush StatusAccentBrush => BrushFor(Status.Colors.Accent);

    public bool CanRun(SessionCommandKind command)
        => command switch
        {
            SessionCommandKind.Start => CanStart,
            SessionCommandKind.Pause => CanPause,
            _ => CanStop
        };

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var owns = BeginCommand(SessionCommandKind.Start);
        try
        {
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            EndCommand(owns);
        }
    }

    /// <summary>
    /// 暂停：立刻显示「暂停中…」，设置暂停标记，等当前这一帧处理完（不会再发出新的点击）后显示「已暂停」。
    /// 等待期间会话被停止或出错时，按那个状态显示。
    /// </summary>
    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        if (State != SessionState.Running || PendingCommand is not null)
        {
            return;
        }

        var coordinator = _taskCoordinator;
        PendingCommand = SessionCommandKind.Pause;
        try
        {
            coordinator?.Pause();
            var confirmed = coordinator is null
                            || await coordinator.WaitForIdleAsync(PauseConfirmTimeout, cancellationToken);
            if (State == SessionState.Running)
            {
                MarkPaused(confirmed ? "会话已暂停" : "会话已暂停，当前这一步还在处理，做完后不再继续。");
            }
        }
        finally
        {
            PendingCommand = null;
        }
    }

    public async Task StopAsync(
        CancellationToken cancellationToken = default,
        string? reason = null)
    {
        var owns = BeginCommand(SessionCommandKind.Stop);
        try
        {
            await StopCoreAsync(cancellationToken, reason);
        }
        finally
        {
            EndCommand(owns);
        }
    }

    /// <summary>没有别的操作在进行时记下这一个；返回是否由它负责清掉。</summary>
    private bool BeginCommand(SessionCommandKind command)
    {
        if (PendingCommand is not null)
        {
            return false;
        }

        PendingCommand = command;
        return true;
    }

    private void EndCommand(bool owns)
    {
        if (owns)
        {
            PendingCommand = null;
        }
    }

    private void NotifyStatusChanged()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusTone));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusHint));
        OnPropertyChanged(nameof(StartButtonText));
        OnPropertyChanged(nameof(PauseButtonText));
        OnPropertyChanged(nameof(StopButtonText));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(StatusBackgroundBrush));
        OnPropertyChanged(nameof(StatusBorderBrush));
        OnPropertyChanged(nameof(StatusAccentBrush));
    }

    private static SolidColorBrush BrushFor(string color)
    {
        lock (BrushCache)
        {
            if (!BrushCache.TryGetValue(color, out var brush))
            {
                brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
                brush.Freeze();
                BrushCache[color] = brush;
            }

            return brush;
        }
    }
}
