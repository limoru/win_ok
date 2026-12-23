using Automation.Core.Dispatching;
using Automation.Core.Runtime;

namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    /// <summary>Copy-card feature routes (member picker + card picker).</summary>
    [ChaosFeatureRoutes("复制卡牌")]
    private static FrameRoute<ChaosModePage>[] CopyCardFeatureRoutes() =>
    [
        Route("copy-member", 51,
                IsCopyMemberPage,
                HandleCopyMemberAsync,
                featureId: ChaosFeatureFlags.CopyCard,
                useActionBoundary: false),
        Route("copy-card-choice", 330,
                IsCopyCardChoicePage,
                HandleCopyCardChoiceAsync,
                featureId: ChaosFeatureFlags.CopyCard)
    ];
}
