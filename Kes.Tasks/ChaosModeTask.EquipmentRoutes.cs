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
                HandleBossEquipmentRewardAsync),
        // Python #81 handle_pending_chaos_equipment_escape：排在 escape（510，Python #79）之后，
        // 菜单打开后先由 escape 点「逃脱」，不会再点一次菜单把它关掉；排在 stage-end-data-details（520，#85）之前。
        Route("pending-chaos-equipment-escape", 515, ShouldHandlePendingChaosEquipmentEscape,
                HandlePendingChaosEquipmentEscapeAsync)
    ];
}
