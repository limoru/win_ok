using Automation.Core.DeveloperTools;
using Automation.Core.Frames;
using Automation.Core.Vision;
using Automation.Vision.Onnx;
using Xunit;

namespace Automation.Core.Tests;

public sealed class TemplateSearchTests
{
    // ---- 「只在选区内查找」 region conversion ---------------------------------------------------

    [Fact]
    public void FeatureRegionCoversExactlyTheSelectedPixels()
    {
        (int Width, int Height)[] frames = [(1600, 900), (1920, 1080), (1366, 768), (1280, 720), (3840, 2160), (7, 5)];
        foreach (var (width, height) in frames)
        {
            for (var step = 0; step < 60; step++)
            {
                var x = (step * 131) % width;
                var y = (step * 71) % height;
                var w = 1 + ((step * 37) % Math.Max(1, width - x));
                var h = 1 + ((step * 23) % Math.Max(1, height - y));
                var area = ScreenshotAnnotationGeometry.ClampRegionPixels(x, y, w, h, width, height);

                var region = TemplateSearchArea.ToFeatureRegion(area, width, height);

                Assert.InRange(region.Left, 0, 1);
                Assert.InRange(region.Bottom, 0, 1);
                Assert.True(region.Right > region.Left && region.Bottom > region.Top);
                Assert.Equal(area, TemplateSearchArea.PixelBounds(region, width, height));
            }
        }
    }

    [Fact]
    public void FeatureRegionClampsASelectionOutsideTheFrame()
    {
        var region = TemplateSearchArea.ToFeatureRegion(new AnnotationPixelRect(-20, 850, 100, 200), 1600, 900);

        Assert.Equal(new AnnotationPixelRect(0, 850, 80, 50), TemplateSearchArea.PixelBounds(region, 1600, 900));
        Assert.Equal(new AnnotationPixelRect(0, 850, 80, 50), TemplateSearchArea.CropArea(new AnnotationPixelRect(-20, 850, 100, 200), 1600, 900));
    }

    [Fact]
    public void ResultsFromACropAreMovedBackToImageCoordinates()
    {
        var hit = new TemplateSearchHit(5, 7, 30, 20, 0.97, 1.1);

        Assert.Equal(new TemplateSearchHit(405, 307, 30, 20, 0.97, 1.1), TemplateSearchArea.ToFrame(hit, new AnnotationPixelRect(400, 300, 200, 100)));
        Assert.True(TemplateSearchArea.TemplateExceedsArea(201, 20, new AnnotationPixelRect(0, 0, 200, 100)));
        Assert.False(TemplateSearchArea.TemplateExceedsArea(200, 100, new AnnotationPixelRect(0, 0, 200, 100)));
    }

    [Fact]
    public void FeatureTemplatesAreSizedForTheFrameLikeTheMatcher()
    {
        // Native-scale template, or a frame of the source screenshot's size: unchanged.
        Assert.Equal((275, 64), TemplateSearchArea.ScaledTemplateSize(275, 64, 0, 0, 1920, 1080));
        Assert.Equal((60, 75), TemplateSearchArea.ScaledTemplateSize(60, 75, 1600, 900, 1600, 900));
        // Cut from a 1600x900 screenshot: scaled by the smaller ratio.
        Assert.Equal((72, 90), TemplateSearchArea.ScaledTemplateSize(60, 75, 1600, 900, 1920, 1080));
        Assert.Equal((48, 60), TemplateSearchArea.ScaledTemplateSize(60, 75, 1600, 900, 1280, 900));
        Assert.Equal((1, 1), TemplateSearchArea.ScaledTemplateSize(1, 1, 1600, 900, 800, 450));
    }

    [Fact]
    public void ScaledTemplateSizeMatchesWhatTheFeatureMatcherFinds()
    {
        // A 24x20 template cut from a 120x80 screenshot, searched on the same picture enlarged 2x.
        var (frame, template) = CreateFrameWithTwoCopies();
        var catalog = FeatureTemplateCatalog.FromTemplates([new FeatureTemplate("button", template, 120, 80)]);
        var matcher = new TemplateFeatureMatcher(catalog);

        var expected = TemplateSearchArea.ScaledTemplateSize(template.Width, template.Height, 120, 80, frame.Width, frame.Height);
        var hits = matcher.Find(frame, "button", null, -1);

        Assert.Equal((48, 40), expected);
        Assert.NotEmpty(hits);
        Assert.All(hits, hit => Assert.Equal(expected, (hit.Width, hit.Height)));
    }

