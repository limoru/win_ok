using Automation.Core.Dispatching;
using Automation.Core.Runtime;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>奖励与获得 routes.</summary>
    [ChaosFeatureRoutes("奖励与获得")]
    private static FrameRoute<ChaosModePage>[] RewardFeatureRoutes() =>
    [
        Route("card-reward", 320, IsCardRewardPage, HandleCardRewardAsync),
        Route("select-card", 121, IsSelectCardPage, HandleSelectCardAsync),
        Route("card-assign", 55,
                page => HasContainedTextAtPoint(page, 0.863, 0.133, "请选择要接受卡牌的主战员"),
                HandleCardAssignAsync,
                allowFallbackWhenUnhandled: false),
        Route("obtain-reward", 390,
                // CleanMatch tolerates the counted badge ("获得3") that appears when several
                // rewards are pending, so exact matching stays sufficient here.
                page => HasTextAtPoint(page, 0.924, 0.922, "获得"),
                HandleObtainRewardAsync,
                actionRetryAfterFrames: GetActionRetryAfterFrames)
    ];
}
