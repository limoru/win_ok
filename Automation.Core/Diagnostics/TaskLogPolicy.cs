namespace Automation.Core.Diagnostics;

public static class TaskLogPolicy
{
    /// <summary>
    /// Tags that stay out of the main window. "analysis" lines go to their own file
    /// (logs/analysis.log) and are high volume, so they must not flood the UI.
    /// "route-sample" is one JSON line per click (logs/route-samples.jsonl).
    /// "archive-record" is one JSON line per 「存储数据收集完成」 visit (logs\archives).
    /// </summary>
    public static bool ShouldShowInMainWindow(string? tag)
        => tag is not ("debug" or "activity" or "performance" or "branch" or "branch-summary" or "analysis" or "route-sample" or BranchCollectFormat.LogTag or ArchiveRecordFiles.LogTag);

    /// <summary>
    /// 是否写进 technical.log。"analysis" 只写 analysis.log；"collect"（分支预测数据采集，
    /// 每帧一行、带整页 OCR 文字）只写 logs\collect\collect-yyyyMMdd.jsonl，写进 technical.log
    /// 会让它成倍变大；"archive-record"（存档记录）只写 logs\archives\archives-yyyyMMdd.jsonl。
    /// </summary>
    public static bool ShouldWriteTechnicalLog(string? tag)
        => tag is not ("analysis" or BranchCollectFormat.LogTag or ArchiveRecordFiles.LogTag);
}