    [Fact]
    public void FeatureMatcherSearchesOnlyInsideTheSelection()
    {
        var (frame, template) = CreateFrameWithTwoCopies();
        var matcher = new TemplateFeatureMatcher(FeatureTemplateCatalog.FromTemplates([new FeatureTemplate("button", template)]));

        var everywhere = TemplateSearchResults.Arrange(ToHits(matcher.Find(frame, "button", null, 0.95)), 0, 0);
        Assert.Equal([(50, 40), (170, 110)], everywhere.Select(hit => (hit.X, hit.Y)).Order().ToArray());

        // A selection around the second copy only; the matcher already reports whole-image coordinates.
        var around = TemplateSearchArea.ToFeatureRegion(new AnnotationPixelRect(150, 95, 80, 50), frame.Width, frame.Height);
        var inside = TemplateSearchResults.Arrange(ToHits(matcher.Find(frame, "button", around, 0.95)), 0, 0);
        var only = Assert.Single(inside);
        Assert.Equal((170, 110), (only.X, only.Y));

        // A selection exactly the size of the copy still finds it (no pixel lost to rounding).
        var exact = TemplateSearchArea.ToFeatureRegion(new AnnotationPixelRect(170, 110, template.Width, template.Height), frame.Width, frame.Height);
        var exactHit = Assert.Single(matcher.Find(frame, "button", exact, 0.95));
        Assert.Equal((170, 110), (exactHit.X, exactHit.Y));
    }

    [Fact]
    public void ImageTemplateSearchInACropIsMappedBackToTheWholeImage()
    {
        var (frame, template) = CreateFrameWithTwoCopies();
        var area = TemplateSearchArea.CropArea(new AnnotationPixelRect(150, 95, 80, 50), frame.Width, frame.Height);
        var crop = frame.Crop(area.X, area.Y, area.Width, area.Height);

        var hits = BgraTemplateMatcher
            .FindMany(crop, template, TemplateMatchOptions.SingleScale(0.95, 5))
            .Select(match => new TemplateSearchHit(match.X, match.Y, match.Width, match.Height, match.Score, match.Scale));
        var arranged = TemplateSearchResults.Arrange(hits, area.X, area.Y);

        var hit = Assert.Single(arranged);
        Assert.Equal((170, 110, template.Width, template.Height), (hit.X, hit.Y, hit.Width, hit.Height));
        Assert.True(hit.Score > 0.99);
    }

    // ---- result ordering --------------------------------------------------------------------

    [Fact]
    public void ArrangeSortsByScoreDropsDuplicatesAndAppliesTheOffset()
    {
        TemplateSearchHit[] hits =
        [
            new(10, 10, 40, 20, 0.85),
            new(300, 200, 40, 20, 0.97),
            new(12, 11, 40, 20, 0.91),
            new(100, 10, 40, 20, 0.91),
            new(0, 0, 0, 20, 0.99),
            new(500, 500, 40, 20, double.NaN)
        ];

        var arranged = TemplateSearchResults.Arrange(hits, 5, 100);

        // Equal scores: top to bottom. (10, 10) overlaps the better (12, 11) and is dropped; the empty box and NaN are ignored.
        Assert.Equal(
            [(305, 300, 0.97), (105, 110, 0.91), (17, 111, 0.91)],
            arranged.Select(hit => (hit.X, hit.Y, hit.Score)).ToArray());
        Assert.Equal(2, TemplateSearchResults.Arrange(hits, 0, 0, maximum: 2).Count);
        Assert.Empty(TemplateSearchResults.Arrange(hits, 0, 0, maximum: 0));
    }

    [Fact]
    public void OverlapIsIntersectionOverUnion()
    {
        var box = new TemplateSearchHit(0, 0, 10, 10, 1);

        Assert.Equal(1, TemplateSearchResults.Overlap(box, box));
        Assert.Equal(0, TemplateSearchResults.Overlap(box, new TemplateSearchHit(10, 0, 10, 10, 1)));
        Assert.Equal(50d / 150d, TemplateSearchResults.Overlap(box, new TemplateSearchHit(5, 0, 10, 10, 1)), 9);
    }

    [Fact]
    public void ResultTextShowsPositionSizeConfidenceAndScale()
    {
        Assert.Equal(
            "1. (612, 344) 120x40 置信度 0.9531 缩放 1.00",
            TemplateSearchResults.Describe(new TemplateSearchHit(612, 344, 120, 40, 0.95314), 1));
        Assert.Equal(
            "3. (0, 5) 8x9 置信度 0.8000 缩放 1.15",
            TemplateSearchResults.Describe(new TemplateSearchHit(0, 5, 8, 9, 0.8, 1.15), 3));
    }

    // ---- template folder --------------------------------------------------------------------

