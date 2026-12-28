using System.Text.Json;
using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Automation.Core.Vision;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ScreenshotAnnotationTests
{
    // ---- geometry -------------------------------------------------------------------------

    [Fact]
    public void RegionFromPixelsHasRelativeCoordinatesRoundedToFourDecimals()
    {
        var item = ScreenshotAnnotationGeometry.CreateRegion(
            1,
            "  商店删卡按钮 ",
            " 应点这里 ",
            new AnnotationPixelRect(192, 216, 384, 216),
            1920,
            1080);

        Assert.Equal(ScreenshotAnnotationKind.Region, item.Kind);
        Assert.Equal("商店删卡按钮", item.Label);
        Assert.Equal("应点这里", item.Note);
        Assert.Equal(new AnnotationRelativeRect(0.1, 0.2, 0.3, 0.4), item.Relative);
        Assert.Equal(new AnnotationPixelRect(192, 216, 384, 216), item.Pixels);

        var odd = ScreenshotAnnotationGeometry.CreateRegion(2, "a", "", new AnnotationPixelRect(1, 1, 640, 299), 1920, 1080);
        Assert.Equal(new AnnotationRelativeRect(0.0005, 0.0009, 0.3339, 0.2778), odd.Relative);
    }

    [Fact]
    public void RegionPixelsAreNormalizedAndClampedInsideTheFrame()
    {
        Assert.Equal(
            new AnnotationPixelRect(0, 1070, 40, 10),
            ScreenshotAnnotationGeometry.ClampRegionPixels(-10, 1070, 50, 30, 1920, 1080));
        Assert.Equal(
            new AnnotationPixelRect(50, 80, 50, 20),
            ScreenshotAnnotationGeometry.ClampRegionPixels(100, 100, -50, -20, 1920, 1080));
        Assert.Equal(
            new AnnotationPixelRect(1919, 1079, 1, 1),
            ScreenshotAnnotationGeometry.ClampRegionPixels(5000, 5000, 10, 10, 1920, 1080));
        Assert.Equal(
            new AnnotationPixelRect(10, 10, 1, 1),
            ScreenshotAnnotationGeometry.ClampRegionPixels(10, 10, 0, 0, 1920, 1080));

        var full = ScreenshotAnnotationGeometry.CreateRegion(1, "全屏", "", new AnnotationPixelRect(-5, -5, 5000, 5000), 1920, 1080);
        Assert.Equal(new AnnotationPixelRect(0, 0, 1920, 1080), full.Pixels);
        Assert.Equal(new AnnotationRelativeRect(0, 0, 1, 1), full.Relative);
    }

    [Fact]
    public void PointIsClampedToTheLastPixelAndUsesPixelOverFrameSize()
    {
        var point = ScreenshotAnnotationGeometry.CreatePoint(1, "确认", "", -5, 2000, 1920, 1080);

        Assert.Equal(ScreenshotAnnotationKind.Point, point.Kind);
        Assert.Equal(new AnnotationPixelRect(0, 1079, 0, 0), point.Pixels);
        Assert.Equal(0, point.Relative.X);
        Assert.Equal(0.9991, point.Relative.Y);
        Assert.Equal(point.Relative.Left, point.Relative.Right);
        Assert.Equal(point.Relative.Top, point.Relative.Bottom);

        var button = ScreenshotAnnotationGeometry.CreatePoint(2, "按钮", "", 1814, 991, 1920, 1080);
        Assert.Equal(0.9448, button.Relative.X);
        Assert.Equal(0.9176, button.Relative.Y);
    }

    [Fact]
    public void RelativeToPixelsRoundTripsForCommonFrameSizes()
    {
        (int Width, int Height)[] frames = [(1280, 720), (1600, 900), (1920, 1080), (2560, 1440), (3840, 2160), (1366, 768)];
        foreach (var (width, height) in frames)
        {
            for (var step = 0; step < 40; step++)
            {
                var x = (step * 97) % (width - 1);
                var y = (step * 53) % (height - 1);
                var pixels = ScreenshotAnnotationGeometry.ClampRegionPixels(x, y, 1 + (step * 31 % 400), 1 + (step * 17 % 300), width, height);
                var item = ScreenshotAnnotationGeometry.CreateRegion(1, "r", "", pixels, width, height);
                Assert.Equal(pixels, ScreenshotAnnotationGeometry.ToPixels(item.Relative, ScreenshotAnnotationKind.Region, width, height));

                var point = ScreenshotAnnotationGeometry.CreatePoint(1, "p", "", x, y, width, height);
                Assert.Equal(point.Pixels, ScreenshotAnnotationGeometry.ToPixels(point.Relative, ScreenshotAnnotationKind.Point, width, height));
            }
        }
    }

    [Fact]
    public void NormalizeRelativeOrdersEdgesAndClampsToUnitRange()
    {
        Assert.Equal(
            new AnnotationRelativeRect(0.2, 0, 0.8, 1),
            ScreenshotAnnotationGeometry.NormalizeRelative(0.8, 1.2, 0.2, -0.1));
        Assert.Equal(
            new AnnotationRelativeRect(0.1235, 0.5, 0.1235, 0.5),
            ScreenshotAnnotationGeometry.NormalizeRelativePoint(0.12346, 0.5));
        Assert.Equal(
            new AnnotationPixelRect(1919, 0, 0, 0),
            ScreenshotAnnotationGeometry.ToPixels(new AnnotationRelativeRect(1.5, -1, 1.5, -1), ScreenshotAnnotationKind.Point, 1920, 1080));
    }

    [Fact]
    public void GeometryRejectsMissingFrameSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ScreenshotAnnotationGeometry.CreateRegion(1, "a", "", new AnnotationPixelRect(0, 0, 1, 1), 0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ScreenshotAnnotationGeometry.CreatePoint(1, "a", "", 0, 0, 100, 0));
    }

    // ---- JSON -----------------------------------------------------------------------------

    [Fact]
    public void JsonRoundTripKeepsEveryField()
    {
        var document = CreateSampleDocument();

        var json = ScreenshotAnnotationJson.Serialize(document);
        var back = ScreenshotAnnotationJson.Deserialize(json);

        Assert.Equal(document.SchemaVersion, back.SchemaVersion);
        Assert.Equal(document.CreatedAt, back.CreatedAt);
        Assert.Equal(document.UpdatedAt, back.UpdatedAt);
        Assert.Equal(document.Source, back.Source);
        Assert.Equal(document.FrameWidth, back.FrameWidth);
        Assert.Equal(document.FrameHeight, back.FrameHeight);
        Assert.Equal(document.Images, back.Images);
        Assert.Equal(document.Note, back.Note);
        Assert.Equal(document.Annotations, back.Annotations);
    }

    [Fact]
    public void JsonUsesDocumentedFieldNamesAndKeepsChineseReadable()
    {
        var json = ScreenshotAnnotationJson.Serialize(CreateSampleDocument());

        Assert.Contains("\"label\": \"商店删卡按钮\"", json, StringComparison.Ordinal);
        Assert.Contains("\"note\": \"这一页应判断为商店\"", json, StringComparison.Ordinal);
        Assert.Contains("\n  ", json, StringComparison.Ordinal);

        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("decision-snapshot", root.GetProperty("source").GetProperty("kind").GetString());
        Assert.Equal("shop", root.GetProperty("source").GetProperty("reasonId").GetString());
        Assert.Equal(1920, root.GetProperty("frame").GetProperty("width").GetInt32());
        Assert.Equal(1080, root.GetProperty("frame").GetProperty("height").GetInt32());
        Assert.Equal("annotated.user.png", root.GetProperty("images").GetProperty("annotated").GetString());

        var annotations = root.GetProperty("annotations");
        var region = annotations[0];
        Assert.Equal(1, region.GetProperty("index").GetInt32());
        Assert.Equal("region", region.GetProperty("kind").GetString());
        Assert.Equal(0.1, region.GetProperty("relative").GetProperty("left").GetDouble());
        Assert.Equal(0.4, region.GetProperty("relative").GetProperty("bottom").GetDouble());
        Assert.Equal(384, region.GetProperty("pixels").GetProperty("width").GetInt32());
        Assert.Equal("删除", region.GetProperty("ocrText").GetString());

        var point = annotations[1];
        Assert.Equal("point", point.GetProperty("kind").GetString());
        Assert.Equal(0.9448, point.GetProperty("relative").GetProperty("x").GetDouble());
        Assert.False(point.GetProperty("relative").TryGetProperty("left", out _));
        Assert.False(point.GetProperty("pixels").TryGetProperty("width", out _));
        Assert.False(point.TryGetProperty("ocrText", out _));
    }

    [Fact]
    public void CaptureSourceOmitsEmptyOptionalFields()
    {
        var document = CreateSampleDocument() with
        {
            Source = new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture),
            UpdatedAt = null
        };

        using var parsed = JsonDocument.Parse(ScreenshotAnnotationJson.Serialize(document));
        var source = parsed.RootElement.GetProperty("source");
        Assert.Equal("capture", source.GetProperty("kind").GetString());
        Assert.False(source.TryGetProperty("path", out _));
        Assert.False(source.TryGetProperty("reasonId", out _));
        Assert.False(parsed.RootElement.TryGetProperty("updatedAt", out _));
    }

    [Fact]
    public void LenientReadAcceptsOldFilesWithMissingFields()
    {
        const string json = """
            {
              "frame": { "width": 1600, "height": 900 },
              "annotations": [
                { "label": "标题区", "relative": { "left": 0.5, "top": 0.25, "right": 0.25, "bottom": 0.5 } },
                { "kind": "point", "label": "确认", "pixels": { "x": 800, "y": 450 } },
                { "relative": { "x": 0.945, "y": 0.918 }, "note": "旧格式的点" },
                { "label": "没有坐标" },
                null
              ],
              "unknownField": [1, 2, 3]
            }
            """;

        var document = ScreenshotAnnotationJson.Deserialize(json);

        Assert.Equal(ScreenshotAnnotationDocument.CurrentSchemaVersion, document.SchemaVersion);
        Assert.Equal(default, document.CreatedAt);
        Assert.Equal(ScreenshotAnnotationSourceKinds.Annotation, document.Source.Kind);
        Assert.Null(document.Images);
        Assert.Equal(string.Empty, document.Note);
        Assert.Equal(3, document.Annotations.Count);
        Assert.Equal([1, 2, 3], document.Annotations.Select(item => item.Index));

        var region = document.Annotations[0];
        Assert.Equal(ScreenshotAnnotationKind.Region, region.Kind);
        Assert.Equal(new AnnotationRelativeRect(0.25, 0.25, 0.5, 0.5), region.Relative);
        Assert.Equal(new AnnotationPixelRect(400, 225, 400, 225), region.Pixels);
        Assert.Equal(string.Empty, region.Note);
        Assert.Null(region.OcrText);

        var pixelPoint = document.Annotations[1];
        Assert.Equal(ScreenshotAnnotationKind.Point, pixelPoint.Kind);
        Assert.Equal(new AnnotationRelativeRect(0.5, 0.5, 0.5, 0.5), pixelPoint.Relative);

        var relativePoint = document.Annotations[2];
        Assert.Equal(ScreenshotAnnotationKind.Point, relativePoint.Kind);
        Assert.Equal(string.Empty, relativePoint.Label);
        Assert.Equal(new AnnotationPixelRect(1512, 826, 0, 0), relativePoint.Pixels);
    }

    [Fact]
    public void LenientReadAcceptsStringNumbersCaseAndCommentsAndClampsPixels()
    {
        const string json = """
            {
              // hand-edited
              "SchemaVersion": "1",
              "Frame": { "Width": "1600", "Height": 900.0 },
              "Source": { "Kind": "file", "Path": "C:\\shots\\a.png" },
              "Annotations": [
                { "Index": 7, "Kind": "Region", "Label": "超出边界", "Pixels": { "X": -20, "Y": 850, "Width": 100.4, "Height": "80" } },
              ],
            }
            """;

        var document = ScreenshotAnnotationJson.Deserialize(json);

        Assert.Equal(1600, document.FrameWidth);
        Assert.Equal(900, document.FrameHeight);
        Assert.Equal(new ScreenshotAnnotationSource("file", @"C:\shots\a.png"), document.Source);
        var item = Assert.Single(document.Annotations);
        Assert.Equal(1, item.Index);
        Assert.Equal(new AnnotationPixelRect(0, 850, 80, 50), item.Pixels);
        Assert.Equal(new AnnotationRelativeRect(0, 0.9444, 0.05, 1), item.Relative);
    }

    [Fact]
    public void FileWithoutFrameKeepsRelativeItemsAndFitToComputesPixels()
    {
        const string json = """
            {
              "annotations": [
                { "kind": "region", "relative": { "left": 0.1, "top": 0.2, "right": 0.3, "bottom": 0.4 } },
                { "kind": "region", "pixels": { "x": 1, "y": 2, "width": 3, "height": 4 } }
              ]
            }
            """;

        var document = ScreenshotAnnotationJson.Deserialize(json);
        var only = Assert.Single(document.Annotations);
        Assert.Equal(0, document.FrameWidth);
        Assert.Equal(default, only.Pixels);

        var fitted = document.FitTo(1280, 720);
        Assert.Equal(1280, fitted.FrameWidth);
        Assert.Equal(new AnnotationPixelRect(128, 144, 256, 144), fitted.Annotations[0].Pixels);
    }

    [Fact]
    public void FitToRecomputesPixelsOnlyWhenTheImageSizeChanged()
    {
        var document = CreateSampleDocument();

        Assert.Same(document, document.FitTo(1920, 1080));

        var smaller = document.FitTo(1280, 720);
        Assert.Equal(new AnnotationPixelRect(128, 144, 256, 144), smaller.Annotations[0].Pixels);
        Assert.Equal(document.Annotations[0].Relative, smaller.Annotations[0].Relative);
        Assert.Equal(new AnnotationPixelRect(1209, 661, 0, 0), smaller.Annotations[1].Pixels);
    }

    [Fact]
    public void InvalidJsonIsReportedByTryLoad()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, ScreenshotAnnotationPaths.JsonFileName);
            File.WriteAllText(path, "{ not json");

            Assert.False(ScreenshotAnnotationJson.TryLoad(path, out var document, out var error));
            Assert.Null(document);
            Assert.Contains("annotations.json", error, StringComparison.Ordinal);

            ScreenshotAnnotationJson.Save(path, CreateSampleDocument());
            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes is [0xEF, 0xBB, 0xBF, ..], "UTF-8 without BOM");
            Assert.True(ScreenshotAnnotationJson.TryLoad(path, out document, out _));
            Assert.Equal(2, document!.Annotations.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RenumberAssignsSequentialIndexes()
    {
        var items = CreateSampleDocument().Annotations.Reverse().Select(item => item with { Index = 9 });

        var renumbered = ScreenshotAnnotationDocument.Renumber(items);

        Assert.Equal([1, 2], renumbered.Select(item => item.Index));
        Assert.Equal(ScreenshotAnnotationKind.Point, renumbered[0].Kind);
    }

    // ---- clipboard text -------------------------------------------------------------------

    [Fact]
    public void ClipboardTextListsFolderSizeNoteAndEveryAnnotation()
    {
        var document = CreateSampleDocument() with
        {
            Annotations =
            [
                CreateSampleDocument().Annotations[0] with { Note = "第一行\n第二行" },
                CreateSampleDocument().Annotations[1]
            ]
        };

        var text = ScreenshotAnnotationText.BuildClipboardText(document, @"C:\app\diagnostics\decision-snapshots\x");

        var expected = string.Join(
            Environment.NewLine,
            @"截图标注文件夹：C:\app\diagnostics\decision-snapshots\x",
            "文件：original.png（原图）、annotated.user.png（标注图）、annotations.user.json（坐标）",
            "图片尺寸：1920x1080 像素",
            "来源：决策快照 · shop · 德朗商店页面",
            "坐标：相对坐标 0–1，左上角为原点（与 RelativeRegion / FindBoxAtPoint 相同）；像素坐标基于原图。",
            "整体说明：这一页应判断为商店",
            "标注（2 条）：",
            "1. 商店删卡按钮 区域 (0.1000, 0.2000)-(0.3000, 0.4000) 像素 x=192 y=216 w=384 h=216 说明：第一行 / 第二行 识别文字：删除",
            "2. 确认按钮 点 (0.9448, 0.9176) 像素 (1814, 991)") + Environment.NewLine;
        Assert.Equal(expected, text);
    }

    [Fact]
    public void ClipboardTextForCaptureWithoutNoteOrAnnotations()
    {
        var document = CreateSampleDocument() with
        {
            Source = new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture),
            Images = null,
            Note = "  ",
            Annotations = []
        };

        var lines = ScreenshotAnnotationText.BuildClipboardText(document, @"D:\a")
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("文件：original.png（原图）、annotated.png（标注图）、annotations.json（坐标）", lines[1]);
        Assert.Equal("来源：当前截图", lines[3]);
        Assert.Equal("整体说明：（无）", lines[5]);
        Assert.Equal("标注：（无）", lines[6]);
    }

    [Fact]
    public void FormatLineMarksUnnamedAnnotations()
    {
        var item = ScreenshotAnnotationGeometry.CreatePoint(3, "", "", 10, 20, 100, 100);

        Assert.Equal("3. （未命名） 点 (0.1000, 0.2000) 像素 (10, 20)", ScreenshotAnnotationText.FormatLine(item));
        Assert.Equal("(0.1000, 0.2000)", ScreenshotAnnotationText.FormatRelative(item));
        Assert.Equal("点", ScreenshotAnnotationText.KindLabel(item.Kind));
    }

    // ---- decision snapshot metadata -------------------------------------------------------

    [Fact]
    public void ReaderLoadsRegionsAndOcrLinesFromGeneratedMetadata()
    {
        var definition = DecisionSnapshotCatalog.Resolve(DecisionSnapshotCatalog.ShopReasonId);
        var request = definition.CreateRequest(
            "WIN-01",
            12,
            DateTimeOffset.Parse("2026-12-18T10:00:00+08:00"),
            [new DecisionCandidateAction("离开", 0.95, 0.92, "test")]);
        var ocr = new OcrFrameResult(
            "德朗商店 120",
            0.97,
            [
                new OcrTextLine("德朗商店", 0.99, new OcrTextRegion(700, 60, 200, 40)),
                new OcrTextLine("120", 0.95, new OcrTextRegion(1200, 30, 60, 30))
            ]);
        var metadata = DecisionSnapshotMetadataBuilder.Build(request, new BgraFrame(1600, 900, new byte[1600 * 900 * 4]), ocr);

        var view = DecisionSnapshotReader.Parse(DecisionSnapshotJson.SerializeMetadata(metadata));

        Assert.Equal("shop", view.ReasonId);
        Assert.Equal(definition.PageLabel, view.PageLabel);
        Assert.Equal("pending-human-review", view.Status);
        Assert.Equal("WIN-01", view.SessionId);
        Assert.Equal(1600, view.FrameWidth);
        Assert.Equal(900, view.FrameHeight);
        Assert.Equal("original.png", view.OriginalFileName);
        Assert.Equal(metadata.Regions.Count, view.Regions.Count);
        for (var index = 0; index < metadata.Regions.Count; index++)
        {
            Assert.Equal(metadata.Regions[index].Id, view.Regions[index].Id);
            Assert.Equal(metadata.Regions[index].Label, view.Regions[index].Label);
            Assert.Equal(metadata.Regions[index].Pixels, view.Regions[index].Pixels);
            Assert.Equal(metadata.Regions[index].Left, view.Regions[index].Left, 4);
            Assert.Equal(metadata.Regions[index].Bottom, view.Regions[index].Bottom, 4);
        }

        Assert.Equal(ocr.Lines, view.OcrLines);
        var action = Assert.Single(view.CandidateActions);
        Assert.Equal("离开", action.Label);
        Assert.Equal(0.95, action.X);
    }

    [Fact]
    public void ReaderToleratesLegacyMetadataAndUsesFallbackFrameSize()
    {
        const string json = """
            {
              "ReasonId": "legacy",
              "suggestedRegions": [
                { "id": "only-relative", "left": 0.5, "top": 0.5, "right": 1.0, "bottom": 1.0 },
                { "label": "只有像素", "pixels": { "x": 10, "y": 20, "width": 30, "height": 40 } },
                { "id": "broken" }
              ],
              "ocr": { "lines": [ { "text": "继续", "region": { "x": 900, "y": 800, "width": 80, "height": 30 } }, { "text": "坏行" } ] }
            }
            """;

        var view = DecisionSnapshotReader.Parse(json, 1000, 1000);

        Assert.Equal("legacy", view.ReasonId);
        Assert.Equal(string.Empty, view.PageLabel);
        Assert.Equal(1000, view.FrameWidth);
        Assert.Equal(2, view.Regions.Count);
        Assert.Equal("only-relative", view.Regions[0].Label);
        Assert.Equal(new DecisionSnapshotPixelRect(500, 500, 500, 500), view.Regions[0].Pixels);
        Assert.Equal("只有像素", view.Regions[1].Label);
        Assert.Equal(0.01, view.Regions[1].Left);
        Assert.Equal(0.06, view.Regions[1].Bottom);
        var line = Assert.Single(view.OcrLines);
        Assert.Equal("继续", line.Text);
        Assert.Equal(0, line.Score);
        Assert.Empty(view.CandidateActions);
    }

    [Fact]
    public void ReaderRejectsNonObjectJson()
    {
        Assert.ThrowsAny<JsonException>(() => DecisionSnapshotReader.Parse("[1, 2]"));
        Assert.ThrowsAny<JsonException>(() => DecisionSnapshotReader.Parse("{ broken"));
    }

    [Fact]
    public void TryLoadReadsMetadataFromSnapshotFolder()
    {
        var directory = CreateTempDirectory();
        try
        {
            Assert.False(DecisionSnapshotReader.TryLoad(directory, 0, 0, out _, out var missingError));
            Assert.Contains("metadata.json", missingError, StringComparison.Ordinal);

            File.WriteAllText(
                Path.Combine(directory, "metadata.json"),
                """{ "reasonId": "rest", "frameWidth": 800, "frameHeight": 600, "regions": [] }""");
            Assert.True(DecisionSnapshotReader.TryLoad(directory, 0, 0, out var view, out _));
            Assert.Equal("rest", view!.ReasonId);
            Assert.Equal(800, view.FrameWidth);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---- OCR filtering --------------------------------------------------------------------

    [Fact]
    public void LinesInRegionUsesLineCenterWithInclusiveEdgesAndReadingOrder()
    {
        OcrTextLine[] lines =
        [
            new("右", 0.9, new OcrTextRegion(300, 100, 100, 20)),   // center (350,110)
            new("左", 0.9, new OcrTextRegion(100, 100, 100, 20)),   // center (150,110)
            new("上", 0.9, new OcrTextRegion(100, 40, 100, 20)),    // center (150, 50)
            new("边界", 0.9, new OcrTextRegion(450, 190, 100, 20)), // center (500,200) on the right/bottom edge
            new("外面", 0.9, new OcrTextRegion(0, 0, 10, 10)),      // center (5,5)
            new("跨界", 0.9, new OcrTextRegion(480, 100, 200, 20))  // starts inside, center (580,110) outside
        ];
        var region = new AnnotationRelativeRect(0.1, 0.04, 0.5, 0.2);

        var inside = ScreenshotAnnotationOcr.LinesInRegion(lines, region, 1000, 1000);

        Assert.Equal(["上", "左", "右", "边界"], inside.Select(line => line.Text));
        Assert.Equal("上 左 右 边界", ScreenshotAnnotationOcr.JoinText(inside));
        Assert.Empty(ScreenshotAnnotationOcr.LinesInRegion(lines, region, 0, 1000));
    }

    [Fact]
    public void LineAtPointPicksTheSmallestContainingBox()
    {
        OcrTextLine[] lines =
        [
            new("大框", 0.9, new OcrTextRegion(0, 0, 500, 500)),
            new("小框", 0.9, new OcrTextRegion(90, 90, 20, 20)),
            new("别处", 0.9, new OcrTextRegion(600, 600, 10, 10))
        ];

        Assert.Equal("小框", ScreenshotAnnotationOcr.LineAtPoint(lines, 0.1, 0.1, 1000, 1000)?.Text);
        Assert.Equal("大框", ScreenshotAnnotationOcr.LineAtPoint(lines, 0.3, 0.3, 1000, 1000)?.Text);
        Assert.Null(ScreenshotAnnotationOcr.LineAtPoint(lines, 0.9, 0.9, 1000, 1000));
    }

    [Fact]
    public void TextForAnnotationUsesRegionOrPointRules()
    {
        OcrTextLine[] lines =
        [
            new("删除", 0.9, new OcrTextRegion(200, 250, 100, 40)),
            new(" ", 0.9, new OcrTextRegion(210, 260, 10, 10)),
            new("确认", 0.9, new OcrTextRegion(1790, 970, 60, 40))
        ];
        var document = CreateSampleDocument();

        Assert.Equal("删除", ScreenshotAnnotationOcr.TextFor(document.Annotations[0], lines, 1920, 1080));
        Assert.Equal("确认", ScreenshotAnnotationOcr.TextFor(document.Annotations[1], lines, 1920, 1080));
        Assert.Null(ScreenshotAnnotationOcr.TextFor(document.Annotations[1], [], 1920, 1080));
    }

    // ---- paths ----------------------------------------------------------------------------

    [Fact]
    public void FolderNameUsesTimestampAndSanitizedFirstLabel()
    {
        var time = new DateTime(2026, 12, 18, 9, 5, 7);

        Assert.Equal("20261218-090507", ScreenshotAnnotationPaths.CreateFolderName(time, null));
        Assert.Equal("20261218-090507", ScreenshotAnnotationPaths.CreateFolderName(time, "  ..  "));
        Assert.Equal("20261218-090507-商店-删卡-按钮", ScreenshotAnnotationPaths.CreateFolderName(time, " 商店 删卡/按钮? "));
        Assert.Equal(40, ScreenshotAnnotationPaths.SanitizeFolderPart(new string('长', 60)).Length);
    }

    [Fact]
    public void DefaultDirectoriesLiveUnderDiagnostics()
    {
        Assert.Equal(Path.Combine(@"C:\app", "diagnostics", "annotations"), ScreenshotAnnotationPaths.DefaultAnnotationsRoot(@"C:\app"));
        Assert.Equal(Path.Combine(@"C:\app", "diagnostics", "decision-snapshots"), ScreenshotAnnotationPaths.DefaultDecisionSnapshotsRoot(@"C:\app"));
    }

    [Fact]
    public void SaveTargetDependsOnTheSource()
    {
        var root = CreateTempDirectory();
        try
        {
            var now = new DateTime(2026, 12, 18, 9, 5, 7);
            var snapshot = ScreenshotAnnotationPaths.ResolveSaveTarget(
                new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.DecisionSnapshot, @"C:\snap\1"),
                null,
                root,
                now,
                "名称");
            Assert.Equal(@"C:\snap\1", snapshot.Directory);
            Assert.Null(snapshot.OriginalFileName);
            Assert.Equal("annotated.user.png", snapshot.AnnotatedFileName);
            Assert.Equal("annotations.user.json", snapshot.JsonFileName);
            Assert.Equal(new ScreenshotAnnotationImages("original.png", "annotated.user.png"), snapshot.Images);
            Assert.False(snapshot.IsNewDirectory);

            var reopened = ScreenshotAnnotationPaths.ResolveSaveTarget(
                new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.Capture),
                @"C:\old\annotation",
                root,
                now,
                "名称");
            Assert.Equal(@"C:\old\annotation", reopened.Directory);
            Assert.Equal("original.png", reopened.OriginalFileName);
            Assert.Equal("annotations.json", reopened.JsonFileName);
            Assert.False(reopened.IsNewDirectory);

            var first = ScreenshotAnnotationPaths.ResolveSaveTarget(
                new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.File, @"C:\a.png"),
                null,
                root,
                now,
                "商店删卡按钮");
            Assert.Equal(Path.Combine(root, "20261218-090507-商店删卡按钮"), first.Directory);
            Assert.True(first.IsNewDirectory);

            Directory.CreateDirectory(first.Directory);
            var second = ScreenshotAnnotationPaths.ResolveSaveTarget(
                new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.File, @"C:\a.png"),
                null,
                root,
                now,
                "商店删卡按钮");
            Assert.Equal(Path.Combine(root, "20261218-090507-商店删卡按钮-2"), second.Directory);

            Assert.Throws<ArgumentException>(() => ScreenshotAnnotationPaths.ResolveSaveTarget(
                new ScreenshotAnnotationSource(ScreenshotAnnotationSourceKinds.DecisionSnapshot),
                null,
                root,
                now,
                null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DetectFolderRecognizesAnnotationAndSnapshotFolders()
    {
        var root = CreateTempDirectory();
        try
        {
            var annotation = Directory.CreateDirectory(Path.Combine(root, "annotation")).FullName;
            File.WriteAllBytes(Path.Combine(annotation, "original.png"), [1]);
            File.WriteAllText(Path.Combine(annotation, "annotations.json"), "{}");

            var snapshot = Directory.CreateDirectory(Path.Combine(root, "snapshot")).FullName;
            File.WriteAllBytes(Path.Combine(snapshot, "original.png"), [1]);
            File.WriteAllText(Path.Combine(snapshot, "metadata.json"), "{}");
            File.WriteAllText(Path.Combine(snapshot, "annotations.user.json"), "{}");

            var noImage = Directory.CreateDirectory(Path.Combine(root, "no-image")).FullName;
            File.WriteAllText(Path.Combine(noImage, "annotations.json"), "{}");

            Assert.Equal(ScreenshotAnnotationFolderKind.Annotation, ScreenshotAnnotationPaths.DetectFolder(annotation));
            Assert.Equal(ScreenshotAnnotationFolderKind.DecisionSnapshot, ScreenshotAnnotationPaths.DetectFolder(snapshot));
            Assert.Equal(ScreenshotAnnotationFolderKind.Unknown, ScreenshotAnnotationPaths.DetectFolder(noImage));
            Assert.Equal(ScreenshotAnnotationFolderKind.Unknown, ScreenshotAnnotationPaths.DetectFolder(Path.Combine(root, "missing")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- helpers --------------------------------------------------------------------------

    private static ScreenshotAnnotationDocument CreateSampleDocument()
        => new(
            ScreenshotAnnotationDocument.CurrentSchemaVersion,
            DateTimeOffset.Parse("2026-12-18T15:30:00+08:00"),
            DateTimeOffset.Parse("2026-12-18T15:45:10+08:00"),
            new ScreenshotAnnotationSource(
                ScreenshotAnnotationSourceKinds.DecisionSnapshot,
                @"C:\app\diagnostics\decision-snapshots\x",
                "shop",
                "德朗商店页面"),
            1920,
            1080,
            new ScreenshotAnnotationImages("original.png", "annotated.user.png"),
            "这一页应判断为商店",
            [
                ScreenshotAnnotationGeometry.CreateRegion(
                    1,
                    "商店删卡按钮",
                    "",
                    new AnnotationPixelRect(192, 216, 384, 216),
                    1920,
                    1080,
                    "删除"),
                ScreenshotAnnotationGeometry.CreatePoint(2, "确认按钮", "", 1814, 991, 1920, 1080)
            ]);

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "TestOutput", "annotation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
