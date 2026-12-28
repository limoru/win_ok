using Automation.Core.Vision;

namespace Automation.Core.DeveloperTools;

/// <summary>Kind of a user annotation drawn in the 1:1 developer preview.</summary>
public enum ScreenshotAnnotationKind
{
    Region,
    Point
}

/// <summary>Values of <c>source.kind</c> in annotations.json.</summary>
public static class ScreenshotAnnotationSourceKinds
{
    public const string Capture = "capture";
    public const string File = "file";
    public const string DecisionSnapshot = "decision-snapshot";
    public const string Annotation = "annotation";
}

/// <summary>
/// 0–1 relative rectangle with the origin at the top-left corner. Same convention as the
/// task code's <c>RelativeRegion</c> / Python <c>box_of_screen</c>. A point annotation stores
/// its position as a degenerate rectangle (<c>Left == Right == X</c>, <c>Top == Bottom == Y</c>).
/// </summary>
public readonly record struct AnnotationRelativeRect(double Left, double Top, double Right, double Bottom)
{
    public double X => Left;
    public double Y => Top;
}

/// <summary>Pixel rectangle in the original image. Points use <c>Width == Height == 0</c>.</summary>
public readonly record struct AnnotationPixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

public sealed record ScreenshotAnnotationItem(
    int Index,
    ScreenshotAnnotationKind Kind,
    string Label,
    string Note,
    AnnotationRelativeRect Relative,
    AnnotationPixelRect Pixels,
    string? OcrText = null)
{
    public bool IsPoint => Kind == ScreenshotAnnotationKind.Point;
}

public sealed record ScreenshotAnnotationSource(
    string Kind,
    string? Path = null,
    string? ReasonId = null,
    string? PageLabel = null);

/// <summary>File names (relative to the annotation folder) of the images that go with the JSON.</summary>
public sealed record ScreenshotAnnotationImages(string Original, string Annotated);

public sealed record ScreenshotAnnotationDocument(
    int SchemaVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    ScreenshotAnnotationSource Source,
    int FrameWidth,
    int FrameHeight,
    ScreenshotAnnotationImages? Images,
    string Note,
    IReadOnlyList<ScreenshotAnnotationItem> Annotations)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Returns the document for an image of the given size. When the stored frame size differs
    /// (or is missing), pixel coordinates are recomputed from the relative coordinates.
    /// </summary>
    public ScreenshotAnnotationDocument FitTo(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height));
        }

        if (width == FrameWidth && height == FrameHeight)
        {
            return this;
        }

        return this with
        {
            FrameWidth = width,
            FrameHeight = height,
            Annotations = Annotations
                .Select(item => item with
                {
                    Pixels = ScreenshotAnnotationGeometry.ToPixels(item.Relative, item.Kind, width, height)
                })
                .ToArray()
        };
    }

    /// <summary>Numbers the annotations 1..n in list order.</summary>
    public static IReadOnlyList<ScreenshotAnnotationItem> Renumber(IEnumerable<ScreenshotAnnotationItem> items)
        => items.Select((item, position) => item with { Index = position + 1 }).ToArray();
}

/// <summary>Pixel ↔ relative conversions with clamping to the frame.</summary>
public static class ScreenshotAnnotationGeometry
{
    public const int RelativeDecimals = 4;

    public static double RoundRelative(double value)
        => Math.Round(value, RelativeDecimals, MidpointRounding.AwayFromZero);

    /// <summary>Normalizes a pixel rectangle (negative sizes allowed) and clamps it inside the frame; at least 1x1.</summary>
    public static AnnotationPixelRect ClampRegionPixels(int x, int y, int width, int height, int frameWidth, int frameHeight)
    {
        RequireFrame(frameWidth, frameHeight);
        if (width < 0)
        {
            x += width;
            width = -width;
        }

        if (height < 0)
        {
            y += height;
            height = -height;
        }

        var left = Math.Clamp(x, 0, frameWidth - 1);
        var top = Math.Clamp(y, 0, frameHeight - 1);
        var right = Math.Clamp((long)x + width, left + 1L, frameWidth);
        var bottom = Math.Clamp((long)y + height, top + 1L, frameHeight);
        return new AnnotationPixelRect(left, top, (int)(right - left), (int)(bottom - top));
    }

