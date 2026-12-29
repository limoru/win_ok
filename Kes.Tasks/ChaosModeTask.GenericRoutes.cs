using Automation.Core.Dispatching;
using Automation.Core.Runtime;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>通用操作 routes.</summary>
    [ChaosFeatureRoutes("通用操作")]
    private static FrameRoute<ChaosModePage>[] GenericFeatureRoutes() =>
    [
        // 批次 W2：商店入口过渡期间不点「关闭」（与 leave、skip 一样，见 IsShopEntryTransitionPending）。
        Route("close-button", 120,
                page => !IsShopEntryTransitionPending(page)
                        && HasTextAtPoint(page, 0.512, 0.929, "关闭"),
                HandleCloseButtonAsync),
        Route("skip", 490,
                ShouldHandleGenericSkipPage,
                HandleSkipAsync,
                expectsCenterConfirmation: true),
        Route("shop", 100, IsShopPage, HandleShopAsync),
        Route("flash", 150,
                page => HasExactGameTextAtPoint(page, 0.945, 0.918, "闪光"),
                HandleFlashAsync),
        Route("remove", 125,
                page => HasTextAtPoint(page, 0.945, 0.918, "移除"),
                HandleRemoveAsync,
                allowFallbackWhenUnhandled: true)
    ];
}
