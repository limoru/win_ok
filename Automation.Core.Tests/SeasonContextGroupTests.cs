using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Selecting a season must never hide the equipment slots. 刷装备刻印 reads its target
/// names from 装备1/2/3号位优先级, so the engraving group sits next to the equipment group.
/// </summary>
public sealed class SeasonContextGroupTests
{
    [Theory]
    [InlineData(ChaosModeConfigSchema.NoSeasonContent)]
    [InlineData(ChaosModeConfigSchema.SongInGalaxySeason)]
    [InlineData(ChaosModeConfigSchema.BrokenLightAndClawSeason)]
    [InlineData(ChaosModeConfigSchema.SnowboundPromiseSeason)]
    [InlineData("未知赛季")]
    [InlineData("")]
    [InlineData(null)]
    public void EquipmentGroupIsVisibleForEverySeason(string? season)
    {
        var groups = ChaosModeConfigSchema.SeasonContextGroupNames(season);

        Assert.Equal(ChaosModeConfigSchema.EquipmentGroupName, groups[0]);
    }

    [Fact]
    public void SnowboundPromiseAddsItsOwnGroupAfterEquipment()
    {
        var groups = ChaosModeConfigSchema.SeasonContextGroupNames(
            ChaosModeConfigSchema.SnowboundPromiseSeason);

        Assert.Equal(
            [ChaosModeConfigSchema.EquipmentGroupName, ChaosModeConfigSchema.SnowboundPromiseGroupName],
            groups);
    }

    [Fact]
    public void BrokenLightAndClawAddsItsOwnGroupAfterEquipment()
    {
        var groups = ChaosModeConfigSchema.SeasonContextGroupNames(
            ChaosModeConfigSchema.BrokenLightAndClawSeason);

        Assert.Equal(
            [ChaosModeConfigSchema.EquipmentGroupName, ChaosModeConfigSchema.BrokenLightAndClawGroupName],
            groups);
    }

    [Fact]
    public void GalaxySongSeasonShowsEngravingNextToEquipment()
    {
        var groups = ChaosModeConfigSchema.SeasonContextGroupNames(
            ChaosModeConfigSchema.SongInGalaxySeason);

        Assert.Equal(
            [ChaosModeConfigSchema.EquipmentGroupName, ChaosModeConfigSchema.EngravingGroupName],
            groups);
    }

    [Fact]
    public void NoSeasonContentShowsOnlyEquipment()
    {
        var groups = ChaosModeConfigSchema.SeasonContextGroupNames(
            ChaosModeConfigSchema.NoSeasonContent);

        Assert.Equal([ChaosModeConfigSchema.EquipmentGroupName], groups);
    }
}