    public static AnnotationPixelRect ClampPointPixels(int x, int y, int frameWidth, int frameHeight)
    {
        RequireFrame(frameWidth, frameHeight);
        return new AnnotationPixelRect(
            Math.Clamp(x, 0, frameWidth - 1),
            Math.Clamp(y, 0, frameHeight - 1),
            0,
            0);
    }

    /// <summary>Relative coordinates (rounded to 4 decimals) of an already clamped pixel rectangle or point.</summary>
    public static AnnotationRelativeRect ToRelative(AnnotationPixelRect pixels, int frameWidth, int frameHeight)
    {
        RequireFrame(frameWidth, frameHeight);
        return new AnnotationRelativeRect(
            RoundRelative(Math.Clamp((double)pixels.X / frameWidth, 0, 1)),
            RoundRelative(Math.Clamp((double)pixels.Y / frameHeight, 0, 1)),
            RoundRelative(Math.Clamp((double)pixels.Right / frameWidth, 0, 1)),
            RoundRelative(Math.Clamp((double)pixels.Bottom / frameHeight, 0, 1)));
    }

    /// <summary>Orders the edges and clamps them to 0–1, rounded to 4 decimals.</summary>
    public static AnnotationRelativeRect NormalizeRelative(double left, double top, double right, double bottom)
    {
        var l = Clamp01(Math.Min(left, right));
        var r = Clamp01(Math.Max(left, right));
        var t = Clamp01(Math.Min(top, bottom));
        var b = Clamp01(Math.Max(top, bottom));
        return new AnnotationRelativeRect(RoundRelative(l), RoundRelative(t), RoundRelative(r), RoundRelative(b));
    }

    public static AnnotationRelativeRect NormalizeRelativePoint(double x, double y)
    {
        var px = RoundRelative(Clamp01(x));
        var py = RoundRelative(Clamp01(y));
        return new AnnotationRelativeRect(px, py, px, py);
    }

    /// <summary>Pixel geometry for relative coordinates (round to nearest pixel, clamped inside the frame).</summary>
    public static AnnotationPixelRect ToPixels(
        AnnotationRelativeRect relative,
        ScreenshotAnnotationKind kind,
        int frameWidth,
        int frameHeight)
    {
        RequireFrame(frameWidth, frameHeight);
        if (kind == ScreenshotAnnotationKind.Point)
        {
            return ClampPointPixels(
                (int)Math.Round(Clamp01(relative.X) * frameWidth, MidpointRounding.AwayFromZero),
                (int)Math.Round(Clamp01(relative.Y) * frameHeight, MidpointRounding.AwayFromZero),
                frameWidth,
                frameHeight);
        }

        var normalized = NormalizeRelative(relative.Left, relative.Top, relative.Right, relative.Bottom);
        var left = (int)Math.Round(normalized.Left * frameWidth, MidpointRounding.AwayFromZero);
        var top = (int)Math.Round(normalized.Top * frameHeight, MidpointRounding.AwayFromZero);
        var right = (int)Math.Round(normalized.Right * frameWidth, MidpointRounding.AwayFromZero);
        var bottom = (int)Math.Round(normalized.Bottom * frameHeight, MidpointRounding.AwayFromZero);
        return ClampRegionPixels(left, top, right - left, bottom - top, frameWidth, frameHeight);
    }

    public static ScreenshotAnnotationItem CreateRegion(
        int index,
        string label,
        string note,
        AnnotationPixelRect pixels,
        int frameWidth,
        int frameHeight,
        string? ocrText = null)
    {
        var clamped = ClampRegionPixels(pixels.X, pixels.Y, pixels.Width, pixels.Height, frameWidth, frameHeight);
        return new ScreenshotAnnotationItem(
            index,
            ScreenshotAnnotationKind.Region,
            (label ?? string.Empty).Trim(),
            (note ?? string.Empty).Trim(),
            ToRelative(clamped, frameWidth, frameHeight),
            clamped,
            ocrText);
    }

