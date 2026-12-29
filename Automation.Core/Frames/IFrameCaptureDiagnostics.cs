using Automation.Core.Targeting;

namespace Automation.Core.Frames;

/// <summary>抓帧循环开始抓这一帧之前是怎么醒的（<see cref="FrameCaptureStats.Wake"/>）。</summary>
public static class FrameCaptureWakes
{
    /// <summary>抓帧循环刚启动，第一帧。</summary>
    public const string First = "first";

    /// <summary>被主动抓帧 / 窥视请求唤醒（CaptureNow、TryPeekLatest）。</summary>
    public const string Now = "now";

    /// <summary>有消费者在等新帧，按抓帧间隔（CaptureInterval）到点。</summary>
    public const string Interval = "interval";

    /// <summary>没有消费者在等，按空闲间隔（IdleCaptureInterval）到点。</summary>
    public const string Idle = "idle";
}

/// <summary>
/// 一帧的抓帧耗时细分（真实 Windows 帧源在每次抓帧时记录，跟着帧走）。各段首尾相接：
/// <c>TotalMs ≈ ResolveMs + (FallbackMs ?? 0) + GrabMs + ConvertMs + 其他（全黑检查、组帧）</c>；
/// <see cref="WaitMs"/> 是这次抓帧开始之前抓帧循环空等的时间，不在 TotalMs 里。
/// </summary>
/// <param name="Backend">实际出图的方式：PrintWindow / BitBlt / WindowsGraphicsCapture。</param>
/// <param name="Wake">抓这一帧之前抓帧循环怎么醒的（<see cref="FrameCaptureWakes"/>）。</param>
/// <param name="WaitMs">上一次抓帧结束到这次开始，抓帧循环等了多久（第一帧为 0）。</param>
/// <param name="WaitPlanMs">那次等待的上限：抓帧间隔或空闲间隔（第一帧为 0）。</param>
/// <param name="ResolveMs">找目标窗口句柄。</param>
/// <param name="Resolve">找句柄的细分；拿不到为 null。</param>
/// <param name="GrabMs">实际抓取：PrintWindow / BitBlt（含 GDI 资源准备），WGC 的会话准备 + 等帧池出帧。</param>
/// <param name="ConvertMs">像素读出 / 复制 / 裁剪：GetDIBits + 裁到客户区，WGC 的 CopyResource + Map + 复制 + 裁剪。</param>
/// <param name="FallbackMs">先试的方式失败或全黑、换下一种之前花的时间；没有换为 null。</param>
/// <param name="TotalMs">从这次抓帧开始（找窗口之前）到这一帧组好、准备发布。</param>
public sealed record FrameCaptureStats(
    string Backend,
    string Wake,
    double WaitMs,
    int WaitPlanMs,
    double ResolveMs,
    WindowResolveStats? Resolve,
    double GrabMs,
    double ConvertMs,
    double? FallbackMs,
    double TotalMs);

/// <summary>
/// 可选：帧租约带着这一帧的抓帧耗时细分。只有真实帧源实现；测试替身的帧不实现时，
/// 采集记录里写 null。
/// </summary>
public interface IFrameCaptureDiagnostics
{
    FrameCaptureStats? CaptureStats { get; }
}
