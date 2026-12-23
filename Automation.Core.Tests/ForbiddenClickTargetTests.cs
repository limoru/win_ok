using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// The camp screen has a 训练 button that is either greyed out («无法使用») or opens a training
/// page no route recognises. Clicking it wastes the turn and leaves the bot flailing on an
/// unknown selection screen, so a click landing on such a label is refused outright.
/// </summary>
public sealed class ForbiddenClickTargetTests
{
    [Theory]
    [InlineData("训练")]
    [InlineData("训练 无法使用")]
    [InlineData("无法使用")]
    [InlineData("無法使用")]
    [InlineData(" 训练 ")]
    public void TrainingAndDisabledLabelsAreForbidden(string text)
    {
        Assert.True(ChaosModeTask.IsForbiddenClickTargetText(text));
    }

    [Theory]
    [InlineData("休息")]
    [InlineData("免费")]
    [InlineData("冥想")]
    [InlineData("离开")]
    [InlineData("德朗商店")]
    [InlineData("移除卡牌")]
    [InlineData("确认")]
    [InlineData("")]
    [InlineData(null)]
    public void OrdinaryLabelsStayClickable(string? text)
    {
        Assert.False(ChaosModeTask.IsForbiddenClickTargetText(text));
    }
}