    public static ScreenshotAnnotationItem CreatePoint(
        int index,
        string label,
        string note,
        int x,
        int y,
        int frameWidth,
        int frameHeight,
        string? ocrText = null)
    {
        var clamped = ClampPointPixels(x, y, frameWidth, frameHeight);
        return new ScreenshotAnnotationItem(
            index,
            ScreenshotAnnotationKind.Point,
            (label ?? string.Empty).Trim(),
            (note ?? string.Empty).Trim(),
            ToRelative(clamped, frameWidth, frameHeight),
            clamped,
            ocrText);
    }

    /// <summary>Width and height of the box around a point annotation at 1600 px frame width.</summary>
    public const int PointAreaWidth = 400;

    public const int PointAreaHeight = 120;

    /// <summary>
    /// Pixel area that 「截图」 and 「识别标注区域文字」 use for an annotation: a region is its own rectangle;
    /// a point gets a <see cref="PointAreaWidth"/>x<see cref="PointAreaHeight"/> box centred on it (scaled by
    /// frame width / 1600 for wider frames), shifted to stay inside the frame so it keeps its size near the edges.
    /// </summary>
    public static AnnotationPixelRect CaptureArea(ScreenshotAnnotationItem item, int frameWidth, int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireFrame(frameWidth, frameHeight);
        if (!item.IsPoint)
        {
            return ClampRegionPixels(item.Pixels.X, item.Pixels.Y, item.Pixels.Width, item.Pixels.Height, frameWidth, frameHeight);
        }

        var scale = Math.Max(1, frameWidth / 1600d);
        var width = Math.Min(frameWidth, (int)(PointAreaWidth * scale));
        var height = Math.Min(frameHeight, (int)(PointAreaHeight * scale));
        var point = ClampPointPixels(item.Pixels.X, item.Pixels.Y, frameWidth, frameHeight);
        var left = Math.Clamp(point.X - (int)(PointAreaWidth / 2 * scale), 0, frameWidth - width);
        var top = Math.Clamp(point.Y - (int)(PointAreaHeight / 2 * scale), 0, frameHeight - height);
        return new AnnotationPixelRect(left, top, width, height);
    }

    /// <summary>The same annotation at a new pixel position; relative coordinates follow, stale OCR text is dropped.</summary>
    public static ScreenshotAnnotationItem WithPixels(
        ScreenshotAnnotationItem item,
        AnnotationPixelRect pixels,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(item);
        var moved = item.IsPoint
            ? CreatePoint(item.Index, item.Label, item.Note, pixels.X, pixels.Y, frameWidth, frameHeight)
            : CreateRegion(item.Index, item.Label, item.Note, pixels, frameWidth, frameHeight);
        if (moved.Pixels == item.Pixels)
        {
            return item;
        }

        // Label and note are kept as typed (CreateRegion/CreatePoint would trim them).
        return item with { Relative = moved.Relative, Pixels = moved.Pixels, OcrText = null };
    }

    private static double Clamp01(double value)
        => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);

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

/// <summary>
/// OCR helpers for annotations. Region membership uses the same rule as the task code's
/// <c>RelativeRegion.Contains</c> (line center inside the region, edges inclusive); points use
/// <c>FindBoxAtPoint</c> semantics (smallest line whose box contains the point).
/// </summary>
public static class ScreenshotAnnotationOcr
{
    public static IReadOnlyList<OcrTextLine> LinesInRegion(
        IEnumerable<OcrTextLine> lines,
        AnnotationRelativeRect region,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return [];
        }

