namespace Kes.Tasks;

public sealed partial class ChaosModeTask
{
    // 合并 B1（装备页）与 F1a（商店）：Python handle_equipment 购买页 (utils.py:3226-3231)
    // 把刚在德朗商店点开的商品记为本页已检查，商店之后不再点开这件。
    static partial void OnEquipmentPurchasePageOpened(ChaosModePage page)
        => page.State.MarkShopPendingItemInspected();
}
