namespace Kes.Tasks;

/// <summary>
/// 德朗商店货架状态，对应 Python 挂在 task 上的 <c>_shop_page_sig</c>、<c>_shop_inspected_items</c>、
/// <c>_shop_click_attempts</c>、<c>_shop_pending_item</c>（utils.py:5599-5612、5751-5755）。
/// 商品键用 <see cref="ShopItemKey"/>（序号|名称），对应 Python 的 (index, item_name) 元组。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>上一次看到的货架签名（Python <c>_shop_page_sig</c>）；null = 还没有或刚刷新过。</summary>
    public List<string>? ShopPageSignature { get; set; }

    /// <summary>本页已检查并跳过的装备（Python <c>_shop_inspected_items</c>）。</summary>
    public HashSet<string> ShopInspectedItems { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>本页每件装备被点开的次数（Python <c>_shop_click_attempts</c>），≥ 2 次后不再点。</summary>
    public Dictionary<string, int> ShopClickAttempts { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 刚点开的货架装备（Python <c>_shop_pending_item</c>）。#19 购买装备页面
    /// （Python handle_equipment, utils.py:3226）调用 <see cref="MarkShopPendingItemInspected"/> 把它记为本页已检查。
    /// </summary>
    public string? ShopPendingItem { get; set; }

    public static string ShopItemKey(int index, string name) => $"{index}|{name}";

    /// <summary>Python utils.py:5607-5610：货架换了，重置本页记录并保存新签名。</summary>
    public void ResetShopShelf(IReadOnlyList<string> signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ShopPageSignature = [.. signature];
        ShopInspectedItems = new HashSet<string>(StringComparer.Ordinal);
        ShopClickAttempts = new Dictionary<string, int>(StringComparer.Ordinal);
        ShopPendingItem = null;
    }

    /// <summary>Python 免费/付费刷新后 (utils.py:5797、5951)：清空本页已检查的装备和货架签名。</summary>
    public void ResetShopShelfAfterRefresh()
    {
        ShopInspectedItems = new HashSet<string>(StringComparer.Ordinal);
        ShopPageSignature = null;
    }

    /// <summary>Python handle_equipment 购买页 (utils.py:3226-3231)：把刚点开的商品记为本页已检查。</summary>
    public void MarkShopPendingItemInspected()
    {
        if (ShopPendingItem is null)
        {
            return;
        }

        ShopInspectedItems.Add(ShopPendingItem);
        ShopPendingItem = null;
    }

    /// <summary>ResetAll 用：全部清空（新实例，ResetLayer 保留的引用不受影响）。</summary>
    private void ResetShopShelfState()
    {
        ShopPageSignature = null;
        ShopInspectedItems = new HashSet<string>(StringComparer.Ordinal);
        ShopClickAttempts = new Dictionary<string, int>(StringComparer.Ordinal);
        ShopPendingItem = null;
    }

    private (List<string>? Signature, HashSet<string> Inspected, Dictionary<string, int> Attempts, string? Pending)
        CaptureShopShelfState()
        => (ShopPageSignature, ShopInspectedItems, ShopClickAttempts, ShopPendingItem);

    /// <summary>ResetLayer 用：Python reset_layer_status 不碰货架记录，原样放回。</summary>
    private void RestoreShopShelfState(
        (List<string>? Signature, HashSet<string> Inspected, Dictionary<string, int> Attempts, string? Pending) kept)
    {
        ShopPageSignature = kept.Signature;
        ShopInspectedItems = kept.Inspected;
        ShopClickAttempts = kept.Attempts;
        ShopPendingItem = kept.Pending;
    }
}
