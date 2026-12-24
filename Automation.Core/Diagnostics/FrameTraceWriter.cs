using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automation.Core.Diagnostics;

/// <summary>
/// How much the screen moved since the previously measured frame of a session.
/// All values are mean absolute luminance differences on a 64x36 signature.
/// </summary>
public sealed record FrameChange(
    double Full,
    double Center,
    double BottomRight,
    double Top,
    double IntervalMs)
{
    public static FrameChange None { get; } = new(double.NaN, double.NaN, double.NaN, double.NaN, 0);
}

/// <summary>
/// One processed frame. Captured for settle/change analysis: how much the screen
/// moved since the previously processed frame, and where the time went.
/// </summary>
public sealed record FrameTraceSample
{
    public required string SessionId { get; init; }
    public required long FrameSequence { get; init; }
    public required DateTimeOffset CapturedAt { get; init; }
    public DateTimeOffset ObservedAt { get; init; } = DateTimeOffset.Now;

    /// <summary>Wall-clock gap since the previously processed frame of this session.</summary>
    public double IntervalMs { get; init; }
    public double FrameAgeMs { get; init; }
    public double FrameWaitMs { get; init; }

    public double OcrMs { get; init; }
    public double DetectMs { get; init; }
    public double RecognizeMs { get; init; }
    public int BoxCount { get; init; }
    public int LineCount { get; init; }
    public bool OcrBatched { get; init; }

    public double RouteMs { get; init; }
    public string Route { get; init; } = "none";
    public string Consumer { get; init; } = string.Empty;
    public string Publish { get; init; } = string.Empty;

    public int TextLength { get; init; }
    public double TextScore { get; init; }

    public double MaeFull { get; init; }
    public double MaeCenter { get; init; }
    public double MaeBottomRight { get; init; }
    public double MaeTop { get; init; }
}

/// <summary>
/// Opt-in JSONL trace of processed frames plus the always-on change measurement used
/// to calibrate settle detection. Enabled with <c>KES_FRAME_TRACE=1</c> (or a
/// directory path); when disabled only the cheap signature comparison runs.
/// </summary>
public static class FrameTraceWriter
{
    private const string EnvironmentVariable = "KES_FRAME_TRACE";
    private static readonly object Gate = new();
    private static readonly Dictionary<string, SessionState> Sessions = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly string? DirectoryOverride = ResolveDirectory();

    public static bool IsEnabled { get; } = Environment.GetEnvironmentVariable(EnvironmentVariable)
        is { Length: > 0 } value && value.Trim() is not ("0" or "false" or "off" or "no");

    public static string Describe()
        => IsEnabled ? $"enabled dir={DirectoryOverride ?? DefaultDirectory()}" : "disabled";

    /// <summary>
    /// Compare the signature with the previous one for this session and remember it.
    /// Always cheap (a few thousand byte comparisons), safe to call on every frame.
    /// </summary>
    public static FrameChange Measure(string sessionId, FrameSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        try
        {
            var now = DateTimeOffset.Now;

            lock (Gate)
            {
                if (!Sessions.TryGetValue(sessionId, out var state))
                {
                    state = new SessionState(PendingPath(sessionId));
                    Sessions[sessionId] = state;
                }

                var previous = state.Signature;
                var intervalMs = state.LastMeasuredAt == default
                    ? 0d
                    : (now - state.LastMeasuredAt).TotalMilliseconds;
                state.Signature = signature;
                state.LastMeasuredAt = now;

                if (previous is null)
                {
                    return FrameChange.None with { IntervalMs = intervalMs };
                }

                return new FrameChange(
                    Round(signature.MeanAbsoluteDifference(previous)),
                    Round(signature.MeanAbsoluteDifference(previous, 0.25, 0.30, 0.75, 0.70)),
                    Round(signature.MeanAbsoluteDifference(previous, 0.62, 0.78, 1.0, 1.0)),
                    Round(signature.MeanAbsoluteDifference(previous, 0.0, 0.0, 1.0, 0.14)),
                    intervalMs);
            }
        }
        catch
        {
            // Diagnostics must never break the automation loop.
            return FrameChange.None;
        }
    }

    public static void Record(FrameTraceSample sample, FrameChange change)
    {
        if (!IsEnabled)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(change);

        var enriched = sample with
        {
            MaeFull = change.Full,
            MaeCenter = change.Center,
            MaeBottomRight = change.BottomRight,
            MaeTop = change.Top
        };

        try
        {
            var directory = DirectoryOverride ?? DefaultDirectory();
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"frame-trace-{Sanitize(sample.SessionId)}.jsonl");
            var line = JsonSerializer.Serialize(enriched, JsonOptions);
            lock (Gate)
            {
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch
        {
            // Diagnostics must never break the automation loop.
        }
    }

    public static void ResetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (Gate)
        {
            Sessions.Remove(sessionId);
        }
    }

    private static string PendingPath(string sessionId)
        => Path.Combine(DirectoryOverride ?? DefaultDirectory(), $"frame-trace-{Sanitize(sessionId)}.jsonl");

    private static string DefaultDirectory()
        => Path.Combine(AppContext.BaseDirectory, "logs");

    private static string? ResolveDirectory()
    {
        var raw = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw)
            || raw.Trim() is "0" or "false" or "off" or "no" or "1" or "true" or "on" or "yes")
        {
            return null;
        }

        return raw.Trim();
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static double Round(double value)
        => double.IsNaN(value) ? double.NaN : Math.Round(value, 3);

    private sealed class SessionState(string path)
    {
        public string Path { get; } = path;
        public FrameSignature? Signature { get; set; }
        public DateTimeOffset LastMeasuredAt { get; set; }
    }
}
