using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Automation.Core.Vision;

namespace Kes.Gui.DeveloperTools;

/// <summary>
/// Draws user annotations, decision-snapshot regions and OCR boxes. The same drawing code feeds the
/// on-screen overlay (a <see cref="DrawingImage"/> exactly the size of the picture) and annotated.png
/// (a <see cref="RenderTargetBitmap"/> with the original pixel size), so what the user sees is what gets saved.
/// </summary>
public static class ScreenshotAnnotationRenderer
{
    private static readonly Color[] Palette =
    [
        Color.FromRgb(255, 77, 79),
        Color.FromRgb(255, 197, 61),
        Color.FromRgb(54, 207, 201),
        Color.FromRgb(179, 127, 235),
        Color.FromRgb(115, 209, 61),
        Color.FromRgb(255, 133, 192),
        Color.FromRgb(64, 169, 255),
        Color.FromRgb(250, 140, 22),
        Color.FromRgb(186, 230, 55),
        Color.FromRgb(247, 89, 171)
    ];

    private static readonly Color[] SnapshotPalette =
    [
        Color.FromRgb(0, 213, 255),
        Color.FromRgb(255, 176, 32),
        Color.FromRgb(126, 231, 135),
        Color.FromRgb(255, 99, 132),
        Color.FromRgb(179, 136, 255),
        Color.FromRgb(255, 214, 102)
    ];