    [Fact]
    public void TemplateFolderIsUnderDiagnostics()
    {
        var root = Path.Combine("C:", "kes");
        Assert.Equal(Path.Combine(root, "diagnostics", "templates"), ScreenshotAnnotationPaths.DefaultTemplatesRoot(root));
    }

    [Fact]
    public void TemplateFileNameUsesTheAnnotationNameAndTime()
    {
        var time = new DateTime(2026, 12, 28, 15, 30, 5);

        Assert.Equal("商店-删卡-按钮-20261228-153005.png", ScreenshotAnnotationPaths.CreateTemplateFileName(time, " 商店 删卡/按钮 "));
        Assert.Equal("v1-2-确认-20261228-153005.png", ScreenshotAnnotationPaths.CreateTemplateFileName(time, "v1.2:确认?"));
        Assert.Equal("截图-20261228-153005.png", ScreenshotAnnotationPaths.CreateTemplateFileName(time, "  "));
        Assert.Equal("截图-20261228-153005.png", ScreenshotAnnotationPaths.CreateTemplateFileName(time, null));
        var longName = ScreenshotAnnotationPaths.CreateTemplateFileName(time, new string('长', 80));
        Assert.Equal(new string('长', 40) + "-20261228-153005.png", longName);
    }

    [Fact]
    public void UniqueFilePathAddsASuffixBeforeTheExtension()
    {
        var directory = CreateTempDirectory();
        try
        {
            Assert.Equal(Path.Combine(directory, "a-1.png"), ScreenshotAnnotationPaths.UniqueFilePath(directory, "a-1.png"));
            File.WriteAllBytes(Path.Combine(directory, "a-1.png"), [1]);
            Assert.Equal(Path.Combine(directory, "a-1-2.png"), ScreenshotAnnotationPaths.UniqueFilePath(directory, "a-1.png"));
            File.WriteAllBytes(Path.Combine(directory, "a-1-2.png"), [1]);
            Assert.Equal(Path.Combine(directory, "a-1-3.png"), ScreenshotAnnotationPaths.UniqueFilePath(directory, "a-1.png"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TemplateFilesAreListedNewestFirstAndOnlyPng()
    {
        var directory = CreateTempDirectory();
        try
        {
            var now = DateTime.Now;
            Write("old.png", now.AddHours(-2));
            Write("new.PNG", now.AddMinutes(-1));
            Write("middle.png", now.AddHours(-1));
            Write("same-b.png", now.AddHours(-3));
            Write("same-a.png", now.AddHours(-3));
            Write("notes.txt", now);
            Directory.CreateDirectory(Path.Combine(directory, "nested"));
            File.WriteAllBytes(Path.Combine(directory, "nested", "inner.png"), [1]);

            var files = ScreenshotTemplateFiles.List(directory);

            Assert.Equal(["new.PNG", "middle.png", "old.png", "same-a.png", "same-b.png"], files.Select(file => file.FileName).ToArray());
            Assert.Equal(Path.Combine(directory, "new.PNG"), files[0].Path);
            Assert.Equal(3, files[0].Length);
            Assert.Equal(["new.PNG", "middle.png"], ScreenshotTemplateFiles.List(directory, 2).Select(file => file.FileName).ToArray());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        Assert.Empty(ScreenshotTemplateFiles.List(directory));
        Assert.Empty(ScreenshotTemplateFiles.List(string.Empty));

        void Write(string name, DateTime time)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllBytes(path, [1, 2, 3]);
            File.SetLastWriteTime(path, time);
        }
    }

    private static IEnumerable<TemplateSearchHit> ToHits(IEnumerable<FeatureBox> boxes)
        => boxes.Select(box => new TemplateSearchHit(box.X, box.Y, box.Width, box.Height, box.Confidence));

    /// <summary>240x160 noise frame with a 24x20 patch from (50, 40) copied to (170, 110).</summary>
    private static (BgraFrame Frame, BgraFrame Template) CreateFrameWithTwoCopies()
    {
        const int width = 240;
        const int height = 160;
        var random = new Random(1234);
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = (byte)random.Next(256);
            pixels[index + 1] = (byte)random.Next(256);
            pixels[index + 2] = (byte)random.Next(256);
            pixels[index + 3] = 255;
        }

        var frame = new BgraFrame(width, height, pixels);
        var template = frame.Crop(50, 40, 24, 20);
        for (var row = 0; row < template.Height; row++)
        {
            Array.Copy(template.Pixels, row * template.Stride, pixels, ((110 + row) * frame.Stride) + (170 * 4), template.Stride);
        }

        return (frame, template);
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kes-template-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
