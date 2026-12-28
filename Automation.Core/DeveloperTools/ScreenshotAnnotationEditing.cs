using System.Globalization;

namespace Automation.Core.DeveloperTools;

/// <summary>A rectangle in view units (device-independent pixels of the preview window), not image pixels.</summary>
public readonly record struct PreviewRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>A position in view units or image pixels, depending on the method that takes it.</summary>
public readonly record struct PreviewPoint(double X, double Y);

/// <summary>Default names for annotations added with an empty name: 「区域 N」 / 「点 N」.</summary>
public static class ScreenshotAnnotationNaming
{
    public const string RegionPrefix = "区域";
    public const string PointPrefix = "点";

    public static string Prefix(ScreenshotAnnotationKind kind)
        => kind == ScreenshotAnnotationKind.Point ? PointPrefix : RegionPrefix;

    /// <summary>
    /// N is the number of annotations of the same kind plus one; a name that is already taken
    /// (for example after deleting one) is skipped so two annotations never get the same default name.
    /// </summary>
    public static string NextAutoLabel(ScreenshotAnnotationKind kind, IEnumerable<ScreenshotAnnotationItem> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        var items = existing.ToArray();
        var used = new HashSet<string>(items.Select(item => (item.Label ?? string.Empty).Trim()), StringComparer.Ordinal);
        var prefix = Prefix(kind);
        var number = items.Count(item => item.Kind == kind) + 1;
        while (used.Contains(Format(prefix, number)))
        {
            number++;
        }

        return Format(prefix, number);
    }

    /// <summary>The typed name (trimmed), or the automatic name when nothing was typed.</summary>
    public static string ResolveLabel(string? typed, ScreenshotAnnotationKind kind, IEnumerable<ScreenshotAnnotationItem> existing)
        => string.IsNullOrWhiteSpace(typed) ? NextAutoLabel(kind, existing) : typed.Trim();

    private static string Format(string prefix, int number)
        => string.Create(CultureInfo.InvariantCulture, $"{prefix} {number}");
}

public enum PreviewPopupSide
{
    Below,
    Above,
    Right,
    Left,
    Inside
}

public readonly record struct PreviewPopupPlacement(double X, double Y, PreviewPopupSide Side);

/// <summary>Where the name box that opens after drawing goes, so it never leaves the visible image area.</summary>
public static class PreviewPopupLayout
{
    public const double DefaultGap = 8;
    public const double DefaultMargin = 6;

    /// <summary>
    /// Tries below the anchor, then above it (near the bottom edge), then to its right, then to its left;
    /// below/above are left-aligned with the anchor and flip to right-aligned near the right edge. When
    /// nothing fits (a huge selection) the box is placed inside the viewport at its bottom edge.
    /// <paramref name="anchor"/> is the selection or point in viewport coordinates and may be partly off screen.
    /// </summary>
    public static PreviewPopupPlacement Place(
        PreviewRect anchor,
        double popupWidth,
        double popupHeight,
        double viewportWidth,
        double viewportHeight,
        double gap = DefaultGap,
        double margin = DefaultMargin)
    {
        var maxX = Math.Max(margin, viewportWidth - margin - popupWidth);
        var maxY = Math.Max(margin, viewportHeight - margin - popupHeight);

        var x = anchor.X;
        if (x + popupWidth > viewportWidth - margin)
        {
            x = anchor.Right - popupWidth;
        }

        x = Math.Clamp(x, margin, maxX);
        var below = anchor.Bottom + gap;
        if (FitsVertically(below))
        {
            return new PreviewPopupPlacement(x, below, PreviewPopupSide.Below);
        }

        var above = anchor.Y - gap - popupHeight;
        if (FitsVertically(above))
        {
            return new PreviewPopupPlacement(x, above, PreviewPopupSide.Above);
        }

        var y = Math.Clamp(anchor.Y, margin, maxY);
        var right = anchor.Right + gap;
        if (FitsHorizontally(right))
        {
            return new PreviewPopupPlacement(right, y, PreviewPopupSide.Right);
        }

        var left = anchor.X - gap - popupWidth;
        if (FitsHorizontally(left))
        {
            return new PreviewPopupPlacement(left, y, PreviewPopupSide.Left);
        }

        return new PreviewPopupPlacement(x, maxY, PreviewPopupSide.Inside);

        bool FitsVertically(double top)
            => top >= margin && top + popupHeight <= viewportHeight - margin;

        bool FitsHorizontally(double leftEdge)
            => leftEdge >= margin && leftEdge + popupWidth <= viewportWidth - margin;
    }
}

