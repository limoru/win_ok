using System.Globalization;
using Automation.Core.Vision;

namespace Automation.Core.DeveloperTools;

/// <summary>One 「找图」 result in original image pixels.</summary>
public sealed record TemplateSearchHit(int X, int Y, int Width, int Height, double Score, double Scale = 1.0)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>「只在选区内查找」: converting the selection for the two matchers and mapping results back to the whole image.</summary>
public static class TemplateSearchArea
{
    // The feature matcher turns a relative region into pixels with floor(left)/ceiling(right); a quarter-pixel
    // inset keeps floating-point error from widening the area by one pixel on either side.
    private const double EdgeInset = 0.25;

    /// <summary>
    /// Relative region for <see cref="IFeatureMatcher.Find(Automation.Core.Frames.BgraFrame, string, FeatureSearchRegion?, double?)"/>
    /// that covers exactly the pixels of <paramref name="area"/> (clamped inside the frame).
    /// </summary>
    public static FeatureSearchRegion ToFeatureRegion(AnnotationPixelRect area, int frameWidth, int frameHeight)
    {
        var clamped = ScreenshotAnnotationGeometry.ClampRegionPixels(area.X, area.Y, area.Width, area.Height, frameWidth, frameHeight);
        return new FeatureSearchRegion(
            (clamped.X + EdgeInset) / frameWidth,
            (clamped.Y + EdgeInset) / frameHeight,
            (clamped.Right - EdgeInset) / frameWidth,
            (clamped.Bottom - EdgeInset) / frameHeight);
    }

    /// <summary>Pixels a relative region covers, with the feature matcher's rounding (floor left/top, ceiling right/bottom).</summary>
    public static AnnotationPixelRect PixelBounds(FeatureSearchRegion region, int frameWidth, int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(region);
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return default;
        }

        var left = Math.Clamp((int)Math.Floor(region.Left * frameWidth), 0, frameWidth);
        var top = Math.Clamp((int)Math.Floor(region.Top * frameHeight), 0, frameHeight);
        var right = Math.Clamp((int)Math.Ceiling(region.Right * frameWidth), 0, frameWidth);
        var bottom = Math.Clamp((int)Math.Ceiling(region.Bottom * frameHeight), 0, frameHeight);
        return new AnnotationPixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>The part of the frame cut out for an image-file template search (clamped inside the frame, at least 1x1).</summary>
    public static AnnotationPixelRect CropArea(AnnotationPixelRect area, int frameWidth, int frameHeight)
        => ScreenshotAnnotationGeometry.ClampRegionPixels(area.X, area.Y, area.Width, area.Height, frameWidth, frameHeight);

    /// <summary>A result found in a cropped search image, moved back to whole-image coordinates.</summary>
    public static TemplateSearchHit ToFrame(TemplateSearchHit hit, AnnotationPixelRect cropArea)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return hit with { X = hit.X + cropArea.X, Y = hit.Y + cropArea.Y };
    }

    /// <summary>True when the template is larger than the searched area, which can never match.</summary>
    public static bool TemplateExceedsArea(int templateWidth, int templateHeight, AnnotationPixelRect area)
        => templateWidth > area.Width || templateHeight > area.Height;

    /// <summary>
    /// Size a feature template is matched at on a frame, with the feature matcher's rule: templates cut from a
    /// screenshot of a known size are scaled by min(frame width / source width, frame height / source height);
    /// native-scale templates (source size 0) and frames of the source size use the template as it is.
    /// </summary>
    public static (int Width, int Height) ScaledTemplateSize(
        int templateWidth,
        int templateHeight,
        int sourceImageWidth,
        int sourceImageHeight,
        int frameWidth,
        int frameHeight)
    {
        if (sourceImageWidth <= 0
            || sourceImageHeight <= 0
            || (frameWidth == sourceImageWidth && frameHeight == sourceImageHeight))
        {
            return (templateWidth, templateHeight);
        }

        var scale = Math.Min(frameWidth / (double)sourceImageWidth, frameHeight / (double)sourceImageHeight);
        if (scale <= 0)
        {
            return (templateWidth, templateHeight);
        }

        return (
            Math.Max(1, (int)Math.Round(templateWidth * scale)),
            Math.Max(1, (int)Math.Round(templateHeight * scale)));
    }
}

/// <summary>Ordering, de-duplication and display text of 「找图」 results.</summary>
public static class TemplateSearchResults
{
    /// <summary>Two results overlapping more than this (intersection over union) are the same place; the better one is kept.</summary>
    public const double DuplicateOverlap = 0.5;

    public const int DefaultMaximum = 20;

    /// <summary>
    /// Moves the results by (offsetX, offsetY) (0 when they are already in image coordinates), sorts them by score
    /// (ties: top to bottom, then left to right), drops duplicates of a better result and keeps at most <paramref name="maximum"/>.
    /// The feature matcher returns one list per template of a feature, so the same place can appear more than once.
    /// </summary>
    public static IReadOnlyList<TemplateSearchHit> Arrange(
        IEnumerable<TemplateSearchHit> hits,
        int offsetX,
        int offsetY,
        int maximum = DefaultMaximum,
        double duplicateOverlap = DuplicateOverlap)
    {
        ArgumentNullException.ThrowIfNull(hits);
        if (maximum <= 0)
        {
            return [];
        }

        var kept = new List<TemplateSearchHit>();
        foreach (var hit in hits
                     .Where(hit => hit is { Width: > 0, Height: > 0 } && !double.IsNaN(hit.Score))
                     .Select(hit => hit with { X = hit.X + offsetX, Y = hit.Y + offsetY })
                     .OrderByDescending(hit => hit.Score)
                     .ThenBy(hit => hit.Y)
                     .ThenBy(hit => hit.X))
        {
            if (kept.Any(existing => Overlap(existing, hit) > duplicateOverlap))
            {
                continue;
            }

            kept.Add(hit);
            if (kept.Count >= maximum)
            {
                break;
            }
        }

        return kept;
    }

    /// <summary>Intersection over union of two results (0 when they do not touch).</summary>
    public static double Overlap(TemplateSearchHit first, TemplateSearchHit second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var width = Math.Min(first.Right, second.Right) - Math.Max(first.X, second.X);
        var height = Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Y, second.Y);
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        var intersection = (double)width * height;
        var union = ((double)first.Width * first.Height) + ((double)second.Width * second.Height) - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    /// <summary><c>1. (612, 344) 120x40 置信度 0.9531 缩放 1.00</c></summary>
    public static string Describe(TemplateSearchHit hit, int rank)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{rank}. ({hit.X}, {hit.Y}) {hit.Width}x{hit.Height} 置信度 {hit.Score:0.0000} 缩放 {hit.Scale:0.00}");
    }
}

/// <summary>A saved screenshot in the template folder.</summary>
public sealed record ScreenshotTemplateFile(string Path, string FileName, DateTime LastWriteTime, long Length);

/// <summary>Lists the PNG files of the template folder (「最近截图」).</summary>
public static class ScreenshotTemplateFiles
{
    public const int DefaultMaximum = 60;

    /// <summary>PNG files directly in <paramref name="directory"/>, newest first (ties by name); empty when the folder does not exist.</summary>
    public static IReadOnlyList<ScreenshotTemplateFile> List(string directory, int maximum = DefaultMaximum)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory) || maximum <= 0)
        {
            return [];
        }

        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(file => string.Equals(file.Extension, ScreenshotAnnotationPaths.TemplateFileExtension, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Take(maximum)
                .Select(file => new ScreenshotTemplateFile(file.FullName, file.Name, file.LastWriteTime, file.Length))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
