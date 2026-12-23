using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Event options that trigger an irreversible follow-up must never be re-clicked by the
/// "page did not change" retry. The "放过士兵移除1张所选卡牌" event queues one card removal per
/// activation, and a retry destroyed a second card.
/// </summary>
public sealed class IrreversibleEventOptionTests
{
    [Theory]
    [InlineData("放过士兵移除1张所选卡牌")]
    [InlineData("甘受玷污强制获得咒术卡牌[赞美的试炼]，选中主战员闪光1次")]
    [InlineData("处决士兵选中主战员闪光1次，生命值减少20%")]
    [InlineData("删除一张卡牌")]
    [InlineData("所有主战员压力增加3")]
    [InlineData("信用点减少100")]
    public void IrreversibleOptionsAreFlagged(string description)
    {
        Assert.True(ChaosModeTask.IsIrreversibleEventOption(description));
    }

    [Theory]
    [InlineData("献上赞美信用点增加100，普通战斗3次期间异形生命值变为1")]
    [InlineData("接受恩宠获得装备[时间调节器]")]
    [InlineData("接受祝福最大生命值增加20%")]
    [InlineData("沉默发生事件[另一个正确答案]")]
    [InlineData("")]
    [InlineData(null)]
    public void IdempotentOrUnknownOptionsAreNotFlagged(string? description)
    {
        Assert.False(ChaosModeTask.IsIrreversibleEventOption(description));
    }
}
