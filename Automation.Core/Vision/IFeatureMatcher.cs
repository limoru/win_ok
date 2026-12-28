using Automation.Core.Frames;

namespace Automation.Core.Vision;

/// <summary>
/// 归一化图像区域，坐标范围为 0..1，语义对应 Python 的 box_of_screen。
/// </summary>
public sealed record FeatureSearchRegion(double Left, double Top, double Right, double Bottom)
{
    public static FeatureSearchRegion FullScreen { get; } = new(0, 0, 1, 1);
}

public readonly record struct FeatureScaleRange(
    double Minimum,
    double Maximum,
    double Step)
{
    public void Validate()
    {
        if (Minimum <= 0 || Maximum <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Minimum), "Feature scales must be positive.");
        }

        if (Step <= 0.001)
        {
            throw new ArgumentOutOfRangeException(nameof(Step), "Feature scale step must be greater than 0.001.");
        }
    }
}

/// <summary>
/// 特征匹配结果。坐标始终使用原图像素坐标。
/// </summary>
public sealed record FeatureBox(
    string FeatureName,
    int X,
    int Y,
    int Width,
    int Height,
    double Confidence)
{
    public double CenterX(int frameWidth)
        => frameWidth <= 0 ? 0 : (X + (Width / 2d)) / frameWidth;

    public double CenterY(int frameHeight)
        => frameHeight <= 0 ? 0 : (Y + (Height / 2d)) / frameHeight;
}

/// <summary>
/// 任务层使用的特征匹配接缝，游戏资产解析和 OpenCV 实现留在视觉实现层。
/// </summary>
public sealed record RuntimeFeatureTemplate(
    string FeatureName,
    int Width,
    int Height,
    byte[] Pixels);

/// <summary>
/// 保存任务运行期间生成的模板，例如目标主战员头像。
/// 实现方负责把模板跟任务方案持久化，加载后重新注册到特征匹配器。
/// </summary>
public interface IRuntimeFeatureTemplateStore
{
    IReadOnlyList<RuntimeFeatureTemplate> Load(string featureName);

    void Save(RuntimeFeatureTemplate template);

    void SaveBundle(IReadOnlyDictionary<string, RuntimeFeatureTemplate> templates)
    {
        ArgumentNullException.ThrowIfNull(templates);
        foreach (var template in templates.Values)
        {
            Save(template);
        }
    }
}

public interface IFeatureMatcher
{
    IReadOnlyList<FeatureBox> Find(
        BgraFrame frame,
        string featureName,
        FeatureSearchRegion? region = null,
        double? threshold = null);

    IReadOnlyList<FeatureBox> Find(
        BgraFrame frame,
        string featureName,
        FeatureSearchRegion? region,
        double? threshold,
        FeatureScaleRange scales)
        => Find(frame, featureName, region, threshold);
}

/// <summary>
/// 可以从多个线程同时调用 <see cref="IFeatureMatcher.Find(BgraFrame, string, FeatureSearchRegion?, double?)"/>
/// 的确定性匹配器：同一帧、同一参数、同一 <see cref="TemplateRevision"/> 总是返回相同结果，调用本身不改变
/// 之后任何调用的结果。任务层只对实现了这个接口的匹配器在路由前并行预取模板查询；
/// 记录调用次数/顺序的测试替身不实现它，保持串行调用。
/// </summary>
public interface IConcurrentFeatureMatcher : IFeatureMatcher
{
    /// <summary>
    /// 模板集合的版本号。运行时注册改变了模板集合就增加；版本号不变时，同一帧同一参数的结果不变。
    /// 预取的结果只在读取时版本号仍与预取前相同才使用。
    /// </summary>
    long TemplateRevision { get; }
}

/// <summary>
/// 支持任务运行时注册模板的特征匹配器。目标主战员头像等模板不属于静态游戏素材，
/// 由任务在信息统计页面截取后注册。
/// </summary>
public interface IRuntimeFeatureMatcher : IFeatureMatcher
{
    RuntimeFeatureTemplate RegisterRuntimeTemplate(
        string featureName,
        BgraFrame sourceFrame,
        FeatureSearchRegion sourceRegion,
        FeatureSearchRegion targetRegion);

    void RegisterRuntimeTemplate(
        string featureName,
        RuntimeFeatureTemplate template);
}

public static class FeatureMatcherExtensions
{
    public static FeatureBox? FindOne(
        this IFeatureMatcher matcher,
        BgraFrame frame,
        string featureName,
        FeatureSearchRegion? region = null,
        double? threshold = null)
    {
        ArgumentNullException.ThrowIfNull(matcher);
        return matcher
            .Find(frame, featureName, region, threshold)
            .OrderByDescending(item => item.Confidence)
            .FirstOrDefault();
    }
}
