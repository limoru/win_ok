using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>卡名容错（用户 2026-12-30）：4 个字以上的配置名允许 OCR 正好错一个字（只算替换）。</summary>
public sealed class ChaosCardNameFuzzyTests
{
    [Theory]
    [InlineData("朱牌复制", "卡牌复制", true)]
    [InlineData("一缕光芝", "一缕光芒", true)]
    [InlineData("主厨的御用肋手", "主厨的御用助手", true)]
    [InlineData("一缕光芒", "一缕光芒", true)] // 精确匹配照旧
    [InlineData("缕光芒", "一缕光芒", false)] // 少一个字不算（只容替换）
    [InlineData("剑雨感", "剑雨感应", false)]
    [InlineData("朱牌复刻", "卡牌复制", false)] // 错两个字不算
    [InlineData("剑幕", "剑光", false)] // 短卡名不容错
    [InlineData("水之企", "水之伞", false)] // 3 个字也不容错
    public void OneWrongCharacterIsToleratedForNamesOfFourOrMore(string ocrName, string configured, bool expected)
        => Assert.Equal(expected, ChaosShopLogic.MatchesPriorityName(ocrName, configured));

    [Fact]
    public void ExactMatchesWinOverFuzzyOnesInTheCardPriorityList()
    {
        Assert.Equal("一缕光芒", ChaosShopLogic.MatchCardPriority("一缕光芒", ["一缕光辉", "一缕光芒"]));
        Assert.Equal("主厨的御用助手", ChaosShopLogic.MatchCardPriority("主厨的御用肋手", ["采摘时刻", "主厨的御用助手"]));
        Assert.Null(ChaosShopLogic.MatchCardPriority("剑幕", ["剑光"]));
    }

    /// <summary>
    /// 只差一个字的另一个真名不算容错命中（2026-12-30 词典核对：黑云剑一式 / 黑云剑三式 等 12 对；
    /// 实机读到过的 循环之刃 / 致命射击 不在词典里，补在名单里）。
    /// </summary>
    [Theory]
    [InlineData("黑云剑一式", "黑云剑三式")]
    [InlineData("黑云奥义：残", "黑云奥义：灭")]
    [InlineData("恶木枝桠", "神木枝桠")]
    [InlineData("循环之刃", "循环之环")]
    [InlineData("致命射击", "致命一击")]
    public void AnotherRealNameOneCharacterAwayIsNotAFuzzyMatch(string ocrName, string configured)
    {
        Assert.False(ChaosShopLogic.MatchesPriorityName(ocrName, configured));
        Assert.Null(ChaosShopLogic.MatchCardPriority(ocrName, [configured]));
    }

    [Fact]
    public void AMisreadThatIsNotARealNameStillMatchesTheConfusableTarget()
    {
        // 「黑云剑三弍」不是词典里的名字：仍按「黑云剑三式」读错一个字处理。
        Assert.True(ChaosShopLogic.MatchesPriorityName("黑云剑三弍", "黑云剑三式"));
        Assert.Contains("黑云剑一式", ChaosKnownNames.All);
        Assert.Contains("神木枝桠", ChaosKnownNames.All);
    }
}