        return lines
            .Where(line =>
            {
                var centerX = (line.Region.X + (line.Region.Width / 2d)) / frameWidth;
                var centerY = (line.Region.Y + (line.Region.Height / 2d)) / frameHeight;
                return centerX >= region.Left
                       && centerX <= region.Right
                       && centerY >= region.Top
                       && centerY <= region.Bottom;
            })
            .OrderBy(line => line.Region.Y)
            .ThenBy(line => line.Region.X)
            .ToArray();
    }

    public static OcrTextLine? LineAtPoint(
        IEnumerable<OcrTextLine> lines,
        double relativeX,
        double relativeY,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return null;
        }

        var pixelX = relativeX * frameWidth;
        var pixelY = relativeY * frameHeight;
        OcrTextLine? best = null;
        foreach (var line in lines)
        {
            var region = line.Region;
            if (pixelX < region.X
                || pixelX > region.X + region.Width
                || pixelY < region.Y
                || pixelY > region.Y + region.Height)
            {
                continue;
            }

            if (best is null
                || (long)region.Width * region.Height < (long)best.Region.Width * best.Region.Height)
            {
                best = line;
            }
        }

        return best;
    }

    /// <summary>Joins the non-empty texts with a single space; null when nothing is left.</summary>
    public static string? JoinText(IEnumerable<OcrTextLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var texts = lines
            .Select(line => line.Text?.Trim() ?? string.Empty)
            .Where(text => text.Length > 0)
            .ToArray();
        return texts.Length == 0 ? null : string.Join(" ", texts);
    }

    /// <summary>OCR text of the lines that belong to the annotation (region: centers inside; point: box at point).</summary>
    public static string? TextFor(
        ScreenshotAnnotationItem item,
        IEnumerable<OcrTextLine> lines,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.IsPoint)
        {
            var line = LineAtPoint(lines, item.Relative.X, item.Relative.Y, frameWidth, frameHeight);
            return line is null ? null : JoinText([line]);
        }

        return JoinText(LinesInRegion(lines, item.Relative, frameWidth, frameHeight));
    }
}

/// <summary>
/// Where annotation files live. Diagnostics files of the GUI share <c>&lt;程序目录&gt;\diagnostics</c>
/// (「导出诊断」/「打开诊断目录」); annotations go to its <c>annotations</c> sub-folder.
/// </summary>
public static class ScreenshotAnnotationPaths
{
    public const string DiagnosticsDirectoryName = "diagnostics";
    public const string AnnotationsDirectoryName = "annotations";
    public const string DecisionSnapshotsDirectoryName = "decision-snapshots";
    public const string OriginalFileName = "original.png";
    public const string AnnotatedFileName = "annotated.png";
    public const string JsonFileName = "annotations.json";
    public const string SnapshotJsonFileName = "annotations.user.json";
    public const string SnapshotAnnotatedFileName = "annotated.user.png";
    public const string SnapshotMetadataFileName = "metadata.json";
    public const string TemplatesDirectoryName = "templates";
    public const string TemplateFileExtension = ".png";
    public const string DefaultTemplateLabel = "截图";
    private const int MaxLabelLength = 40;

    public static string DiagnosticsDirectory(string baseDirectory)
        => Path.Combine(baseDirectory, DiagnosticsDirectoryName);

    public static string DefaultAnnotationsRoot(string baseDirectory)
        => Path.Combine(DiagnosticsDirectory(baseDirectory), AnnotationsDirectoryName);

    /// <summary>Where 「截图」 saves cropped PNGs and where 「找图」 looks for 「最近截图」.</summary>
    public static string DefaultTemplatesRoot(string baseDirectory)
        => Path.Combine(DiagnosticsDirectory(baseDirectory), TemplatesDirectoryName);

    /// <summary>
    /// <c>&lt;标注名称&gt;-yyyyMMdd-HHmmss.png</c>; the name is sanitised like folder names (invalid characters,
    /// spaces and dots become <c>-</c>, at most 40 characters) and falls back to 「截图」 when empty.
    /// </summary>
    public static string CreateTemplateFileName(DateTime localTime, string? label)
    {
        var stamp = localTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var name = SanitizeFolderPart(label);
        return $"{(name.Length == 0 ? DefaultTemplateLabel : name)}-{stamp}{TemplateFileExtension}";
    }

