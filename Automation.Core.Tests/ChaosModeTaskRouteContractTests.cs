using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ChaosModeTaskRouteContractTests
{
    [Fact]
    public void FallbackBlockingRoutesMustRemainExplicitlyReviewed()
    {
        var contracts = ChaosModeTask
            .GetFrameRouteFallbackContracts()
            .ToDictionary(route => route.Id, route => route.AllowFallbackWhenUnhandled, StringComparer.Ordinal);

        Assert.True(contracts["rest"]);

        var blockingRoutes = contracts
            .Where(pair => !pair.Value)
            .Select(pair => pair.Key)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["card-assign", "close-page", "equipment", "vault-interior-action"],
            blockingRoutes);
    }

    [Fact]
    public void FeatureContributedRoutesAreDiscoveredByReflection()
    {
        // Routes registered through [ChaosFeatureRoutes] must reach the router even though they
        // live in their own partial files and are collected by reflection.
        var ids = ChaosModeTask
            .GetFrameRouteFallbackContracts()
            .Select(route => route.Id)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("snow-season", ids);
        Assert.Contains("vault-interior-action", ids);
        Assert.Contains("copy-member", ids);
        Assert.Contains("copy-card-choice", ids);
    }

    [Fact]
    public void RoutePrioritiesAreUniqueSoNoTwoRoutesCompete()
    {
        // Two routes with the same priority race each other and the winner depends on the id
        // sort — that is how a page got handled by the wrong flow (装备判定抢走重新闪光页).
        var routes = ChaosModeTask.GetFrameRoutePriorities();
        var ids = routes.Select(route => route.Id).ToArray();
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());

        var collisions = routes
            .GroupBy(route => route.Priority)
            .Where(group => group.Count() > 1)
            .Select(group => $"优先级 {group.Key}: {string.Join("、", group.Select(r => r.Id))}")
            .ToArray();
        Assert.Empty(collisions);
    }
}
