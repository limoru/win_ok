using Automation.Core.Vision;
using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Covers the fallback recognition for confirmation modals whose "取消" label was lost
/// to OCR box merging (observed on the shop refresh dialog, where the translucent modal
/// sits on top of the item names).
/// </summary>
public sealed class CenterConfirmationDetectionTests
{
    private const int FrameWidth = 1616;
    private const int FrameHeight = 939;

    private static OcrTextLine Line(string text, int x, int y, int width, int height)
        => new(text, 0.99, new OcrTextRegion(x, y, width, height));

    [Fact]
    public void AcceptsCenteredQuestionTitleAboveConfirm()
    {
        var confirm = Line("确认", 1020, 590, 80, 30);
        var lines = new[]
        {
            Line("是否要刷新商品？", 700, 370, 210, 30),
            confirm
        };

        Assert.True(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }

    [Fact]
    public void AcceptsTitleWithoutQuestionMarkWhenItAsksWhether()
    {
        var confirm = Line("确认", 1020, 590, 80, 30);
        var lines = new[]
        {
            Line("是否需要消耗金币刷新", 690, 368, 230, 32),
            confirm
        };

        Assert.True(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }

    [Fact]
    public void RejectsWhenOnlyConfirmIsPresent()
    {
        var confirm = Line("确认", 1020, 590, 80, 30);

        Assert.False(ChaosModeTask.LooksLikeModalConfirmTitle([confirm], confirm, FrameWidth, FrameHeight));
    }

    [Fact]
    public void RejectsTitleThatIsNotCentered()
    {
        var confirm = Line("确认", 1020, 590, 80, 30);
        var lines = new[]
        {
            Line("是否要刷新商品？", 40, 370, 210, 30),
            confirm
        };

        Assert.False(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }

    [Fact]
    public void RejectsFooterConfirmEvenWithQuestionTitle()
    {
        var confirm = Line("确认", 1450, 850, 60, 30);
        var lines = new[]
        {
            Line("是否要刷新商品？", 700, 370, 210, 30),
            confirm
        };

        Assert.False(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }

    [Fact]
    public void RejectsTitleBelowTheConfirmButton()
    {
        var confirm = Line("确认", 1020, 360, 80, 30);
        var lines = new[]
        {
            Line("是否要刷新商品？", 700, 590, 210, 30),
            confirm
        };

        Assert.False(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }

    [Fact]
    public void RejectsShortQuestionFragments()
    {
        var confirm = Line("确认", 1020, 590, 80, 30);
        var lines = new[]
        {
            Line("？", 800, 380, 20, 30),
            confirm
        };

        Assert.False(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }

    [Theory]
    [InlineData("是否要放弃本次探索？")]
    [InlineData("是否要离开卡厄思梦境？")]
    [InlineData("是否要退出当前关卡？")]
    [InlineData("是否要删除这张卡牌？")]
    public void RejectsDestructiveModalTitles(string title)
    {
        var confirm = Line("确认", 1020, 590, 80, 30);
        var lines = new[]
        {
            Line(title, 700, 370, 210, 30),
            confirm
        };

        Assert.False(ChaosModeTask.LooksLikeModalConfirmTitle(lines, confirm, FrameWidth, FrameHeight));
    }
}
