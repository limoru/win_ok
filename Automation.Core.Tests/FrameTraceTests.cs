using Automation.Core.Diagnostics;
using Automation.Core.Frames;
using Xunit;

namespace Automation.Core.Tests;

public sealed class FrameTraceTests
{
    private static BgraFrame Solid(int width, int height, byte blue, byte green, byte red)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = blue;
            pixels[index + 1] = green;
            pixels[index + 2] = red;
            pixels[index + 3] = 255;
        }

        return new BgraFrame(width, height, pixels);
    }

    [Fact]
    public void SignatureIsStableForIdenticalFrames()
    {
        var frame = Solid(320, 180, 10, 20, 30);
        var first = FrameSignature.Compute(frame);
        var second = FrameSignature.Compute(frame);

        Assert.Equal(0, first.MeanAbsoluteDifference(second));
        Assert.Equal(64, first.Width);
        Assert.Equal(36, first.Height);
    }

    [Fact]
    public void SignatureDetectsLuminanceChange()
    {
        var dark = FrameSignature.Compute(Solid(320, 180, 0, 0, 0));
        var bright = FrameSignature.Compute(Solid(320, 180, 255, 255, 255));

        var difference = dark.MeanAbsoluteDifference(bright);

        Assert.True(difference > 200, $"expected a large difference, got {difference}");
    }

    [Fact]
    public void RegionDifferenceOnlyLooksAtTheRegion()
    {
        var width = 64;
        var height = 36;
        var left = new byte[width * height];
        var right = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var index = (y * width) + x;
                left[index] = 10;
                // Only the bottom-right corner changes, outside the center region.
                right[index] = x >= 50 && y >= 30 ? (byte)200 : (byte)10;
            }
        }

        var a = new FrameSignature(left, width, height);
        var b = new FrameSignature(right, width, height);

        var center = a.MeanAbsoluteDifference(b, 0.25, 0.30, 0.75, 0.70);
        var bottomRight = a.MeanAbsoluteDifference(b, 0.62, 0.78, 1.0, 1.0);

        Assert.Equal(0, center);
        Assert.True(bottomRight > 0, $"expected a positive difference, got {bottomRight}");
    }

    [Fact]
    public void MeasureReportsIntervalAndFirstFrameHasNoDifference()
    {
        var sessionId = $"trace-test-{Guid.NewGuid():N}";
        var frame = Solid(160, 90, 0, 0, 0);
        var signature = FrameSignature.Compute(frame);

        var first = FrameTraceWriter.Measure(sessionId, signature);
        Assert.True(double.IsNaN(first.Full));

        Thread.Sleep(15);
        var second = FrameTraceWriter.Measure(sessionId, signature);

        Assert.Equal(0, second.Full);
        Assert.True(second.IntervalMs > 0, $"expected a positive interval, got {second.IntervalMs}");
    }

    [Fact]
    public void MeasureIsIsolatedPerSession()
    {
        var frame = Solid(160, 90, 0, 0, 0);
        var signature = FrameSignature.Compute(frame);

        FrameTraceWriter.Measure($"trace-a-{Guid.NewGuid():N}", signature);
        var other = FrameTraceWriter.Measure($"trace-b-{Guid.NewGuid():N}", signature);

        Assert.True(double.IsNaN(other.Full));
    }
}