/// <summary>
/// Zoom of the preview image. The image layer is scaled with a layout transform, so mouse positions read
/// relative to the image layer stay in original image pixels; these helpers cover the view-side math
/// (fit to window, zoom steps, keeping the point under the cursor in place).
/// </summary>
public static class PreviewZoom
{
    public const double Minimum = 0.25;
    public const double Maximum = 4.0;

    private static readonly double[] Steps = [0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1, 1.25, 1.5, 2, 2.5, 3, 4];

    public static double Clamp(double zoom)
        => double.IsNaN(zoom) || zoom <= 0 ? 1 : Math.Clamp(zoom, Minimum, Maximum);

    /// <summary>Largest zoom that shows the whole image, never above 100% (a small image stays 1:1) and not below 25%.</summary>
    public static double Fit(int imageWidth, int imageHeight, double viewportWidth, double viewportHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return 1;
        }

        var zoom = Math.Min(viewportWidth / imageWidth, viewportHeight / imageHeight);
        return zoom >= 1 ? 1 : Math.Max(Minimum, zoom);
    }

    /// <summary>Next preset zoom (25% … 400%) in the given direction; positive zooms in.</summary>
    public static double Step(double current, int direction)
    {
        current = Clamp(current);
        if (direction > 0)
        {
            foreach (var step in Steps)
            {
                if (step > current + 1e-6)
                {
                    return step;
                }
            }

            return Maximum;
        }

        if (direction < 0)
        {
            for (var index = Steps.Length - 1; index >= 0; index--)
            {
                if (Steps[index] < current - 1e-6)
                {
                    return Steps[index];
                }
            }

            return Minimum;
        }

        return current;
    }

    public static string Format(double zoom)
        => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(Clamp(zoom) * 100, MidpointRounding.AwayFromZero):0}%");

    /// <summary>
    /// Image pixel → viewport position. <paramref name="contentOrigin"/> is where image pixel (0, 0) sits in the
    /// scrolled content at offset 0 (the image margin), <paramref name="scroll"/> the scroll offsets.
    /// </summary>
    public static PreviewPoint ImageToView(PreviewPoint image, double zoom, PreviewPoint contentOrigin, PreviewPoint scroll)
        => new(
            (image.X * zoom) + contentOrigin.X - scroll.X,
            (image.Y * zoom) + contentOrigin.Y - scroll.Y);

    /// <summary>Viewport position → image pixel coordinates (not rounded or clamped).</summary>
    public static PreviewPoint ViewToImage(PreviewPoint view, double zoom, PreviewPoint contentOrigin, PreviewPoint scroll)
    {
        zoom = Clamp(zoom);
        return new PreviewPoint(
            (view.X + scroll.X - contentOrigin.X) / zoom,
            (view.Y + scroll.Y - contentOrigin.Y) / zoom);
    }

    public static PreviewRect ImageRectToView(PreviewRect image, double zoom, PreviewPoint contentOrigin, PreviewPoint scroll)
    {
        var topLeft = ImageToView(new PreviewPoint(image.X, image.Y), zoom, contentOrigin, scroll);
        return new PreviewRect(topLeft.X, topLeft.Y, image.Width * zoom, image.Height * zoom);
    }

    /// <summary>Scroll offsets that keep <paramref name="imagePoint"/> under <paramref name="viewPoint"/> at <paramref name="newZoom"/> (never negative).</summary>
    public static PreviewPoint ScrollToKeep(PreviewPoint imagePoint, PreviewPoint viewPoint, double newZoom, PreviewPoint contentOrigin)
        => new(
            Math.Max(0, (imagePoint.X * newZoom) + contentOrigin.X - viewPoint.X),
            Math.Max(0, (imagePoint.Y * newZoom) + contentOrigin.Y - viewPoint.Y));
}

