namespace Automation.Core.Vision;

/// <summary>
/// Timing and shape information for the most recent OCR call. Used by the frame
/// loop to decide whether the cost is dominated by detection or recognition.
/// </summary>
public sealed record OcrCallStats(
    double DetectMs,
    int BoxCount,
    double RecognizeMs,
    int LineCount,
    bool Batched,
    double TotalMs)
{
    public static OcrCallStats Empty { get; } = new(0, 0, 0, 0, false, 0);
}

/// <summary>
/// Optional diagnostics surface implemented by OCR engines. Kept separate from
/// <see cref="IOcrProvider"/> so tests and fake providers stay simple.
/// </summary>
public interface IOcrDiagnosticsProvider
{
    /// <summary>Human readable runtime configuration, e.g. "threads=10 batch=8".</summary>
    string RuntimeConfiguration { get; }

    /// <summary>Statistics for the last completed OCR call.</summary>
    OcrCallStats LastCall { get; }
}
