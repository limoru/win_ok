namespace Automation.Vision.Onnx;

/// <summary>
/// Tunables for the ONNX OCR runtime. Every value can be overridden through an
/// environment variable so a configuration can be A/B tested without a rebuild.
/// </summary>
internal static class OcrRuntimeOptions
{
    /// <summary>
    /// ONNX intra-op thread count. The previous value was clamped to 4 regardless of
    /// the machine, which left most cores idle during a ~650 ms full-frame OCR.
    /// </summary>
    public static int Threads { get; } = ReadInt(
        "KES_OCR_THREADS",
        Math.Clamp(Environment.ProcessorCount - 2, 2, 12),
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
        => $"threads={Threads} batch={(BatchingEnabled ? BatchSize : 0)} detSide={DetectSideLength} ep=cpu";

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
