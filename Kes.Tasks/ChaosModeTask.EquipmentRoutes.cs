using Automation.Core.Dispatching;
using Automation.Core.Runtime;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>装备 routes.</summary>
    [ChaosFeatureRoutes("装备")]
    private static FrameRoute<ChaosModePage>[] EquipmentFeatureRoutes() =>
    [
        Route("equipment", 54, IsEquipmentPage, HandleEquipmentAsync,
                useActionBoundary: false,
                allowFallbackWhenUnhandled: false),
        Route("boss-equipment-reward", 53, IsBossEquipmentRewardPage,
                HandleBossEquipmentRewardAsync)
    ];
}
