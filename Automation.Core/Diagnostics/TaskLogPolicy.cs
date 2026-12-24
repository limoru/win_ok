namespace Automation.Core.Diagnostics;

public static class TaskLogPolicy
{
    /// <summary>
    /// Tags that stay out of the main window. "analysis" lines go to their own file
    /// (logs/analysis.log) and are high volume, so they must not flood the UI.
    /// </summary>
    public static bool ShouldShowInMainWindow(string? tag)
        => tag is not ("debug" or "activity" or "performance" or "branch" or "branch-summary" or "analysis");
}