/// <summary>Which part of an annotation the mouse is on.</summary>
public enum AnnotationDragHandle
{
    None,
    Body,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

/// <summary>Hit testing, moving and corner resizing of annotations on the image (image pixel coordinates).</summary>
public static class ScreenshotAnnotationEditGeometry
{
    public const int MinimumRegionSize = 3;

    /// <summary>Corner (within <paramref name="handleRadius"/> pixels, corners win over the body), body (inside, edges inclusive) or none.</summary>
    public static AnnotationDragHandle HitTestRegion(AnnotationPixelRect rect, double x, double y, double handleRadius)
    {
        if (Near(rect.X, rect.Y))
        {
            return AnnotationDragHandle.TopLeft;
        }

        if (Near(rect.Right, rect.Y))
        {
            return AnnotationDragHandle.TopRight;
        }

        if (Near(rect.X, rect.Bottom))
        {
            return AnnotationDragHandle.BottomLeft;
        }

        if (Near(rect.Right, rect.Bottom))
        {
            return AnnotationDragHandle.BottomRight;
        }

        return x >= rect.X && x <= rect.Right && y >= rect.Y && y <= rect.Bottom
            ? AnnotationDragHandle.Body
            : AnnotationDragHandle.None;

        bool Near(double cornerX, double cornerY)
            => Math.Abs(x - cornerX) <= handleRadius && Math.Abs(y - cornerY) <= handleRadius;
    }

    /// <summary>True when (x, y) is within <paramref name="radius"/> pixels of the point annotation's pixel centre.</summary>
    public static bool HitTestPoint(AnnotationPixelRect point, double x, double y, double radius)
    {
        var dx = x - (point.X + 0.5);
        var dy = y - (point.Y + 0.5);
        return (dx * dx) + (dy * dy) <= radius * radius;
    }

    /// <summary>
    /// The annotation under (x, y): the nearest point annotation within <paramref name="pointRadius"/>, otherwise
    /// the smallest region containing the position (so a small box inside a big one stays clickable). Returns the list position.
    /// </summary>
    public static int? FindAt(IReadOnlyList<ScreenshotAnnotationItem> items, double x, double y, double pointRadius)
    {
        ArgumentNullException.ThrowIfNull(items);
        int? bestPoint = null;
        var bestDistance = double.MaxValue;
        int? bestRegion = null;
        var bestArea = long.MaxValue;
        for (var position = 0; position < items.Count; position++)
        {
            var item = items[position];
            if (item.IsPoint)
            {
                var dx = x - (item.Pixels.X + 0.5);
                var dy = y - (item.Pixels.Y + 0.5);
                var distance = (dx * dx) + (dy * dy);
                if (distance <= pointRadius * pointRadius && distance < bestDistance)
                {
                    bestDistance = distance;
                    bestPoint = position;
                }

                continue;
            }

            var pixels = item.Pixels;
            if (x < pixels.X || x > pixels.Right || y < pixels.Y || y > pixels.Bottom)
            {
                continue;
            }

            var area = (long)pixels.Width * pixels.Height;
            if (area < bestArea)
            {
                bestArea = area;
                bestRegion = position;
            }
        }

        return bestPoint ?? bestRegion;
    }

    /// <summary>Moves by (dx, dy) and keeps the whole rectangle (same size) inside the frame. Points are clamped to the last pixel.</summary>
    public static AnnotationPixelRect Move(AnnotationPixelRect rect, int dx, int dy, int frameWidth, int frameHeight, bool isPoint = false)
    {
        RequireFrame(frameWidth, frameHeight);
        if (isPoint)
        {
            return ScreenshotAnnotationGeometry.ClampPointPixels(rect.X + dx, rect.Y + dy, frameWidth, frameHeight);
        }

        var width = Math.Clamp(rect.Width, 1, frameWidth);
        var height = Math.Clamp(rect.Height, 1, frameHeight);
        return new AnnotationPixelRect(
            Math.Clamp(rect.X + dx, 0, frameWidth - width),
            Math.Clamp(rect.Y + dy, 0, frameHeight - height),
            width,
            height);
    }