    private static readonly Typeface RegularTypeface = new(
        new FontFamily("Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private static readonly Typeface BoldTypeface = new(
        new FontFamily("Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    /// <summary>Annotation colour by its 1-based number.</summary>
    public static Color ColorFor(int index)
        => Palette[(Math.Max(1, index) - 1) % Palette.Length];

    public static SolidColorBrush BrushFor(int index)
    {
        var brush = new SolidColorBrush(ColorFor(index));
        brush.Freeze();
        return brush;
    }

    /// <param name="displayScale">
    /// Extra factor for line widths and label sizes of the on-screen overlay: the preview passes 1 / zoom
    /// (clamped) so labels keep their on-screen size when the image is zoomed out. annotated.png always uses 1.
    /// </param>
    public static DrawingImage CreateAnnotationOverlay(
        IReadOnlyList<ScreenshotAnnotationItem> items,
        int width,
        int height,
        int? highlightIndex,
        double pixelsPerDip,
        double displayScale = 1)
        => CreateOverlay(width, height, drawing => DrawAnnotations(drawing, items, width, height, highlightIndex, pixelsPerDip, displayScale));

    public static DrawingImage CreateSnapshotOverlay(
        DecisionSnapshotView snapshot,
        bool showRegions,
        bool showOcrLines,
        int width,
        int height,
        double pixelsPerDip,
        double displayScale = 1)
        => CreateOverlay(width, height, drawing =>
        {
            if (showOcrLines)
            {
                DrawOcrLines(drawing, snapshot.OcrLines, width, pixelsPerDip, displayScale);
            }

            if (showRegions)
            {
                DrawSnapshotRegions(drawing, snapshot.Regions, width, height, pixelsPerDip, displayScale);
            }
        });

    /// <summary>annotated.png: the original picture plus every user annotation, at the original pixel size.</summary>
    public static BitmapSource RenderAnnotated(BitmapSource source, ScreenshotAnnotationDocument document)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(document);
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawImage(source, new Rect(0, 0, width, height));
            drawing.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
            DrawAnnotations(drawing, document.Annotations, width, height, null, 1.0, 1.0);
            drawing.Pop();
        }

        var bitmap = new RenderTargetBitmap(Math.Max(1, width), Math.Max(1, height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    public static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>Loads an image file as 96-DPI BGRA32 so screen layout, OCR, template search and saved files share one pixel grid.</summary>
    public static (BitmapSource Image, BgraFrame Frame) LoadImage(string path)
    {
        BitmapFrame decoded;
        using (var stream = File.OpenRead(path))
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
            decoded = decoder.Frames[0];
        }

        var converted = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        var frame = new BgraFrame(width, height, pixels);
        return (CreateBitmap(frame), frame);
    }

    public static BitmapSource CreateBitmap(BgraFrame frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static DrawingImage CreateOverlay(int width, int height, Action<DrawingContext> draw)
    {
        var bounds = new Rect(0, 0, Math.Max(1, width), Math.Max(1, height));
        var group = new DrawingGroup();
        using (var drawing = group.Open())
        {
            // A transparent full-size rectangle pins the drawing bounds to the picture so Stretch=Fill maps 1:1.
            drawing.DrawRectangle(Brushes.Transparent, null, bounds);
            if (width > 0 && height > 0)
            {
                draw(drawing);
            }
        }

        group.ClipGeometry = new RectangleGeometry(bounds);
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static double ScaleFor(int width, double displayScale = 1)
        => Math.Clamp(width / 1600d, 0.75, 2.5) * (double.IsNaN(displayScale) || displayScale <= 0 ? 1 : displayScale);

    private static void DrawAnnotations(
        DrawingContext drawing,
        IReadOnlyList<ScreenshotAnnotationItem> items,
        int width,
        int height,
        int? highlightIndex,
        double pixelsPerDip,
        double displayScale)
    {
        var scale = ScaleFor(width, displayScale);
        foreach (var item in items)
        {
            var highlighted = highlightIndex == item.Index;
            if (item.IsPoint)
            {
                DrawPoint(drawing, item, width, height, scale, highlighted, pixelsPerDip);
            }
            else
            {
                DrawRegion(drawing, item, width, height, scale, highlighted, pixelsPerDip);
            }
        }
    }

    private static void DrawRegion(
        DrawingContext drawing,
        ScreenshotAnnotationItem item,
        int width,
        int height,
        double scale,
        bool highlighted,
        double pixelsPerDip)
    {
        var color = ColorFor(item.Index);
        var rect = new Rect(item.Pixels.X, item.Pixels.Y, Math.Max(1, item.Pixels.Width), Math.Max(1, item.Pixels.Height));
        var thickness = (highlighted ? 4 : 2.5) * scale;
        drawing.DrawRectangle(
            Frozen(new SolidColorBrush(Color.FromArgb(highlighted ? (byte)70 : (byte)36, color.R, color.G, color.B))),
            FrozenPen(Color.FromArgb(150, 0, 0, 0), thickness + (2 * scale)),
            rect);
        drawing.DrawRectangle(null, FrozenPen(color, thickness), rect);
        if (highlighted)
        {
            var outline = new Pen(Brushes.White, Math.Max(1, scale)) { DashStyle = new DashStyle([4, 3], 0) };
            outline.Freeze();
            var inflated = rect;
            inflated.Inflate(thickness + (3 * scale), thickness + (3 * scale));
            drawing.DrawRectangle(null, outline, inflated);
        }

        var text = CreateLabel(item, color, scale, width, pixelsPerDip, out var chipBrush);
        var padX = 6 * scale;
        var padY = 2 * scale;
        var chipWidth = text.Width + (2 * padX);
        var chipHeight = text.Height + (2 * padY);
        var chipY = rect.Y - chipHeight - (thickness / 2);
        if (chipY < 0)
        {
            chipY = rect.Y + (thickness / 2) + 1;
        }

        var chipX = Math.Clamp(rect.X - (thickness / 2), 0, Math.Max(0, width - chipWidth));
        chipY = Math.Clamp(chipY, 0, Math.Max(0, height - chipHeight));
        drawing.DrawRoundedRectangle(chipBrush, null, new Rect(chipX, chipY, chipWidth, chipHeight), 3 * scale, 3 * scale);
        drawing.DrawText(text, new Point(chipX + padX, chipY + padY));
    }

    private static void DrawPoint(
        DrawingContext drawing,
        ScreenshotAnnotationItem item,
        int width,
        int height,
        double scale,
        bool highlighted,
        double pixelsPerDip)
    {
        var color = ColorFor(item.Index);
        var center = new Point(item.Pixels.X + 0.5, item.Pixels.Y + 0.5);
        var radius = (highlighted ? 13 : 10) * scale;
        var thickness = (highlighted ? 3.5 : 2.5) * scale;
        var shadow = FrozenPen(Color.FromArgb(160, 0, 0, 0), thickness + (2 * scale));
        var pen = FrozenPen(color, thickness);
        var arm = radius * 1.9;
        var gap = radius * 0.45;
        foreach (var currentPen in new[] { shadow, pen })
        {
            drawing.DrawEllipse(null, currentPen, center, radius, radius);
            drawing.DrawLine(currentPen, new Point(center.X - arm, center.Y), new Point(center.X - gap, center.Y));
            drawing.DrawLine(currentPen, new Point(center.X + gap, center.Y), new Point(center.X + arm, center.Y));
            drawing.DrawLine(currentPen, new Point(center.X, center.Y - arm), new Point(center.X, center.Y - gap));
            drawing.DrawLine(currentPen, new Point(center.X, center.Y + gap), new Point(center.X, center.Y + arm));
        }

        drawing.DrawEllipse(Frozen(new SolidColorBrush(color)), FrozenPen(Color.FromArgb(200, 0, 0, 0), Math.Max(1, scale)), center, 2.5 * scale, 2.5 * scale);
        if (highlighted)
        {
            var outline = new Pen(Brushes.White, Math.Max(1, scale)) { DashStyle = new DashStyle([4, 3], 0) };
            outline.Freeze();
            drawing.DrawEllipse(null, outline, center, radius + (5 * scale), radius + (5 * scale));
        }

        var text = CreateLabel(item, color, scale, width, pixelsPerDip, out var chipBrush);
        var padX = 6 * scale;
        var padY = 2 * scale;
        var chipWidth = text.Width + (2 * padX);
        var chipHeight = text.Height + (2 * padY);
        var chipX = center.X + arm + (3 * scale);
        if (chipX + chipWidth > width)
        {
            chipX = center.X - arm - (3 * scale) - chipWidth;
        }

        chipX = Math.Clamp(chipX, 0, Math.Max(0, width - chipWidth));
        var chipY = Math.Clamp(center.Y - (chipHeight / 2), 0, Math.Max(0, height - chipHeight));
        drawing.DrawRoundedRectangle(chipBrush, null, new Rect(chipX, chipY, chipWidth, chipHeight), 3 * scale, 3 * scale);
        drawing.DrawText(text, new Point(chipX + padX, chipY + padY));
    }

    private static FormattedText CreateLabel(
        ScreenshotAnnotationItem item,
        Color color,
        double scale,
        int width,
        double pixelsPerDip,
        out Brush chipBrush)
    {
        var label = string.IsNullOrWhiteSpace(item.Label) ? "（未命名）" : item.Label.Trim();
        var textBrush = IsLight(color) ? Brushes.Black : Brushes.White;
        chipBrush = Frozen(new SolidColorBrush(Color.FromArgb(230, color.R, color.G, color.B)));
        return CreateText(
            $"{item.Index.ToString(CultureInfo.InvariantCulture)}. {label}",
            Math.Clamp(13 * scale, 11, 28),
            textBrush,
            BoldTypeface,
            Math.Max(60, Math.Min(width * 0.5, 520 * scale)),
            pixelsPerDip);
    }

    private static void DrawSnapshotRegions(
        DrawingContext drawing,
        IReadOnlyList<DecisionSnapshotRegionMetadata> regions,
        int width,
        int height,
        double pixelsPerDip,
        double displayScale)
    {
        var scale = ScaleFor(width, displayScale);
        for (var index = 0; index < regions.Count; index++)
        {
            var region = regions[index];
            var color = SnapshotPalette[index % SnapshotPalette.Length];
            var rect = new Rect(region.Pixels.X, region.Pixels.Y, Math.Max(1, region.Pixels.Width), Math.Max(1, region.Pixels.Height));
            var pen = new Pen(new SolidColorBrush(color), 2 * scale) { DashStyle = new DashStyle([5, 3], 0) };
            pen.Freeze();
            drawing.DrawRectangle(Frozen(new SolidColorBrush(Color.FromArgb(14, color.R, color.G, color.B))), pen, rect);

            var text = CreateText(
                $"程序：{(string.IsNullOrWhiteSpace(region.Label) ? region.Id : region.Label)}",
                Math.Clamp(11 * scale, 10, 22),
                Frozen(new SolidColorBrush(color)),
                RegularTypeface,
                Math.Max(60, Math.Min(rect.Width - 6, 420 * scale)),
                pixelsPerDip);
            var chip = new Rect(
                Math.Clamp(rect.X + 2, 0, Math.Max(0, width - text.Width - 8)),
                Math.Clamp(rect.Y + 2, 0, Math.Max(0, height - text.Height - 4)),
                text.Width + 8,
                text.Height + 4);
            drawing.DrawRectangle(Frozen(new SolidColorBrush(Color.FromArgb(190, 5, 16, 25))), null, chip);
            drawing.DrawText(text, new Point(chip.X + 4, chip.Y + 2));
        }
    }

    private static void DrawOcrLines(
        DrawingContext drawing,
        IReadOnlyList<OcrTextLine> lines,
        int width,
        double pixelsPerDip,
        double displayScale)
    {
        var scale = ScaleFor(width, displayScale);
        var pen = FrozenPen(Color.FromArgb(220, 74, 222, 128), 1.4 * scale);
        var fill = Frozen(new SolidColorBrush(Color.FromArgb(18, 74, 222, 128)));
        var labelBackground = Frozen(new SolidColorBrush(Color.FromArgb(205, 14, 42, 27)));
        var textBrush = Frozen(new SolidColorBrush(Color.FromRgb(205, 255, 218)));
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text))
            {
                continue;
            }

            var rect = new Rect(line.Region.X, line.Region.Y, Math.Max(1, line.Region.Width), Math.Max(1, line.Region.Height));
            drawing.DrawRectangle(fill, pen, rect);
            var text = CreateText(
                line.Text,
                Math.Clamp(10 * scale, 9, 20),
                textBrush,
                RegularTypeface,
                Math.Max(60, rect.Width * 2.5),
                pixelsPerDip);
            var labelRect = new Rect(
                Math.Clamp(rect.X, 0, Math.Max(0, width - text.Width - 6)),
                Math.Max(0, rect.Y - text.Height - 3),
                text.Width + 6,
                text.Height + 2);
            drawing.DrawRectangle(labelBackground, null, labelRect);
            drawing.DrawText(text, new Point(labelRect.X + 3, labelRect.Y + 1));
        }
    }

    private static FormattedText CreateText(
        string text,
        double fontSize,
        Brush brush,
        Typeface typeface,
        double maxWidth,
        double pixelsPerDip)
    {
        var formatted = new FormattedText(
            text ?? string.Empty,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            pixelsPerDip <= 0 ? 1.0 : pixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        return formatted;
    }

    private static bool IsLight(Color color)
        => ((0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B)) / 255 > 0.62;

    private static T Frozen<T>(T freezable)
        where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }
}
