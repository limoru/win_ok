using System.Globalization;

namespace Automation.Core.Sessions;

/// <summary>会话卡片的状态色调。</summary>
public enum SessionStatusTone
{
    /// <summary>未启动 / 已停止：灰。</summary>
    Idle,

    /// <summary>运行中：绿。</summary>
    Running,

    /// <summary>已暂停：橙黄。</summary>
    Paused,

    /// <summary>启动中… / 暂停中… / 停止中…（点了按钮、还没确认）：蓝。</summary>
    Busy,

    /// <summary>故障 / 需处理 / 任务报告了错误：红。</summary>
    Error
}

/// <summary>会话卡片上的三个操作。</summary>
public enum SessionCommandKind
{
    Start,
    Pause,
    Stop
}

/// <summary>卡片底色、边框色和强调色（状态标签文字、圆点），都是不透明的 #RRGGBB。</summary>
public sealed record SessionStatusColors(string Background, string Border, string Accent);

/// <summary>会话卡片的状态展示：标签、提示、三个按钮的文字和可用状态、颜色。</summary>
public sealed record SessionStatusView(
    SessionStatusTone Tone,
    string Label,
    string Hint,
    string StartText,
    string PauseText,
    string StopText,
    bool CanStart,
    bool CanPause,
    bool CanStop,
    SessionStatusColors Colors);

/// <summary>
/// 会话状态 → 卡片底色 / 文字 / 按钮。点了「启动 / 暂停 / 停止」到确认之前
/// （<paramref name="pending"/> 不为 null）显示「启动中… / 暂停中… / 停止中…」，三个按钮都禁用，
/// 防止重复点击；确认后按最终状态显示，失败时状态没变，自然回到原来的样子。
/// 「卡住」目前没有可靠的会话级信号（任务里的画面卡住检测只写日志），所以红色只表示故障 / 需处理 /
/// 任务报告了错误。
/// </summary>
public static class SessionStatusPresentation
{
    /// <summary>主窗口正文文字色（App.xaml TextPrimaryBrush）。</summary>
    public const string PrimaryText = "#000000";

    private static readonly IReadOnlyDictionary<SessionStatusTone, SessionStatusColors> Palette =
        new Dictionary<SessionStatusTone, SessionStatusColors>
        {
            // 底色都很浅（亮度 ≥ 0.85），正文黑字和强调色文字的对比度都 ≥ 4.5（WCAG AA）。
            [SessionStatusTone.Idle] = new("#F2F4F6", "#D5DAE0", "#5F5F5F"),
            [SessionStatusTone.Running] = new("#E7F5E9", "#A8D5AE", "#0E6B0E"),
            [SessionStatusTone.Paused] = new("#FFF4DE", "#F2C46D", "#8A5200"),
            [SessionStatusTone.Busy] = new("#E6F0FA", "#9CC3EA", "#005BA1"),
            [SessionStatusTone.Error] = new("#FDECEA", "#F0AFA8", "#B3261E")
        };

    public static SessionStatusColors ColorsFor(SessionStatusTone tone) => Palette[tone];

    /// <param name="state">会话状态。</param>
    /// <param name="pending">正在执行、还没确认的操作。</param>
    /// <param name="activityFaulted">任务最近一次活动是错误（运行中也显示红色）。</param>
    public static SessionStatusView Resolve(SessionState state, SessionCommandKind? pending, bool activityFaulted = false)
    {
        var resumeText = state == SessionState.Paused ? "继续" : "启动";
        if (pending is { } command)
        {
            return new SessionStatusView(
                SessionStatusTone.Busy,
                PendingLabel(command),
                command switch
                {
                    SessionCommandKind.Start => "正在连接窗口并启动任务，完成后变成「运行中」。",
                    SessionCommandKind.Pause => "正在等当前这一步做完，完成后变成「已暂停」。",
                    _ => "正在停止任务并释放窗口，完成后变成「已停止」。"
                },
                command == SessionCommandKind.Start ? PendingLabel(command) : resumeText,
                command == SessionCommandKind.Pause ? PendingLabel(command) : "暂停",
                command == SessionCommandKind.Stop ? PendingLabel(command) : "停止",
                false,
                false,
                false,
                ColorsFor(SessionStatusTone.Busy));
        }

        var (tone, label, hint) = state switch
        {
            SessionState.Ready => (SessionStatusTone.Idle, "未启动", "点「启动」开始运行任务。"),
            SessionState.Stopped => (SessionStatusTone.Idle, "已停止", "点「启动」重新开始。"),
            SessionState.Starting => (SessionStatusTone.Busy, "启动中…", "正在连接窗口并启动任务。"),
            SessionState.Running when activityFaulted => (SessionStatusTone.Error, "异常", "任务报告了错误，看「当前活动」和日志页。"),
            SessionState.Running => (SessionStatusTone.Running, "运行中", "任务正在运行；点「暂停」可以暂停。"),
            SessionState.Paused => (SessionStatusTone.Paused, "已暂停", "点「继续」接着运行，点「停止」结束。"),
            SessionState.Faulted => (SessionStatusTone.Error, "故障", "任务出错停下了，看日志页后点「停止」再「启动」。"),
            SessionState.NeedsAttention => (SessionStatusTone.Error, "需处理", "需要人工处理，看「当前活动」的说明。"),
            _ => (SessionStatusTone.Idle, state.ToString(), string.Empty)
        };
        var canStart = state is SessionState.Ready or SessionState.Stopped or SessionState.Paused
            or SessionState.Faulted or SessionState.NeedsAttention;
        var canPause = state == SessionState.Running;
        var canStop = state is SessionState.Running or SessionState.Paused
            or SessionState.Faulted or SessionState.NeedsAttention;
        return new SessionStatusView(tone, label, hint, resumeText, "暂停", "停止", canStart, canPause, canStop, ColorsFor(tone));
    }

    public static string PendingLabel(SessionCommandKind command)
        => command switch
        {
            SessionCommandKind.Start => "启动中…",
            SessionCommandKind.Pause => "暂停中…",
            _ => "停止中…"
        };

    /// <summary>WCAG 2.x 对比度（1–21），颜色写成 #RRGGBB。</summary>
    public static double ContrastRatio(string foreground, string background)
    {
        var first = RelativeLuminance(foreground);
        var second = RelativeLuminance(background);
        var lighter = Math.Max(first, second);
        var darker = Math.Min(first, second);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>WCAG 相对亮度（0–1）。</summary>
    public static double RelativeLuminance(string color)
    {
        var (red, green, blue) = Parse(color);
        return (0.2126 * Linear(red)) + (0.7152 * Linear(green)) + (0.0722 * Linear(blue));
    }

    private static double Linear(int channel)
    {
        var value = channel / 255d;
        return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private static (int Red, int Green, int Blue) Parse(string color)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(color);
        var hex = color.TrimStart('#');
        if (hex.Length != 6)
        {
            throw new FormatException($"颜色要写成 #RRGGBB：{color}");
        }

        return (
            int.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            int.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
