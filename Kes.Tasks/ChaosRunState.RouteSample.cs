namespace Kes.Tasks;

public sealed partial class ChaosRunState
{
    /// <summary>正在处理的 route id（点击样本采集用）。</summary>
    public string CurrentRouteId { get; set; } = string.Empty;

    /// <summary>最近一次成功发出的点击（相对坐标 0~1）。</summary>
    public double LastClickRelativeX { get; set; }
    public double LastClickRelativeY { get; set; }
}
