namespace Automation.Core.Frames;

/// <summary>
/// 消费者主动取帧能力。独占模型下处理器不再"等下一帧"，而是主动要一张当前的画面。
/// 只有真实帧源实现它；测试替身不实现时 TaskContext 返回 null，行为不变。
/// </summary>
public interface IFrameSourceCaptureNow
{
    ValueTask<FrameLease?> CaptureNowAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