    /// <summary>Returns <paramref name="directory"/>\<paramref name="fileName"/>, adding -2, -3… before the extension if it exists.</summary>
    public static string UniqueFilePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var suffix = 2;
        while (File.Exists(candidate) || Directory.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem}-{suffix++}{extension}");
        }

        return candidate;
    }

    /// <summary>Suggested place for decision snapshots (the snapshot service itself takes its directory from the caller).</summary>
    public static string DefaultDecisionSnapshotsRoot(string baseDirectory)
        => Path.Combine(DiagnosticsDirectory(baseDirectory), DecisionSnapshotsDirectoryName);

    /// <summary><c>yyyyMMdd-HHmmss</c> plus <c>-label</c> when the first annotation has a usable name.</summary>
    public static string CreateFolderName(DateTime localTime, string? firstLabel)
    {
        var stamp = localTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var label = SanitizeFolderPart(firstLabel);
        return label.Length == 0 ? stamp : $"{stamp}-{label}";
    }

    public static string SanitizeFolderPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            var replaced = invalid.Contains(character) || char.IsWhiteSpace(character) || character == '.'
                ? '-'
                : character;
            if (replaced == '-' && builder.Length > 0 && builder[^1] == '-')
            {
                continue;
            }

            builder.Append(replaced);
        }

        var text = builder.ToString().Trim('-');
        if (text.Length > MaxLabelLength)
        {
            text = text[..MaxLabelLength].TrimEnd('-');
        }

        return text;
    }

    /// <summary>Returns <paramref name="root"/>\<paramref name="folderName"/>, adding -2, -3… if it already exists.</summary>
    public static string UniqueDirectory(string root, string folderName)
    {
        var candidate = Path.Combine(root, folderName);
        var suffix = 2;
        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            candidate = Path.Combine(root, $"{folderName}-{suffix++}");
        }

        return candidate;
    }

    /// <summary>
    /// Decides where a save goes:
    /// decision snapshot → its own folder with <c>annotations.user.json</c>/<c>annotated.user.png</c> (original files untouched);
    /// already saved or reopened annotation folder → overwrite its three files;
    /// otherwise a new <c>&lt;root&gt;\yyyyMMdd-HHmmss[-第一个标注名]</c> folder.
    /// </summary>
    public static ScreenshotAnnotationSaveTarget ResolveSaveTarget(
        ScreenshotAnnotationSource source,
        string? existingDirectory,
        string annotationsRoot,
        DateTime localNow,
        string? firstLabel)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind == ScreenshotAnnotationSourceKinds.DecisionSnapshot)
        {
            var directory = existingDirectory ?? source.Path;
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new ArgumentException("决策快照来源缺少文件夹路径。", nameof(source));
            }

            return new ScreenshotAnnotationSaveTarget(
                directory,
                null,
                SnapshotAnnotatedFileName,
                SnapshotJsonFileName,
                IsNewDirectory: false);
        }

        if (!string.IsNullOrWhiteSpace(existingDirectory))
        {
            return new ScreenshotAnnotationSaveTarget(
                existingDirectory,
                OriginalFileName,
                AnnotatedFileName,
                JsonFileName,
                IsNewDirectory: false);
        }

        return new ScreenshotAnnotationSaveTarget(
            UniqueDirectory(annotationsRoot, CreateFolderName(localNow, firstLabel)),
            OriginalFileName,
            AnnotatedFileName,
            JsonFileName,
            IsNewDirectory: true);
    }

    /// <summary>What kind of folder the user picked in 「打开标注…」/「打开决策快照…」.</summary>
    public static ScreenshotAnnotationFolderKind DetectFolder(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return ScreenshotAnnotationFolderKind.Unknown;
        }

        if (!File.Exists(Path.Combine(directory, OriginalFileName)))
        {
            return ScreenshotAnnotationFolderKind.Unknown;
        }

        if (File.Exists(Path.Combine(directory, SnapshotMetadataFileName)))
        {
            return ScreenshotAnnotationFolderKind.DecisionSnapshot;
        }

        return File.Exists(Path.Combine(directory, JsonFileName))
            ? ScreenshotAnnotationFolderKind.Annotation
            : ScreenshotAnnotationFolderKind.Unknown;
    }
}

public enum ScreenshotAnnotationFolderKind
{
    Unknown,
    Annotation,
    DecisionSnapshot
}

/// <param name="OriginalFileName">Null when the original image must not be written (decision snapshots keep their own original.png).</param>
public sealed record ScreenshotAnnotationSaveTarget(
    string Directory,
    string? OriginalFileName,
    string AnnotatedFileName,
    string JsonFileName,
    bool IsNewDirectory)
{
    public ScreenshotAnnotationImages Images
        => new(OriginalFileName ?? ScreenshotAnnotationPaths.OriginalFileName, AnnotatedFileName);
}
