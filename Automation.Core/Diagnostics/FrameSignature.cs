using Automation.Core.Frames;

namespace Automation.Core.Diagnostics;

/// <summary>
/// A cheap down-sampled luminance signature of a frame. Used to decide whether the
/// screen actually changed between two frames without paying for OCR.
/// </summary>
public sealed record FrameSignature(byte[] Gray, int Width, int Height)
{
    public const int DefaultWidth = 64;
    public const int DefaultHeight = 36;

    public static FrameSignature Compute(
        BgraFrame frame,
        int width = DefaultWidth,
        int height = DefaultHeight)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (frame.Width <= 0 || frame.Height <= 0)
        {
            throw new ArgumentException("The frame is empty.", nameof(frame));
        }

        var gray = new byte[width * height];
        var pixels = frame.Pixels;
        for (var gy = 0; gy < height; gy++)
        {
            var sy = Math.Min(frame.Height - 1, gy * frame.Height / height);
            for (var gx = 0; gx < width; gx++)
            {
                var sx = Math.Min(frame.Width - 1, gx * frame.Width / width);
                var index = ((sy * frame.Width) + sx) * 4;
                var blue = pixels[index];
                var green = pixels[index + 1];
                var red = pixels[index + 2];
                gray[(gy * width) + gx] = (byte)((red * 77 + green * 150 + blue * 29) >> 8);
            }
        }

        return new FrameSignature(gray, width, height);
    }

    /// <summary>
    /// Mean absolute luminance difference against another signature, restricted to a
    /// normalised region. Returns NaN when the signatures are not comparable.
    /// </summary>
    public double MeanAbsoluteDifference(
        FrameSignature? other,
        double left = 0,
        double top = 0,
        double right = 1,
        double bottom = 1)
    {
        if (other is null || other.Width != Width || other.Height != Height)
        {
            return double.NaN;
        }

        var x0 = Math.Clamp((int)Math.Floor(left * Width), 0, Width - 1);
        var y0 = Math.Clamp((int)Math.Floor(top * Height), 0, Height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(right * Width), x0 + 1, Width);
        var y1 = Math.Clamp((int)Math.Ceiling(bottom * Height), y0 + 1, Height);

        long sum = 0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            var rowOffset = y * Width;
            for (var x = x0; x < x1; x++)
            {
                sum += Math.Abs(Gray[rowOffset + x] - other.Gray[rowOffset + x]);
                count++;
            }
        }

        return count == 0 ? double.NaN : sum / (double)count;
    }
}