    /// <summary>
    /// Drags one corner to (x, y) while the opposite corner stays put. Dragging past the opposite corner flips
    /// the rectangle; it never gets smaller than <paramref name="minimumSize"/> and stays inside the frame.
    /// </summary>
    public static AnnotationPixelRect Resize(
        AnnotationPixelRect rect,
        AnnotationDragHandle handle,
        int x,
        int y,
        int frameWidth,
        int frameHeight,
        int minimumSize = MinimumRegionSize)
    {
        RequireFrame(frameWidth, frameHeight);
        (int X, int Y, int DirectionX, int DirectionY) anchor = handle switch
        {
            AnnotationDragHandle.TopLeft => (rect.Right, rect.Bottom, -1, -1),
            AnnotationDragHandle.TopRight => (rect.X, rect.Bottom, 1, -1),
            AnnotationDragHandle.BottomLeft => (rect.Right, rect.Y, -1, 1),
            AnnotationDragHandle.BottomRight => (rect.X, rect.Y, 1, 1),
            _ => (0, 0, 0, 0)
        };
        if (anchor.DirectionX == 0)
        {
            return rect;
        }

        var fixedX = Math.Clamp(anchor.X, 0, frameWidth);
        var fixedY = Math.Clamp(anchor.Y, 0, frameHeight);
        var movingX = KeepMinimum(fixedX, Math.Clamp(x, 0, frameWidth), minimumSize, anchor.DirectionX, frameWidth);
        var movingY = KeepMinimum(fixedY, Math.Clamp(y, 0, frameHeight), minimumSize, anchor.DirectionY, frameHeight);
        var left = Math.Min(fixedX, movingX);
        var top = Math.Min(fixedY, movingY);
        return ScreenshotAnnotationGeometry.ClampRegionPixels(
            left,
            top,
            Math.Max(fixedX, movingX) - left,
            Math.Max(fixedY, movingY) - top,
            frameWidth,
            frameHeight);
    }

    /// <summary>Annotation moved by (dx, dy) from <paramref name="original"/>; relative coordinates follow, OCR text is dropped.</summary>
    public static ScreenshotAnnotationItem MoveItem(ScreenshotAnnotationItem original, int dx, int dy, int frameWidth, int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(original);
        return ScreenshotAnnotationGeometry.WithPixels(
            original,
            Move(original.Pixels, dx, dy, frameWidth, frameHeight, original.IsPoint),
            frameWidth,
            frameHeight);
    }

    /// <summary>Region annotation with one corner dragged to (x, y); points are returned unchanged.</summary>
    public static ScreenshotAnnotationItem ResizeItem(
        ScreenshotAnnotationItem original,
        AnnotationDragHandle handle,
        int x,
        int y,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original.IsPoint
            ? original
            : ScreenshotAnnotationGeometry.WithPixels(
                original,
                Resize(original.Pixels, handle, x, y, frameWidth, frameHeight),
                frameWidth,
                frameHeight);
    }

    private static int KeepMinimum(int fixedValue, int moving, int minimum, int defaultDirection, int limit)
    {
        var delta = moving - fixedValue;
        if (Math.Abs(delta) >= minimum)
        {
            return moving;
        }

        var direction = delta == 0 ? defaultDirection : Math.Sign(delta);
        var candidate = fixedValue + (direction * minimum);
        if (candidate < 0 || candidate > limit)
        {
            candidate = fixedValue - (direction * minimum);
        }

        return Math.Clamp(candidate, 0, limit);
    }

    private static void RequireFrame(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameWidth));
        }

        if (frameHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameHeight));
        }
    }
}
