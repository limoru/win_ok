using System.Globalization;
using System.Text.Json;
using Automation.Core.Vision;

namespace Automation.Core.DeveloperTools;

/// <summary>What the annotation tool needs from a decision snapshot's metadata.json.</summary>
public sealed record DecisionSnapshotView(
    int SchemaVersion,
    string SessionId,
    string ReasonId,
    string PageLabel,
    string Why,
    string Status,
    int FrameWidth,
    int FrameHeight,
    string OriginalFileName,
    IReadOnlyList<DecisionSnapshotRegionMetadata> Regions,
    IReadOnlyList<OcrTextLine> OcrLines,
    IReadOnlyList<DecisionCandidateAction> CandidateActions)
{
    /// <summary>Snapshot regions converted to the annotation geometry (read-only overlay).</summary>
    public AnnotationRelativeRect RelativeOf(DecisionSnapshotRegionMetadata region)
        => ScreenshotAnnotationGeometry.NormalizeRelative(region.Left, region.Top, region.Right, region.Bottom);
}

/// <summary>
/// Lenient reader for metadata.json written by <see cref="DecisionSnapshotJson"/>. Property names are
/// matched case-insensitively; regions are read from <c>regions</c> (or <c>suggestedRegions</c>);
/// a region without pixels gets them from its relative edges and vice versa.
/// </summary>
public static class DecisionSnapshotReader
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static DecisionSnapshotView Parse(string json, int fallbackWidth = 0, int fallbackHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json, DocumentOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("metadata.json 不是 JSON 对象。");
        }

        var frameWidth = GetInt(root, "frameWidth") ?? GetInt(Get(root, "frame"), "width") ?? fallbackWidth;
        var frameHeight = GetInt(root, "frameHeight") ?? GetInt(Get(root, "frame"), "height") ?? fallbackHeight;
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            frameWidth = fallbackWidth;
            frameHeight = fallbackHeight;
        }

        var regionsElement = Get(root, "regions") ?? Get(root, "suggestedRegions");
        var regions = new List<DecisionSnapshotRegionMetadata>();
        if (regionsElement is { ValueKind: JsonValueKind.Array } regionArray)
        {
            foreach (var element in regionArray.EnumerateArray())
            {
                if (TryReadRegion(element, frameWidth, frameHeight, out var region))
                {
                    regions.Add(region);
                }
            }
        }

        var lines = new List<OcrTextLine>();
        if (Get(Get(root, "ocr"), "lines") is { ValueKind: JsonValueKind.Array } lineArray)
        {
            foreach (var element in lineArray.EnumerateArray())
            {
                var rect = Get(element, "region") ?? Get(element, "pixels");
                if (rect is null
                    || GetInt(rect, "x") is not int x
                    || GetInt(rect, "y") is not int y
                    || GetInt(rect, "width") is not int width
                    || GetInt(rect, "height") is not int height)
                {
                    continue;
                }

                lines.Add(new OcrTextLine(
                    GetString(element, "text") ?? string.Empty,
                    GetDouble(element, "score") ?? 0,
                    new OcrTextRegion(x, y, Math.Max(0, width), Math.Max(0, height))));
            }
        }

        var actions = new List<DecisionCandidateAction>();
        if (Get(root, "candidateActions") is { ValueKind: JsonValueKind.Array } actionArray)
        {
            foreach (var element in actionArray.EnumerateArray())
            {
                actions.Add(new DecisionCandidateAction(
                    GetString(element, "label") ?? string.Empty,
                    GetDouble(element, "x"),
                    GetDouble(element, "y"),
                    GetString(element, "source") ?? string.Empty));
            }
        }

        return new DecisionSnapshotView(
            GetInt(root, "schemaVersion") ?? 1,
            GetString(root, "sessionId") ?? string.Empty,
            GetString(root, "reasonId") ?? string.Empty,
            GetString(root, "pageLabel") ?? string.Empty,
            GetString(root, "why") ?? string.Empty,
            GetString(root, "status") ?? string.Empty,
            Math.Max(0, frameWidth),
            Math.Max(0, frameHeight),
            GetString(root, "originalFileName") ?? ScreenshotAnnotationPaths.OriginalFileName,
            regions,
            lines,
            actions);
    }

    public static bool TryLoad(
        string directory,
        int fallbackWidth,
        int fallbackHeight,
        out DecisionSnapshotView? view,
        out string error)
    {
        view = null;
        error = string.Empty;
        var path = Path.Combine(directory, ScreenshotAnnotationPaths.SnapshotMetadataFileName);
        try
        {
            view = Parse(File.ReadAllText(path, System.Text.Encoding.UTF8), fallbackWidth, fallbackHeight);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"无法读取 metadata.json：{exception.Message}";
            return false;
        }
    }

    private static bool TryReadRegion(
        JsonElement element,
        int frameWidth,
        int frameHeight,
        out DecisionSnapshotRegionMetadata region)
    {
        region = null!;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var hasFrame = frameWidth > 0 && frameHeight > 0;
        var left = GetDouble(element, "left");
        var top = GetDouble(element, "top");
        var right = GetDouble(element, "right");
        var bottom = GetDouble(element, "bottom");
        var pixelsElement = Get(element, "pixels");
        var px = GetInt(pixelsElement, "x");
        var py = GetInt(pixelsElement, "y");
        var pw = GetInt(pixelsElement, "width");
        var ph = GetInt(pixelsElement, "height");
        var hasRelative = left is not null && top is not null && right is not null && bottom is not null;
        var hasPixels = px is not null && py is not null && pw is not null && ph is not null;

        AnnotationRelativeRect relative;
        AnnotationPixelRect pixels;
        if (hasRelative)
        {
            relative = ScreenshotAnnotationGeometry.NormalizeRelative(left!.Value, top!.Value, right!.Value, bottom!.Value);
            pixels = hasPixels
                ? new AnnotationPixelRect(px!.Value, py!.Value, pw!.Value, ph!.Value)
                : hasFrame
                    ? ScreenshotAnnotationGeometry.ToPixels(relative, ScreenshotAnnotationKind.Region, frameWidth, frameHeight)
                    : default;
        }
        else if (hasPixels && hasFrame)
        {
            pixels = ScreenshotAnnotationGeometry.ClampRegionPixels(px!.Value, py!.Value, pw!.Value, ph!.Value, frameWidth, frameHeight);
            relative = ScreenshotAnnotationGeometry.ToRelative(pixels, frameWidth, frameHeight);
        }
        else
        {
            return false;
        }

        var id = GetString(element, "id") ?? string.Empty;
        var label = GetString(element, "label");
        region = new DecisionSnapshotRegionMetadata(
            id,
            string.IsNullOrWhiteSpace(label) ? id : label,
            GetString(element, "why") ?? string.Empty,
            relative.Left,
            relative.Top,
            relative.Right,
            relative.Bottom,
            new DecisionSnapshotPixelRect(pixels.X, pixels.Y, pixels.Width, pixels.Height));
        return true;
    }

    private static JsonElement? Get(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value)
        {
            return null;
        }

        foreach (var property in value.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.Null ? null : property.Value;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement? element, string name)
        => Get(element, name) is { } value
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;

    private static double? GetDouble(JsonElement? element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
               && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static int? GetInt(JsonElement? element, string name)
        => GetDouble(element, name) is double value && !double.IsNaN(value) && !double.IsInfinity(value)
            ? (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue)
            : null;
}
