using System.Globalization;
using System.Text;

namespace Automation.Core.DeveloperTools;

/// <summary>Plain-text renderings of an annotation document (list rows and the 「复制给 AI」 clipboard text).</summary>
public static class ScreenshotAnnotationText
{
    public static string KindLabel(ScreenshotAnnotationKind kind)
        => kind == ScreenshotAnnotationKind.Point ? "点" : "区域";

    /// <summary><c>(0.1234, 0.5678)-(0.2345, 0.6789)</c> for regions, <c>(0.9450, 0.9180)</c> for points.</summary>
    public static string FormatRelative(ScreenshotAnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.IsPoint
            ? $"({F4(item.Relative.X)}, {F4(item.Relative.Y)})"
            : $"({F4(item.Relative.Left)}, {F4(item.Relative.Top)})-({F4(item.Relative.Right)}, {F4(item.Relative.Bottom)})";
    }

    /// <summary><c>x=237 y=613 w=213 h=120</c> for regions, <c>(1814, 991)</c> for points.</summary>
    public static string FormatPixels(ScreenshotAnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.IsPoint
            ? string.Create(CultureInfo.InvariantCulture, $"({item.Pixels.X}, {item.Pixels.Y})")
            : string.Create(CultureInfo.InvariantCulture, $"x={item.Pixels.X} y={item.Pixels.Y} w={item.Pixels.Width} h={item.Pixels.Height}");
    }

    public static string SourceLabel(ScreenshotAnnotationSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Kind switch
        {
            ScreenshotAnnotationSourceKinds.Capture => "当前截图",
            ScreenshotAnnotationSourceKinds.File => $"图片 {source.Path}",
            ScreenshotAnnotationSourceKinds.DecisionSnapshot => JoinNonEmpty(
                " · ",
                "决策快照",
                source.ReasonId,
                source.PageLabel),
            ScreenshotAnnotationSourceKinds.Annotation => $"标注 {source.Path}",
            _ => source.Kind
        };
    }

    /// <summary>
    /// One line per annotation: <c>编号. 名称 区域 (l, t)-(r, b) 像素 x= y= w= h= 说明：… 识别文字：…</c>
    /// (points: <c>点 (x, y) 像素 (px, py)</c>).
    /// </summary>
    public static string FormatLine(ScreenshotAnnotationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var builder = new StringBuilder();
        builder.Append(item.Index.ToString(CultureInfo.InvariantCulture))
            .Append(". ")
            .Append(string.IsNullOrWhiteSpace(item.Label) ? "（未命名）" : item.Label)
            .Append(' ')
            .Append(KindLabel(item.Kind))
            .Append(' ')
            .Append(FormatRelative(item))
            .Append(" 像素 ")
            .Append(FormatPixels(item));
        if (!string.IsNullOrWhiteSpace(item.Note))
        {
            builder.Append(" 说明：").Append(SingleLine(item.Note));
        }

        if (!string.IsNullOrWhiteSpace(item.OcrText))
        {
            builder.Append(" 识别文字：").Append(SingleLine(item.OcrText));
        }

        return builder.ToString();
    }

    public static string BuildClipboardText(ScreenshotAnnotationDocument document, string directory)
    {
        ArgumentNullException.ThrowIfNull(document);
        var isSnapshot = document.Source.Kind == ScreenshotAnnotationSourceKinds.DecisionSnapshot;
        var images = document.Images
                     ?? new ScreenshotAnnotationImages(
                         ScreenshotAnnotationPaths.OriginalFileName,
                         isSnapshot ? ScreenshotAnnotationPaths.SnapshotAnnotatedFileName : ScreenshotAnnotationPaths.AnnotatedFileName);
        var jsonFileName = isSnapshot
            ? ScreenshotAnnotationPaths.SnapshotJsonFileName
            : ScreenshotAnnotationPaths.JsonFileName;
        var builder = new StringBuilder();
        builder.Append("截图标注文件夹：").AppendLine(directory);
        builder.Append("文件：")
            .Append(images.Original).Append("（原图）、")
            .Append(images.Annotated).Append("（标注图）、")
            .Append(jsonFileName).AppendLine("（坐标）");
        builder.Append("图片尺寸：")
            .Append(document.FrameWidth.ToString(CultureInfo.InvariantCulture))
            .Append('x')
            .Append(document.FrameHeight.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" 像素");
        builder.Append("来源：").AppendLine(SourceLabel(document.Source));
        builder.AppendLine("坐标：相对坐标 0–1，左上角为原点（与 RelativeRegion / FindBoxAtPoint 相同）；像素坐标基于原图。");
        builder.Append("整体说明：")
            .AppendLine(string.IsNullOrWhiteSpace(document.Note) ? "（无）" : document.Note.Trim());
        if (document.Annotations.Count == 0)
        {
            builder.AppendLine("标注：（无）");
        }
        else
        {
            builder.Append("标注（").Append(document.Annotations.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" 条）：");
            foreach (var item in document.Annotations)
            {
                builder.AppendLine(FormatLine(item));
            }
        }

        return builder.ToString().TrimEnd('\r', '\n') + Environment.NewLine;
    }

    private static string F4(double value)
        => value.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string SingleLine(string value)
        => string.Join(" / ", value
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string JoinNonEmpty(string separator, params string?[] parts)
        => string.Join(separator, parts.Where(part => !string.IsNullOrWhiteSpace(part)));
}
