namespace Kes.Tasks;

/// <summary>新地图「不朽的假说」用到的跨帧状态。</summary>
public sealed partial class ChaosRunState
{
    /// <summary>
    /// Python <c>task._special_marker_clicked_at</c>：上次点特殊标记的时间，1.5 秒内不再找也不再点。
    /// Python 里它挂在 task 上、不在 node_status 里，层/局重置都不清它，所以 ResetLayer/ResetMission 保留。
    /// </summary>
    public DateTimeOffset SpecialMarkerClickedAt { get; set; }

    /// <summary>
    /// C# 新增：最近一次在卡牌闪光页点「再次闪光」（免费或付费）的时间。只在这之后的一小段时间里，
    /// flash-again-confirm 才认右下角的橙色确认模板（避免误点其他弹窗的确认）。
    /// </summary>
    public DateTimeOffset FlashAgainClickedAt { get; set; }

    /// <summary>
    /// C# 新增：当前这次派遣支援页上，左/中/右三列各自已经点过几次「重新搜索」。
    /// 点确认（选完）时清零；计数文字读不出时也靠它停止对已用完的按钮反复点击。
    /// </summary>
    public List<int> DispatchResearchClicks { get; } = [0, 0, 0];

    public int GetDispatchResearchClicks(int column)
        => column >= 0 && column < DispatchResearchClicks.Count ? DispatchResearchClicks[column] : 0;

    public void IncrementDispatchResearchClicks(int column)
    {
        if (column < 0)
        {
            return;
        }

        while (DispatchResearchClicks.Count <= column)
        {
            DispatchResearchClicks.Add(0);
        }

        DispatchResearchClicks[column]++;
    }

    public void ResetDispatchResearchClicks()
    {
        DispatchResearchClicks.Clear();
        DispatchResearchClicks.AddRange([0, 0, 0]);
    }

    private void ResetImmortalHypothesisState()
    {
        SpecialMarkerClickedAt = default;
        FlashAgainClickedAt = default;
        ResetDispatchResearchClicks();
    }
}
