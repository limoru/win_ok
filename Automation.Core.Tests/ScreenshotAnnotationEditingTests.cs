using Automation.Core.DeveloperTools;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ScreenshotAnnotationEditingTests
{
    private const int FrameWidth = 1600;
    private const int FrameHeight = 900;

    // ---- automatic names --------------------------------------------------------------------

    [Fact]
    public void EmptyListNamesTheFirstRegionAndPointOne()
    {
        Assert.Equal("区域 1", ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Region, []));
        Assert.Equal("点 1", ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Point, []));
    }

    [Fact]
    public void AutomaticNumberCountsAnnotationsOfTheSameKind()
    {
        ScreenshotAnnotationItem[] existing =
        [
            Region(1, "商店删卡按钮"),
            Point(2, "确认"),
            Region(3, "区域 2")
        ];

        Assert.Equal("区域 3", ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Region, existing));
        Assert.Equal("点 2", ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Point, existing));
    }

    [Fact]
    public void AutomaticNameSkipsNamesAlreadyInUse()
    {
        // One region is left after deleting the first; its name 「区域 2」 must not be handed out again.
        ScreenshotAnnotationItem[] existing = [Region(1, " 区域 2 "), Point(2, "点 2")];

        Assert.Equal("区域 3", ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Region, existing));
        Assert.Equal("点 3", ScreenshotAnnotationNaming.NextAutoLabel(ScreenshotAnnotationKind.Point, existing));
    }

    [Fact]
    public void ResolveLabelKeepsATypedNameAndNamesAnEmptyOne()
    {
        ScreenshotAnnotationItem[] existing = [Region(1, "区域 1")];

        Assert.Equal("删卡按钮", ScreenshotAnnotationNaming.ResolveLabel("  删卡按钮 ", ScreenshotAnnotationKind.Region, existing));
        Assert.Equal("区域 2", ScreenshotAnnotationNaming.ResolveLabel("   ", ScreenshotAnnotationKind.Region, existing));
        Assert.Equal("区域 2", ScreenshotAnnotationNaming.ResolveLabel(null, ScreenshotAnnotationKind.Region, existing));
        Assert.Equal("点 1", ScreenshotAnnotationNaming.ResolveLabel(string.Empty, ScreenshotAnnotationKind.Point, existing));
    }

    // ---- popup placement --------------------------------------------------------------------

    private const double ViewportWidth = 1000;
    private const double ViewportHeight = 700;
    private const double PopupWidth = 300;
    private const double PopupHeight = 120;

    [Fact]
    public void PopupGoesBelowTheSelectionLeftAligned()
    {
        var placement = Place(new PreviewRect(100, 100, 200, 80));

        Assert.Equal(PreviewPopupSide.Below, placement.Side);
        Assert.Equal(100, placement.X);
        Assert.Equal(100 + 80 + PreviewPopupLayout.DefaultGap, placement.Y);
    }

    [Fact]
    public void PopupFlipsAboveNearTheBottomEdge()
    {
        var placement = Place(new PreviewRect(100, 560, 200, 80));

        Assert.Equal(PreviewPopupSide.Above, placement.Side);
        Assert.Equal(560 - PreviewPopupLayout.DefaultGap - PopupHeight, placement.Y);
        Assert.Equal(100, placement.X);
    }

    [Fact]
    public void PopupRightAlignsWithTheSelectionNearTheRightEdge()
    {
        var placement = Place(new PreviewRect(850, 100, 100, 50));

        Assert.Equal(PreviewPopupSide.Below, placement.Side);
        Assert.Equal(950 - PopupWidth, placement.X);
    }

    [Fact]
    public void PopupNearTheBottomRightCornerFlipsBothWays()
    {
        // A point marker (28x28 box) in the bottom-right corner: above it and right-aligned with it.
        var placement = Place(new PreviewRect(960, 660, 28, 28));

        Assert.Equal(PreviewPopupSide.Above, placement.Side);
        Assert.Equal(988 - PopupWidth, placement.X);
        Assert.Equal(660 - PreviewPopupLayout.DefaultGap - PopupHeight, placement.Y);
    }

    [Fact]
    public void PopupNextToATallSelectionGoesRightThenLeft()
    {
        var right = Place(new PreviewRect(100, 0, 200, 700));
        Assert.Equal(PreviewPopupSide.Right, right.Side);
        Assert.Equal(308, right.X);
        Assert.Equal(PreviewPopupLayout.DefaultMargin, right.Y);

        var left = Place(new PreviewRect(700, 0, 290, 700));
        Assert.Equal(PreviewPopupSide.Left, left.Side);
        Assert.Equal(700 - PreviewPopupLayout.DefaultGap - PopupWidth, left.X);
    }

    [Fact]
    public void PopupOverAHugeSelectionStaysInsideTheViewport()
    {
        var placement = Place(new PreviewRect(-50, -50, 1100, 800));

        Assert.Equal(PreviewPopupSide.Inside, placement.Side);
        Assert.Equal(ViewportHeight - PreviewPopupLayout.DefaultMargin - PopupHeight, placement.Y);
        Assert.Equal(PreviewPopupLayout.DefaultMargin, placement.X);
    }

    [Fact]
    public void PopupNeverLeavesTheViewport()
    {
        var margin = PreviewPopupLayout.DefaultMargin;
        for (var x = -200; x <= 1200; x += 37)
        {
            for (var y = -200; y <= 900; y += 41)
            {
                foreach (var (width, height) in new[] { (0, 0), (28, 28), (150, 60), (600, 400), (1200, 900) })
                {
                    var placement = Place(new PreviewRect(x, y, width, height));
                    Assert.InRange(placement.X, margin, ViewportWidth - margin - PopupWidth);
                    Assert.InRange(placement.Y, margin, ViewportHeight - margin - PopupHeight);
                }
            }
        }
    }

    // ---- zoom -------------------------------------------------------------------------------

    [Fact]
    public void FitShrinksLargeImagesAndKeepsSmallOnesAtOneHundredPercent()
    {
        Assert.Equal(0.625, PreviewZoom.Fit(1600, 900, 1000, 700), 6);
        Assert.Equal(1, PreviewZoom.Fit(800, 450, 1000, 700));
        Assert.Equal(PreviewZoom.Minimum, PreviewZoom.Fit(8000, 8000, 500, 500));
        Assert.Equal(1, PreviewZoom.Fit(0, 0, 1000, 700));
        Assert.Equal(1, PreviewZoom.Fit(1600, 900, 0, 0));
    }

    [Fact]
    public void ZoomStepsStayBetweenTwentyFiveAndFourHundredPercent()
    {
        Assert.Equal(1.25, PreviewZoom.Step(1, 1));
        Assert.Equal(0.9, PreviewZoom.Step(1, -1));
        Assert.Equal(0.67, PreviewZoom.Step(0.625, 1));
        Assert.Equal(0.5, PreviewZoom.Step(0.625, -1));
        Assert.Equal(PreviewZoom.Maximum, PreviewZoom.Step(4, 1));
        Assert.Equal(PreviewZoom.Minimum, PreviewZoom.Step(0.25, -1));
        Assert.Equal(PreviewZoom.Maximum, PreviewZoom.Clamp(9));
        Assert.Equal(PreviewZoom.Minimum, PreviewZoom.Clamp(0.01));
        Assert.Equal(1, PreviewZoom.Clamp(double.NaN));
        Assert.Equal("63%", PreviewZoom.Format(0.625));
        Assert.Equal("100%", PreviewZoom.Format(1));
        Assert.Equal("400%", PreviewZoom.Format(4));
    }

    [Fact]
    public void ImageAndViewCoordinatesConvertBothWaysUnderZoomAndScroll()
    {
        var origin = new PreviewPoint(16, 16);
        var scroll = new PreviewPoint(100, 40);

        var view = PreviewZoom.ImageToView(new PreviewPoint(200, 300), 0.5, origin, scroll);
        Assert.Equal(new PreviewPoint(16, 126), view);
        Assert.Equal(new PreviewPoint(200, 300), PreviewZoom.ViewToImage(view, 0.5, origin, scroll));

        // At 25% one screen pixel covers four image pixels; at 400% a quarter of one.
        Assert.Equal(new PreviewPoint(400, 40), PreviewZoom.ViewToImage(new PreviewPoint(116, 26), 0.25, origin, new PreviewPoint(0, 0)));
        Assert.Equal(new PreviewPoint(25, 2.5), PreviewZoom.ViewToImage(new PreviewPoint(116, 26), 4, origin, new PreviewPoint(0, 0)));

        var rect = PreviewZoom.ImageRectToView(new PreviewRect(800, 450, 200, 100), 0.625, origin, new PreviewPoint(0, 0));
        Assert.Equal(new PreviewRect(516, 297.25, 125, 62.5), rect);
    }

    [Fact]
    public void ScrollToKeepLeavesThePointUnderTheCursorInPlace()
    {
        var origin = new PreviewPoint(16, 16);
        var cursor = new PreviewPoint(420, 310);
        var scroll = new PreviewPoint(0, 0);
        var zoom = 0.625;
        foreach (var newZoom in new[] { 0.75, 1.0, 2.0, 4.0, 0.25 })
        {
            var imagePoint = PreviewZoom.ViewToImage(cursor, zoom, origin, scroll);
            var newScroll = PreviewZoom.ScrollToKeep(imagePoint, cursor, newZoom, origin);
            var after = PreviewZoom.ImageToView(imagePoint, newZoom, origin, newScroll);
            if (newScroll.X > 0 && newScroll.Y > 0)
            {
                Assert.Equal(cursor.X, after.X, 6);
                Assert.Equal(cursor.Y, after.Y, 6);
            }

            Assert.True(newScroll.X >= 0 && newScroll.Y >= 0);
            zoom = newZoom;
            scroll = newScroll;
        }

        // Zooming out near the top-left corner cannot scroll past 0.
        Assert.Equal(new PreviewPoint(0, 0), PreviewZoom.ScrollToKeep(new PreviewPoint(10, 10), new PreviewPoint(300, 300), 0.5, origin));
    }

    // ---- hit testing, moving and resizing ---------------------------------------------------

    [Fact]
    public void RegionHitTestFindsCornersBeforeTheBody()
    {
        var rect = new AnnotationPixelRect(100, 100, 200, 80);

        Assert.Equal(AnnotationDragHandle.TopLeft, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 103, 97, 6));
        Assert.Equal(AnnotationDragHandle.TopRight, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 300, 100, 6));
        Assert.Equal(AnnotationDragHandle.BottomLeft, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 95, 185, 6));
        Assert.Equal(AnnotationDragHandle.BottomRight, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 305, 175, 6));
        Assert.Equal(AnnotationDragHandle.Body, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 200, 140, 6));
        Assert.Equal(AnnotationDragHandle.Body, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 300, 140, 6));
        Assert.Equal(AnnotationDragHandle.None, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 320, 140, 6));
        Assert.Equal(AnnotationDragHandle.None, ScreenshotAnnotationEditGeometry.HitTestRegion(rect, 200, 190, 6));
    }

    [Fact]
    public void FindAtPrefersPointsThenTheSmallestRegion()
    {
        ScreenshotAnnotationItem[] items =
        [
            Region(1, "整页", new AnnotationPixelRect(0, 0, 1600, 900)),
            Region(2, "按钮", new AnnotationPixelRect(400, 300, 200, 80)),
            Point(3, "确认", 450, 320)
        ];

        Assert.Equal(2, ScreenshotAnnotationEditGeometry.FindAt(items, 455, 325, 12));
        Assert.Equal(1, ScreenshotAnnotationEditGeometry.FindAt(items, 550, 360, 12));
        Assert.Equal(0, ScreenshotAnnotationEditGeometry.FindAt(items, 50, 50, 12));
        Assert.Null(ScreenshotAnnotationEditGeometry.FindAt(items[1..], 50, 50, 12));
        Assert.True(ScreenshotAnnotationEditGeometry.HitTestPoint(items[2].Pixels, 459, 320, 10));
        Assert.False(ScreenshotAnnotationEditGeometry.HitTestPoint(items[2].Pixels, 462, 320, 10));
    }

    [Fact]
    public void MovingKeepsTheSizeAndStaysInsideTheFrame()
    {
        var rect = new AnnotationPixelRect(100, 100, 200, 80);

        Assert.Equal(new AnnotationPixelRect(130, 80, 200, 80), ScreenshotAnnotationEditGeometry.Move(rect, 30, -20, FrameWidth, FrameHeight));
        Assert.Equal(new AnnotationPixelRect(0, 0, 200, 80), ScreenshotAnnotationEditGeometry.Move(rect, -500, -500, FrameWidth, FrameHeight));
        Assert.Equal(new AnnotationPixelRect(1400, 820, 200, 80), ScreenshotAnnotationEditGeometry.Move(rect, 5000, 5000, FrameWidth, FrameHeight));
        Assert.Equal(
            new AnnotationPixelRect(1599, 0, 0, 0),
            ScreenshotAnnotationEditGeometry.Move(new AnnotationPixelRect(1590, 5, 0, 0), 40, -40, FrameWidth, FrameHeight, isPoint: true));
    }

    [Fact]
    public void ResizingMovesOneCornerAndKeepsTheOppositeOne()
    {
        var rect = new AnnotationPixelRect(100, 100, 200, 80);

        Assert.Equal(
            new AnnotationPixelRect(100, 100, 250, 100),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.BottomRight, 350, 200, FrameWidth, FrameHeight));
        Assert.Equal(
            new AnnotationPixelRect(50, 60, 250, 120),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.TopLeft, 50, 60, FrameWidth, FrameHeight));
        Assert.Equal(
            new AnnotationPixelRect(100, 20, 220, 160),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.TopRight, 320, 20, FrameWidth, FrameHeight));
        Assert.Equal(
            new AnnotationPixelRect(0, 100, 300, 800),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.BottomLeft, -40, 5000, FrameWidth, FrameHeight));
    }

    [Fact]
    public void ResizingPastTheOppositeCornerFlipsAndKeepsAMinimumSize()
    {
        var rect = new AnnotationPixelRect(100, 100, 200, 80);

        // Bottom-right corner dragged above and left of the fixed top-left corner.
        Assert.Equal(
            new AnnotationPixelRect(40, 50, 60, 50),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.BottomRight, 40, 50, FrameWidth, FrameHeight));
        // Dropped on the fixed corner: at least 3x3, growing the way the corner was.
        Assert.Equal(
            new AnnotationPixelRect(100, 100, 3, 3),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.BottomRight, 100, 101, FrameWidth, FrameHeight));
        Assert.Equal(
            new AnnotationPixelRect(297, 177, 3, 3),
            ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.TopLeft, 300, 180, FrameWidth, FrameHeight));
        // No room on the frame edge: the minimum size grows the other way.
        Assert.Equal(
            new AnnotationPixelRect(1596, 100, 3, 50),
            ScreenshotAnnotationEditGeometry.Resize(new AnnotationPixelRect(1599, 100, 1, 50), AnnotationDragHandle.TopRight, 1599, 100, FrameWidth, FrameHeight));
        Assert.Equal(rect, ScreenshotAnnotationEditGeometry.Resize(rect, AnnotationDragHandle.Body, 0, 0, FrameWidth, FrameHeight));
    }

    [Fact]
    public void MovedAndResizedItemsKeepNameAndRecomputeRelativeCoordinates()
    {
        var item = Region(2, "删卡按钮", new AnnotationPixelRect(160, 90, 320, 180)) with
        {
            Note = "应点这里 ",
            OcrText = "删除"
        };

        var moved = ScreenshotAnnotationEditGeometry.MoveItem(item, 160, 90, FrameWidth, FrameHeight);
        Assert.Equal(new AnnotationPixelRect(320, 180, 320, 180), moved.Pixels);
        Assert.Equal(new AnnotationRelativeRect(0.2, 0.2, 0.4, 0.4), moved.Relative);
        Assert.Equal(2, moved.Index);
        Assert.Equal("删卡按钮", moved.Label);
        Assert.Equal("应点这里 ", moved.Note);
        Assert.Null(moved.OcrText);

        var resized = ScreenshotAnnotationEditGeometry.ResizeItem(item, AnnotationDragHandle.BottomRight, 800, 450, FrameWidth, FrameHeight);
        Assert.Equal(new AnnotationPixelRect(160, 90, 640, 360), resized.Pixels);
        Assert.Equal(new AnnotationRelativeRect(0.1, 0.1, 0.5, 0.5), resized.Relative);

        Assert.Same(item, ScreenshotAnnotationEditGeometry.MoveItem(item, 0, 0, FrameWidth, FrameHeight));

        var point = Point(3, "确认", 800, 450);
        var movedPoint = ScreenshotAnnotationEditGeometry.MoveItem(point, 800, -10, FrameWidth, FrameHeight);
        Assert.Equal(new AnnotationPixelRect(1599, 440, 0, 0), movedPoint.Pixels);
        Assert.Equal(movedPoint.Relative.Left, movedPoint.Relative.Right);
        Assert.Same(point, ScreenshotAnnotationEditGeometry.ResizeItem(point, AnnotationDragHandle.BottomRight, 0, 0, FrameWidth, FrameHeight));
    }

    // ---- capture area -----------------------------------------------------------------------

    [Fact]
    public void CaptureAreaOfARegionIsTheRegion()
    {
        var item = Region(1, "按钮", new AnnotationPixelRect(100, 200, 50, 40));

        Assert.Equal(new AnnotationPixelRect(100, 200, 50, 40), ScreenshotAnnotationGeometry.CaptureArea(item, FrameWidth, FrameHeight));
    }

    [Fact]
    public void CaptureAreaOfAPointIsAFourHundredByOneTwentyBoxAroundIt()
    {
        Assert.Equal(
            new AnnotationPixelRect(600, 390, 400, 120),
            ScreenshotAnnotationGeometry.CaptureArea(Point(1, "中间", 800, 450), FrameWidth, FrameHeight));
        // Near the edges the box is shifted inside the image and keeps its size.
        Assert.Equal(
            new AnnotationPixelRect(0, 0, 400, 120),
            ScreenshotAnnotationGeometry.CaptureArea(Point(1, "左上", 30, 10), FrameWidth, FrameHeight));
        Assert.Equal(
            new AnnotationPixelRect(1200, 780, 400, 120),
            ScreenshotAnnotationGeometry.CaptureArea(Point(1, "右下", 1599, 899), FrameWidth, FrameHeight));
        // Wider frames scale the box with width / 1600; tiny frames give the whole image.
        Assert.Equal(
            new AnnotationPixelRect(1200, 780, 800, 240),
            ScreenshotAnnotationGeometry.CaptureArea(
                ScreenshotAnnotationGeometry.CreatePoint(1, "4K", string.Empty, 1600, 900, 3200, 1800),
                3200,
                1800));
        Assert.Equal(
            new AnnotationPixelRect(0, 0, 300, 100),
            ScreenshotAnnotationGeometry.CaptureArea(Point(1, "小图", 150, 50), 300, 100));
    }

    private static PreviewPopupPlacement Place(PreviewRect anchor)
        => PreviewPopupLayout.Place(anchor, PopupWidth, PopupHeight, ViewportWidth, ViewportHeight);

    private static ScreenshotAnnotationItem Region(int index, string label, AnnotationPixelRect? pixels = null)
        => ScreenshotAnnotationGeometry.CreateRegion(index, string.Empty, string.Empty, pixels ?? new AnnotationPixelRect(10 * index, 10, 50, 40), FrameWidth, FrameHeight)
            with { Label = label };

    private static ScreenshotAnnotationItem Point(int index, string label, int x = 20, int y = 20)
        => ScreenshotAnnotationGeometry.CreatePoint(index, string.Empty, string.Empty, x, y, FrameWidth, FrameHeight)
            with { Label = label };
}
