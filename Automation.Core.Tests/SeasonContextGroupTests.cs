using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Selecting a season must never hide the equipment slots.
///
/// Recorded constraint: 刻印与装备互斥 — once the galaxy-song season actually supports
/// engraving it must replace the equipment group instead of sitting next to it. The
/// current expectation (both groups) pins today's state on purpose: implementing the
/// swap must update <see cref="GalaxySongSeasonKeepsEquipmentUntilTheEngravingSwapExists"/>
/// explicitly rather than silently changing behaviour.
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
    public void GalaxySongSeasonKeepsEquipmentUntilTheEngravingSwapExists()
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
