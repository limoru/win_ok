namespace Automation.Vision.Onnx;

/// <summary>
/// Tunables for the ONNX OCR runtime. Every value can be overridden through an
/// environment variable so a configuration can be A/B tested without a rebuild.
/// </summary>
internal static class OcrRuntimeOptions
{
    /// <summary>
    /// ONNX intra-op thread count: half the logical processors (about one thread per physical
    /// core on SMT machines), between 2 and 4. Override with KES_OCR_THREADS.
    ///
    /// Measured on an i5-12500T (6 cores / 12 threads), Release build, full-frame OCR of the
    /// FrameBus test screenshots (flash-effect-selection / main-member-flash-confirm-inactive /
    /// remove-card-selection, mean of 2 passes x 3 runs, ms): threads=2 703/279/1110,
    /// threads=3 726/252/1034, threads=4 701/284/1096, threads=6 882/302/1150,
    /// threads=8 1170/631/1764, threads=10 (the previous ProcessorCount-2 default)
    /// 1646/717/2105. More threads than physical cores more than doubled the time (the
    /// recognizer runs one small model call per text line, which does not scale), so the
    /// default is capped at 4.
    /// </summary>
    public static int Threads { get; } = ReadInt(
        "KES_OCR_THREADS",
        Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
        1,
        32);

    /// <summary>
    /// Batch the per-line recognition calls into a single session run. Kept off by
    /// default: a live A/B on the shop page measured ~29.6 ms/line batched vs ~25.4
    /// ms/line unbatched, i.e. the cost is model compute per line, not call overhead.
    /// Enable with KES_OCR_BATCH=1 to re-evaluate after the ROI work lands.
    /// </summary>
    public static bool BatchingEnabled { get; } = ReadFlag("KES_OCR_BATCH", false);

    /// <summary>Maximum lines per batched recognition call.</summary>
    public static int BatchSize { get; } = ReadInt("KES_OCR_BATCH_SIZE", 8, 1, 32);

    /// <summary>Long-side limit for the detection model input.</summary>
    public static int DetectSideLength { get; } = ReadInt("KES_OCR_DET_SIDE", 960, 320, 1920);

    public static string Describe()
        => $"threads={Threads} batch={(BatchingEnabled ? BatchSize : 0)} detSide={DetectSideLength} ep={OcrExecutionProvider.Status}";

    private static int ReadInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;
    }

    private static bool ReadFlag(string name, bool fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "on" or "yes" => true,
            "0" or "false" or "off" or "no" => false,
            _ => fallback
        };
    }
}
