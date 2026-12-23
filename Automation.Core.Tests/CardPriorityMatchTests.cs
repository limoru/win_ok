using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Card priority matching reads the configuration as: whitespace separates tokens, each token is
/// a contiguous run that must appear whole inside the OCR name, and a single character is never
/// evidence.
///
/// Live failure this prevents: OCR returned the fragment "之" and it matched the configured
/// entry "水之伞" through plain containment, so a card the user never listed was destroyed.
/// </summary>
public sealed class CardPriorityMatchTests
{
    [Theory]
    [InlineData("水之伞", "水之伞")]          // exact read
    [InlineData("水之伞+", "水之伞")]         // OCR appended noise
    [InlineData("水之伞 强化", "水之伞")]     // suffix noise
    [InlineData("展开极光", "展开极光 200%")] // name token + condition token
    [InlineData("明灭剑", "明灭剑 闪击")]
    public void WholeTokensInsideTheReadMatch(string cardName, string target)
    {
        Assert.True(ChaosShopLogic.MatchesPriorityName(cardName, target));
    }

    [Theory]
    [InlineData("之", "水之伞")]           // single-character fragment — the live failure
    [InlineData("伞", "水之伞")]
    [InlineData("水", "水之伞")]
    [InlineData("剑", "明灭剑")]
    [InlineData("水之", "水之伞")]         // truncated read must not match a longer token
    [InlineData("明灭", "明灭剑刃破晓")]
    [InlineData("展开极光", "展开极光200%")] // no space: one indivisible token
    [InlineData("斩念", "入鞘")]           // unrelated
    [InlineData("", "水之伞")]
    [InlineData("水之伞", "")]
    public void FragmentsAndUnrelatedNamesDoNotMatch(string cardName, string target)
    {
        Assert.False(ChaosShopLogic.MatchesPriorityName(cardName, target));
    }

    [Fact]
    public void SingleCharacterPriorityEntriesAreIgnored()
    {
        Assert.False(ChaosShopLogic.MatchesPriorityName("水之伞", "之"));
    }

    [Fact]
    public void AnyTokenInsideAMultiTokenEntryCanMatch()
    {
        Assert.True(ChaosShopLogic.MatchesPriorityName(
            "剑鸣九霄",
            "剑鸣九霄 随机发动一张明"));
    }
}
