using Automation.Core.Frames;

namespace Automation.Core.Diagnostics;

/// <summary>一个锚点区域的比较结果。<see cref="Change"/> 为 NaN 表示这个区域没有可比的文字笔画（对比度不够或尺寸不符）。</summary>
/// <param name="Change">决策帧上文字笔画像素在新帧上的平均绝对亮度差（0–255）。</param>
/// <param name="StrokePixels">参与比较的笔画像素数。</param>
/// <param name="Contrast">决策帧区域里最亮像素与平均亮度之差。</param>
public readonly record struct AnchorStrokeChange(double Change, int StrokePixels, double Contrast);

/// <summary>
/// 比较两帧同一块固定界面文字（锚点）是否还在：取决策帧上这块区域里的「笔画」像素（亮度不低于
/// 平均值 + (最大值 − 平均值) / 2），算它们在新帧上的平均绝对亮度差。
///
/// 只看笔画、不看整块：动画页面的背景（模糊的战斗画面、发光的卡面）在文字后面一直在动，整块比较会被背景带高；
/// 而不透明的界面文字本身不动。换页时这些笔画像素会变成别的东西（暗背景、别的控件），差异很大。
/// 亮度换算与 <see cref="FrameSignature"/> 相同：(R×77 + G×150 + B×29) / 256。
/// </summary>
public static class FrameAnchorDifference
{
    /// <summary>区域最亮像素比平均亮度至少高这么多，才认为里面有文字笔画可比。</summary>
    public const double MinimumContrast = 40;

    public static AnchorStrokeChange Measure(BgraFrame before, BgraFrame after, int x, int y, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (before.Width != after.Width || before.Height != after.Height || before.Width <= 0 || before.Height <= 0)
        {
            return new AnchorStrokeChange(double.NaN, 0, 0);
        }

        var left = Math.Clamp(x, 0, before.Width);
        var top = Math.Clamp(y, 0, before.Height);
        var right = Math.Clamp(x + width, left, before.Width);
        var bottom = Math.Clamp(y + height, top, before.Height);
        var count = (right - left) * (bottom - top);
        if (count <= 0)
        {
            return new AnchorStrokeChange(double.NaN, 0, 0);
        }

        long sum = 0;
        var max = 0;
        for (var row = top; row < bottom; row++)
        {
            var offset = ((row * before.Width) + left) * 4;
            for (var column = left; column < right; column++)
            {
                var luminance = Luminance(before.Pixels, offset);
                sum += luminance;
                max = Math.Max(max, luminance);
                offset += 4;
            }
        }

        var mean = sum / (double)count;
        var contrast = max - mean;
        if (contrast < MinimumContrast)
        {
            return new AnchorStrokeChange(double.NaN, 0, contrast);
        }

        var threshold = mean + (contrast / 2);
        long difference = 0;
        var strokes = 0;
        for (var row = top; row < bottom; row++)
        {
            var offset = ((row * before.Width) + left) * 4;
            for (var column = left; column < right; column++)
            {
                var luminance = Luminance(before.Pixels, offset);
                if (luminance >= threshold)
                {
                    difference += Math.Abs(Luminance(after.Pixels, offset) - luminance);
                    strokes++;
                }

                offset += 4;
            }
        }

        return strokes == 0
            ? new AnchorStrokeChange(double.NaN, 0, contrast)
            : new AnchorStrokeChange(difference / (double)strokes, strokes, contrast);
    }

    private static int Luminance(byte[] pixels, int offset)
        => ((pixels[offset + 2] * 77) + (pixels[offset + 1] * 150) + (pixels[offset] * 29)) >> 8;
}
