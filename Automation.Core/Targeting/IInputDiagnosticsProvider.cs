namespace Automation.Core.Targeting;

/// <summary>输入种类（<see cref="InputCallStats.Kind"/>、采集 action 记录 <c>in.kind</c>）。</summary>
public static class InputCallKinds
{
    public const string Click = "click";
    public const string Swipe = "swipe";
    public const string Scroll = "scroll";
    public const string Key = "key";
    public const string Text = "text";
}

/// <summary>实际发出输入的方式（<see cref="InputCallStats.Method"/>）。</summary>
public static class InputCallMethods
{
    /// <summary>PostMessage 后台消息。</summary>
    public const string Post = "post";

    /// <summary>前台 SendInput（切到前台、SetCursorPos）。PostMessage 失败后退回前台时也是它，那时 PostMs 不为 null。</summary>
    public const string Foreground = "foreground";
}

/// <summary>
/// 一次「找目标窗口句柄」的耗时细分（Windows 会话每次点击、每次抓帧都会重新找一次）。
/// 只有计时，不影响查找本身；拿不到细分时调用方写 null。
/// </summary>
/// <param name="TotalMs">找句柄一共花的毫秒数。</param>
/// <param name="FixedHandle">会话绑定了固定句柄，没有枚举窗口（其余计数都是 0）。</param>
/// <param name="Windows">EnumWindows 回调过的顶层窗口数（找到目标就停）。</param>
/// <param name="ProcessQueries">走到「读进程名」（Process.GetProcessById + ProcessName）的窗口数。</param>
/// <param name="ProcessNameMs">这些进程名查询合计的毫秒数。</param>
/// <param name="PathQueries">读进程路径（Process.MainModule）的次数：只有游戏 / 模拟器进程的窗口才读。</param>
/// <param name="ProcessPathMs">读进程路径合计的毫秒数。</param>
/// <param name="MatchMs">命中的那个窗口在候选判断里花的毫秒数（含它的进程名、进程路径查询）；没找到为 0。</param>
/// <param name="Found">找到了目标窗口。</param>
/// <param name="CachedHandle">用了会话缓存的句柄（窗口仍在、进程没变），没有枚举窗口（其余计数都是 0）。</param>
public sealed record WindowResolveStats(
    double TotalMs,
    bool FixedHandle,
    int Windows,
    int ProcessQueries,
    double ProcessNameMs,
    int PathQueries,
    double ProcessPathMs,
    double MatchMs,
    bool Found,
    bool CachedHandle = false);

/// <summary>
/// 一次输入在输入通道里的耗时细分。各段首尾相接：
/// <c>TotalMs ≈ GateMs + ResolveMs + (PostMs ?? 0) + (ForegroundMs ?? 0)</c>。
/// </summary>
/// <param name="Sequence">这个输入通道成功发出的第几次输入（从 1 起），调用方用它确认是自己刚发的那一次。</param>
/// <param name="Kind">输入种类（<see cref="InputCallKinds"/>）。</param>
/// <param name="Method">实际发出的方式（<see cref="InputCallMethods"/>）。</param>
/// <param name="GateMs">等输入通道的串行锁（另一个输入还没发完时才会等）。</param>
/// <param name="ResolveMs">找目标窗口句柄（含句柄有效性检查）。</param>
/// <param name="Resolve">找句柄的细分；拿不到为 null。</param>
/// <param name="PostMs">PostMessage 那一步（含坐标换算；拖动含按设定时长的分段等待）；没走 PostMessage 为 null。</param>
/// <param name="ForegroundMs">前台 SendInput 那一步（含切前台、SetCursorPos）；没走前台为 null。</param>
/// <param name="TotalMs">从进入输入通道到发完。</param>
public sealed record InputCallStats(
    long Sequence,
    string Kind,
    string Method,
    double GateMs,
    double ResolveMs,
    WindowResolveStats? Resolve,
    double? PostMs,
    double? ForegroundMs,
    double TotalMs);

/// <summary>
/// 可选的输入耗时细分，由真实输入通道（Windows）实现。和 <see cref="IInputSink"/> 分开，
/// 测试替身不用实现；不实现时任务侧只记录它自己能测到的那几段。
/// </summary>
public interface IInputDiagnosticsProvider
{
    /// <summary>最近一次成功发出的输入；还没有输入时为 null。</summary>
    InputCallStats? LastCall { get; }
}
