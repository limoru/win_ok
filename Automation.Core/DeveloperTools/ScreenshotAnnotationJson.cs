using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automation.Core.DeveloperTools;

/// <summary>
/// Reads and writes annotations.json / annotations.user.json (UTF-8, indented, Chinese not escaped).
/// Reading is lenient: missing fields get defaults, the kind is inferred from the coordinates,
/// missing relative or pixel coordinates are derived from the other one, and annotations are
/// renumbered 1..n in file order.
/// </summary>
public static class ScreenshotAnnotationJson
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string Serialize(ScreenshotAnnotationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var dto = new DocumentDto
        {
            SchemaVersion = document.SchemaVersion,
            CreatedAt = document.CreatedAt,
            UpdatedAt = document.UpdatedAt,
            Source = new SourceDto
            {
                Kind = document.Source.Kind,
                Path = document.Source.Path,
                ReasonId = document.Source.ReasonId,
                PageLabel = document.Source.PageLabel
            },
            Frame = new FrameDto { Width = document.FrameWidth, Height = document.FrameHeight },
            Images = document.Images is null
                ? null
                : new ImagesDto { Original = document.Images.Original, Annotated = document.Images.Annotated },
            Note = document.Note ?? string.Empty,
            Annotations = document.Annotations.Select(item => (ItemDto?)ToDto(item)).ToList()
        };
        return JsonSerializer.Serialize(dto, WriteOptions);
    }

    public static ScreenshotAnnotationDocument Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var dto = JsonSerializer.Deserialize<DocumentDto>(json, ReadOptions)
                  ?? throw new JsonException("标注文件为空。");
        var frameWidth = ToInt(dto.Frame?.Width);
        var frameHeight = ToInt(dto.Frame?.Height);
        var items = new List<ScreenshotAnnotationItem>();
        foreach (var itemDto in dto.Annotations ?? [])
        {
            if (itemDto is not null && TryFromDto(itemDto, frameWidth, frameHeight, out var item))
            {
                items.Add(item);
            }
        }

        var source = dto.Source;
        return new ScreenshotAnnotationDocument(
            dto.SchemaVersion ?? ScreenshotAnnotationDocument.CurrentSchemaVersion,
            dto.CreatedAt ?? default,
            dto.UpdatedAt,
            new ScreenshotAnnotationSource(
                string.IsNullOrWhiteSpace(source?.Kind) ? ScreenshotAnnotationSourceKinds.Annotation : source.Kind.Trim(),
                NullIfBlank(source?.Path),
                NullIfBlank(source?.ReasonId),
                NullIfBlank(source?.PageLabel)),
            Math.Max(0, frameWidth),
            Math.Max(0, frameHeight),
            dto.Images is null
                ? null
                : new ScreenshotAnnotationImages(
                    string.IsNullOrWhiteSpace(dto.Images.Original) ? ScreenshotAnnotationPaths.OriginalFileName : dto.Images.Original,
                    string.IsNullOrWhiteSpace(dto.Images.Annotated) ? ScreenshotAnnotationPaths.AnnotatedFileName : dto.Images.Annotated),
            dto.Note ?? string.Empty,
            ScreenshotAnnotationDocument.Renumber(items));
    }

    public static bool TryLoad(string path, out ScreenshotAnnotationDocument? document, out string error)
    {
        document = null;
        error = string.Empty;
        try
        {
            document = Deserialize(File.ReadAllText(path, System.Text.Encoding.UTF8));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            error = $"无法读取标注文件 {Path.GetFileName(path)}：{exception.Message}";
            return false;
        }
    }

    public static void Save(string path, ScreenshotAnnotationDocument document)
        => File.WriteAllText(path, Serialize(document), Utf8NoBom);

    private static ItemDto ToDto(ScreenshotAnnotationItem item)
    {
        if (item.IsPoint)
        {
            return new ItemDto
            {
                Index = item.Index,
                Kind = "point",
                Label = item.Label,
                Note = item.Note,
                Relative = new RelativeDto { X = item.Relative.X, Y = item.Relative.Y },
                Pixels = new PixelsDto { X = item.Pixels.X, Y = item.Pixels.Y },
                OcrText = string.IsNullOrWhiteSpace(item.OcrText) ? null : item.OcrText
            };
        }

        return new ItemDto
        {
            Index = item.Index,
            Kind = "region",
            Label = item.Label,
            Note = item.Note,
            Relative = new RelativeDto
            {
                Left = item.Relative.Left,
                Top = item.Relative.Top,
                Right = item.Relative.Right,
                Bottom = item.Relative.Bottom
            },
            Pixels = new PixelsDto
            {
                X = item.Pixels.X,
                Y = item.Pixels.Y,
                Width = item.Pixels.Width,
                Height = item.Pixels.Height
            },
            OcrText = string.IsNullOrWhiteSpace(item.OcrText) ? null : item.OcrText
        };
    }

    private static bool TryFromDto(
        ItemDto dto,
        int frameWidth,
        int frameHeight,
        out ScreenshotAnnotationItem item)
    {
        item = null!;
        var relative = dto.Relative;
        var pixels = dto.Pixels;
        var hasFrame = frameWidth > 0 && frameHeight > 0;
        var hasRelativeRect = relative is { Left: not null, Top: not null, Right: not null, Bottom: not null };
        var hasRelativePoint = relative is { X: not null, Y: not null };
        var hasPixelRect = pixels is { X: not null, Y: not null, Width: not null, Height: not null };
        var hasPixelPoint = pixels is { X: not null, Y: not null };

        var kind = ParseKind(dto.Kind)
                   ?? (hasRelativeRect || hasPixelRect
                       ? ScreenshotAnnotationKind.Region
                       : hasRelativePoint || hasPixelPoint ? ScreenshotAnnotationKind.Point : (ScreenshotAnnotationKind?)null);
        if (kind is null)
        {
            return false;
        }

        AnnotationRelativeRect? relativeRect = null;
        AnnotationPixelRect? pixelRect = null;
        if (kind == ScreenshotAnnotationKind.Point)
        {
            if (hasRelativePoint)
            {
                relativeRect = ScreenshotAnnotationGeometry.NormalizeRelativePoint(relative!.X!.Value, relative.Y!.Value);
            }
            else if (relative is { Left: not null, Top: not null })
            {
                relativeRect = ScreenshotAnnotationGeometry.NormalizeRelativePoint(relative.Left.Value, relative.Top.Value);
            }

            if (hasPixelPoint)
            {
                var x = ToInt(pixels!.X);
                var y = ToInt(pixels.Y);
                pixelRect = hasFrame
                    ? ScreenshotAnnotationGeometry.ClampPointPixels(x, y, frameWidth, frameHeight)
                    : new AnnotationPixelRect(Math.Max(0, x), Math.Max(0, y), 0, 0);
            }
        }
        else
        {
            if (hasRelativeRect)
            {
                relativeRect = ScreenshotAnnotationGeometry.NormalizeRelative(
                    relative!.Left!.Value,
                    relative.Top!.Value,
                    relative.Right!.Value,
                    relative.Bottom!.Value);
            }

            if (hasPixelRect)
            {
                var x = ToInt(pixels!.X);
                var y = ToInt(pixels.Y);
                var width = ToInt(pixels.Width);
                var height = ToInt(pixels.Height);
                pixelRect = hasFrame
                    ? ScreenshotAnnotationGeometry.ClampRegionPixels(x, y, width, height, frameWidth, frameHeight)
                    : new AnnotationPixelRect(Math.Max(0, x), Math.Max(0, y), Math.Max(1, Math.Abs(width)), Math.Max(1, Math.Abs(height)));
            }
        }

        if (relativeRect is null && pixelRect is null)
        {
            return false;
        }

        if (relativeRect is null)
        {
            if (!hasFrame)
            {
                // Pixels without a frame size cannot be converted; keep the annotation out rather than guess.
                return false;
            }

            relativeRect = ScreenshotAnnotationGeometry.ToRelative(pixelRect!.Value, frameWidth, frameHeight);
        }

        if (pixelRect is null)
        {
            pixelRect = hasFrame
                ? ScreenshotAnnotationGeometry.ToPixels(relativeRect.Value, kind.Value, frameWidth, frameHeight)
                : default;
        }

        item = new ScreenshotAnnotationItem(
            ToInt(dto.Index),
            kind.Value,
            dto.Label?.Trim() ?? string.Empty,
            dto.Note?.Trim() ?? string.Empty,
            relativeRect.Value,
            pixelRect.Value,
            NullIfBlank(dto.OcrText));
        return true;
    }

    private static ScreenshotAnnotationKind? ParseKind(string? kind)
        => kind?.Trim().ToLowerInvariant() switch
        {
            "region" or "rect" or "rectangle" or "box" => ScreenshotAnnotationKind.Region,
            "point" or "dot" => ScreenshotAnnotationKind.Point,
            _ => null
        };

    private static int ToInt(double? value)
    {
        if (value is not double number || double.IsNaN(number) || double.IsInfinity(number))
        {
            return 0;
        }

        return (int)Math.Clamp(Math.Round(number, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed class DocumentDto
    {
        public int? SchemaVersion { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
        public SourceDto? Source { get; set; }
        public FrameDto? Frame { get; set; }
        public ImagesDto? Images { get; set; }
        public string? Note { get; set; }
        public List<ItemDto?>? Annotations { get; set; }
    }

    private sealed class SourceDto
    {
        public string? Kind { get; set; }
        public string? Path { get; set; }
        public string? ReasonId { get; set; }
        public string? PageLabel { get; set; }
    }

    private sealed class FrameDto
    {
        public double? Width { get; set; }
        public double? Height { get; set; }
    }

    private sealed class ImagesDto
    {
        public string? Original { get; set; }
        public string? Annotated { get; set; }
    }

    private sealed class ItemDto
    {
        public double? Index { get; set; }
        public string? Kind { get; set; }
        public string? Label { get; set; }
        public string? Note { get; set; }
        public RelativeDto? Relative { get; set; }
        public PixelsDto? Pixels { get; set; }
        public string? OcrText { get; set; }
    }

    private sealed class RelativeDto
    {
        public double? Left { get; set; }
        public double? Top { get; set; }
        public double? Right { get; set; }
        public double? Bottom { get; set; }
        public double? X { get; set; }
        public double? Y { get; set; }
    }

    private sealed class PixelsDto
    {
        public double? X { get; set; }
        public double? Y { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
    }
}
