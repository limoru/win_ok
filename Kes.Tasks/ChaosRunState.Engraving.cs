namespace Kes.Tasks;

/// <summary>
/// 装备刻印（批次 B2b）的单局状态，对应 Python node_status 里的
/// first_layer_engraving_check、shop_opened_has_engraving、shop_engraving_rejected_names、
/// pro_mode_escape_checked / pro_mode_review_paused / pro_mode_check_action / pro_mode_exit_clicks / pro_mode_exit_clicked_at。
/// Python reset_layer_status / reset_mission_status 都不保留这些键（utils.py:6287），所以 ResetAll 一并清零，
/// ResetLayer / ResetMission 不放回。
/// </summary>
public sealed partial class ChaosRunState
{
    /// <summary>Python node_status["first_layer_engraving_check"]：""（未判定）/ "passed" / "failed"。</summary>
    public string FirstLayerEngravingCheck { get; set; } = string.Empty;

    /// <summary>
    /// Python node_status["shop_opened_has_engraving"]：刚点开的货架商品有没有刻印角标；
    /// 没开「刷装备刻印」时为 null（未知）。购买装备页面用它区分「没有刻印」与「自带非目标刻印」。
    /// </summary>
    public bool? ShopOpenedHasEngraving { get; set; }

    /// <summary>Python node_status["shop_engraving_rejected_names"]：本次货架周期内判定不满足刻印进展的装备（名称已归一化）。</summary>
    public HashSet<string> ShopEngravingRejectedNames { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>Python node_status["pro_mode_escape_checked"]：已判定过的检查点名（空 = 还没判定）。</summary>
    public string ProModeEscapeChecked { get; set; } = string.Empty;

    /// <summary>Python node_status["pro_mode_review_paused"]：已暂停等人工的检查点名。</summary>
    public string ProModeReviewPaused { get; set; } = string.Empty;

    /// <summary>Python node_status["pro_mode_check_action"]。</summary>
    public ChaosProModeCheckPointAction ProModeCheckAction { get; set; }

    /// <summary>Python node_status["pro_mode_exit_clicks"]：已点「退出」的次数（含第一次）。</summary>
    public int ProModeExitClicks { get; set; }

    /// <summary>Python node_status["pro_mode_exit_clicked_at"]：上次点「退出」的时间（C# 用帧拍摄时间）。</summary>
    public DateTimeOffset ProModeExitClickedAt { get; set; }

    /// <summary>Python _clear_shop_engraving_rejected：货架刷新后清空刻印拒绝记录。</summary>
    public void ClearShopEngravingRejected()
        => ShopEngravingRejectedNames = new HashSet<string>(StringComparer.Ordinal);

    private void ResetEngravingState()
    {
        FirstLayerEngravingCheck = string.Empty;
        ShopOpenedHasEngraving = null;
        ClearShopEngravingRejected();
        ProModeEscapeChecked = string.Empty;
        ProModeReviewPaused = string.Empty;
        ProModeCheckAction = ChaosProModeCheckPointAction.None;
        ProModeExitClicks = 0;
        ProModeExitClickedAt = default;
    }
}
