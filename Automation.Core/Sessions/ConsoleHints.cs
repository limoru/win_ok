namespace Automation.Core.Sessions;

/// <summary>主窗口的空状态标题和说明（捕获页窗口列表为空时显示）。</summary>
public sealed record ConsoleEmptyState(string Title, string Hint);

/// <summary>
/// 主窗口按钮提示和空状态文字。按钮禁用时 ToolTip 说明原因和下一步；空状态说明为什么是空的、该做什么。
/// 会话由程序检测到游戏窗口后自动添加，所以「没有会话」的下一步是打开游戏窗口。
/// </summary>
public static class ConsoleHints
{
    public static string StartAllHint(int sessionCount)
        => sessionCount <= 0
            ? "还没有会话：打开游戏窗口后会自动添加会话，之后才能启动。"
            : $"启动全部 {sessionCount} 个会话。";

    public static string PauseAllHint(int sessionCount)
        => sessionCount <= 0
            ? "还没有会话，没有可暂停的任务。"
            : $"暂停全部 {sessionCount} 个会话。";

    /// <param name="discoveredCount">检测到的游戏窗口总数（不受分类和搜索过滤）。</param>
    /// <param name="profileLabel">捕获页当前分类（「全部」「PC 版」「模拟器」）。</param>
    /// <param name="searchText">搜索框内容。</param>
    public static ConsoleEmptyState TargetListEmpty(int discoveredCount, string profileLabel, string? searchText)
    {
        var query = searchText?.Trim() ?? string.Empty;
        if (query.Length > 0)
        {
            return new ConsoleEmptyState(
                $"没有匹配「{query}」的窗口",
                discoveredCount > 0
                    ? $"共检测到 {discoveredCount} 个游戏窗口，清空搜索框可显示全部。"
                    : "还没有检测到游戏窗口，清空搜索框后打开游戏即可。");
        }

        if (discoveredCount <= 0)
        {
            return new ConsoleEmptyState(
                "未检测到游戏窗口",
                "打开《卡厄思梦境》PC 版后，窗口会自动出现在这里，并自动添加会话。");
        }

        return new ConsoleEmptyState(
            $"「{profileLabel}」下没有窗口",
            $"共检测到 {discoveredCount} 个游戏窗口，切换到「全部」查看。");
    }
}
