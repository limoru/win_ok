using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Vision;

namespace Automation.Core.Diagnostics;

/// <summary>
/// 分支预测数据采集（实机连续运行）的记录格式。每条记录是一行 JSON，<c>k</c> 区分类型
/// （<see cref="RunKind"/> / <see cref="FrameKind"/> / <see cref="ActionKind"/>），<c>v</c> 是格式版本。
/// 任务通过日志通道（tag <see cref="LogTag"/>）发出，界面写到 <c>logs\collect\collect-yyyyMMdd.jsonl</c>。
/// 字段说明见 18-frame-branch-prediction.md「数据采集（实机连续运行）」。
/// </summary>
public static class BranchCollectFormat
{
    public const string LogTag = "collect";
    public const int Version = 1;
    public const string RunKind = "run";
    public const string FrameKind = "frame";
    public const string ActionKind = "action";

    /// <summary>action 记录 <c>raw</c>（原始动作描述）的最大长度。</summary>
    public const int RawActionMaxLength = 120;

    /// <summary>frame 记录以这个前缀开头（<c>k</c> 永远是第一个字段），界面按它数帧记录。</summary>
    public const string FrameRecordPrefix = "{\"k\":\"frame\"";

    private static readonly Regex OcrThreadsPattern = new(@"(?:^|\s)threads=(\d+)", RegexOptions.CultureInvariant);

    /// <summary>ISO-8601，本地时区，精确到毫秒，例如 <c>2026-12-28T14:03:05.123+08:00</c>。</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    /// <summary>像素换算成 0–1 相对坐标，保留 4 位小数。</summary>
    public static double ToRelative(double pixel, int extent)
        => extent <= 0 ? 0 : Math.Round(pixel / extent, 4, MidpointRounding.AwayFromZero);

    public static string TruncateRaw(string? raw)
    {
        var value = raw ?? string.Empty;
        return value.Length <= RawActionMaxLength ? value : value[..RawActionMaxLength];
    }

    /// <summary>从 <c>IOcrDiagnosticsProvider.RuntimeConfiguration</c>（"threads=2 batch=0 ..."）读出线程数。</summary>
    public static int? ParseOcrThreads(string? runtimeConfiguration)
    {
        if (string.IsNullOrWhiteSpace(runtimeConfiguration))
        {
            return null;
        }

        var match = OcrThreadsPattern.Match(runtimeConfiguration);
        return match.Success
               && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var threads)
            ? threads
            : null;
    }
}

/// <summary>frame 记录的 <c>src</c>：这一帧的识别结果从哪来。</summary>
public static class BranchCollectSource
{
    /// <summary>整屏 OCR（包括中心探测未命中后回退的整屏 OCR）。</summary>
    public const string Full = "full";

    /// <summary>画面没变，复用上一帧的整屏识别结果，没有调用 OCR。</summary>
    public const string Reuse = "reuse";

    /// <summary>底部按钮条局部 OCR 命中。</summary>
    public const string ProbeFooter = "probe-footer";

    /// <summary>中心确认弹窗局部 OCR 命中。</summary>
    public const string ProbeCenter = "probe-center";
}

/// <summary>run 记录：每次运行开始一条。拿不到的值为 null。</summary>
public sealed record BranchCollectRunInfo(
    DateTimeOffset At,
    string SessionId,
    string RunId,
    string? AppVersion,
    int Cores,
    int? OcrThreads,
    string? OcrConfiguration,
    bool? StableMode,
    int? SettleDelayMs,
    bool? AdaptiveSettle,
    string? GameLanguage,
    string? SeasonContent);

/// <summary>frame 记录的输入：一个经过完整路由的决策帧。OCR 行坐标是整帧像素坐标。</summary>
public sealed record BranchCollectFrameInfo
{
    public required string SessionId { get; init; }
    public required string RunId { get; init; }
    public required long Sequence { get; init; }
    public required DateTimeOffset CapturedAt { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public bool Stable { get; init; }
    public string Source { get; init; } = BranchCollectSource.Full;
    public string? Route { get; init; }
    public IReadOnlyList<string> Routes { get; init; } = [];
    public string Publish { get; init; } = string.Empty;
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>与上一帧的整屏差异（FrameChange.Full），NaN 写 null。</summary>
    public double Change { get; init; } = double.NaN;
    public double WaitMs { get; init; }
    public double OcrMs { get; init; }

    /// <summary>OCR 检测耗时；复用识别结果或拿不到 OCR 统计时为 null。</summary>
    public double? DetectMs { get; init; }
    public double? RecognizeMs { get; init; }
    public double RouteMs { get; init; }
    public double PredicatesMs { get; init; }
    public int? Boxes { get; init; }
    public int? LineCount { get; init; }
    public IReadOnlyList<OcrTextLine> Lines { get; init; } = [];
}

/// <summary>action 记录的输入：一次真正发出的输入（点击、拖动、滚动、按键）。</summary>
public sealed record BranchCollectActionInfo(
    DateTimeOffset At,
    string SessionId,
    string RunId,
    long Sequence,
    string? Route,
    string? Key,
    string Raw,
    double? X,
    double? Y,
    bool ExpectCenter);

/// <summary>frame 记录的 <c>prev</c>：这一帧截图之前最近一次输入。</summary>
public sealed record BranchCollectPreviousAction(
    string? Route,
    string? Key,
    string Action,
    long Sequence,
    long Milliseconds,
    int FrameIndex);

/// <summary>
/// 构建分支预测采集记录（纯逻辑，不碰文件）。保存同一 sid+run 最近的输入（算 frame 的 <c>prev</c>）
/// 和上一条 frame 记录的 OCR 行（算 <c>same</c> 去重）。线程安全。
/// </summary>
public sealed class BranchCollectRecorder
{
    private const int MaxRememberedActions = 8;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false
    };

    private readonly object _gate = new();
    private readonly ArrayBufferWriter<byte> _buffer = new(4096);
    private readonly List<RememberedAction> _actions = [];
    private Utf8JsonWriter? _writer;
    private string? _scopeSessionId;
    private string? _scopeRunId;
    private IReadOnlyList<OcrTextLine>? _lastLines;
    private int _lastWidth;
    private int _lastHeight;
    private long _lastSequence;

    public string BuildRun(BranchCollectRunInfo run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_gate)
        {
            var writer = Begin(BranchCollectFormat.RunKind, run.At, run.SessionId, run.RunId);
            WriteStringOrNull(writer, "ver", run.AppVersion);
            writer.WriteNumber("cores", run.Cores);
            WriteNumberOrNull(writer, "ocrThreads", run.OcrThreads);
            WriteStringOrNull(writer, "ocrCfg", run.OcrConfiguration);
            WriteBoolOrNull(writer, "stable", run.StableMode);
            WriteNumberOrNull(writer, "settleMs", run.SettleDelayMs);
            WriteBoolOrNull(writer, "adaptive", run.AdaptiveSettle);
            WriteStringOrNull(writer, "lang", run.GameLanguage);
            WriteStringOrNull(writer, "season", run.SeasonContent);
            return End(writer);
        }
    }

    /// <summary>登记一次输入（之后的帧用它算 <c>prev</c>），返回 action 记录。</summary>
    public string BuildAction(BranchCollectActionInfo action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var normalized = FrameBranchTransitionTracker.NormalizeAction(action.Raw);
        lock (_gate)
        {
            EnterScope(action.SessionId, action.RunId);
            _actions.Add(new RememberedAction(action.At, action.Route, action.Key, normalized, action.Sequence));
            if (_actions.Count > MaxRememberedActions)
            {
                _actions.RemoveAt(0);
            }

            var writer = Begin(BranchCollectFormat.ActionKind, action.At, action.SessionId, action.RunId);
            writer.WriteNumber("seq", action.Sequence);
            WriteStringOrNull(writer, "route", action.Route);
            WriteStringOrNull(writer, "key", action.Key);
            writer.WriteString("action", normalized);
            writer.WriteString("raw", BranchCollectFormat.TruncateRaw(action.Raw));
            WriteRoundedOrNull(writer, "x", action.X, 4);
            WriteRoundedOrNull(writer, "y", action.Y, 4);
            writer.WriteBoolean("expectCenter", action.ExpectCenter);
            return End(writer);
        }
    }

    /// <summary>返回 frame 记录；同时把这一帧计入它之前最近一次输入的帧数（<c>prev.n</c>）。</summary>
    public string BuildFrame(BranchCollectFrameInfo frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            EnterScope(frame.SessionId, frame.RunId);
            var previous = AttributeToPreviousAction(frame.CapturedAt);
            var sameAs = IsSameAsLastFrame(frame) ? _lastSequence : (long?)null;
            _lastLines = frame.Lines;
            _lastWidth = frame.Width;
            _lastHeight = frame.Height;
            _lastSequence = frame.Sequence;

            var writer = Begin(BranchCollectFormat.FrameKind, frame.CapturedAt, frame.SessionId, frame.RunId);
            writer.WriteNumber("seq", frame.Sequence);
            writer.WriteNumber("w", frame.Width);
            writer.WriteNumber("h", frame.Height);
            writer.WriteBoolean("stable", frame.Stable);
            writer.WriteString("src", frame.Source);
            WriteStringOrNull(writer, "route", frame.Route);
            writer.WriteStartArray("routes");
            foreach (var route in frame.Routes)
            {
                writer.WriteStringValue(route);
            }

            writer.WriteEndArray();
            writer.WriteString("pub", frame.Publish);
            writer.WriteString("fp", frame.Fingerprint);
            WriteRoundedOrNull(writer, "chg", frame.Change, 1);
            WriteMilliseconds(writer, "wait", frame.WaitMs);
            WriteMilliseconds(writer, "ocr", frame.OcrMs);
            WriteMillisecondsOrNull(writer, "det", frame.DetectMs);
            WriteMillisecondsOrNull(writer, "rec", frame.RecognizeMs);
            WriteMilliseconds(writer, "routeMs", frame.RouteMs);
            WriteMilliseconds(writer, "pred", frame.PredicatesMs);
            WriteNumberOrNull(writer, "boxes", frame.Boxes);
            WriteNumberOrNull(writer, "nLines", frame.LineCount);
            if (previous is null)
            {
                writer.WriteNull("prev");
            }
            else
            {
                writer.WriteStartObject("prev");
                WriteStringOrNull(writer, "route", previous.Route);
                WriteStringOrNull(writer, "key", previous.Key);
                writer.WriteString("action", previous.Action);
                writer.WriteNumber("seq", previous.Sequence);
                writer.WriteNumber("ms", previous.Milliseconds);
                writer.WriteNumber("n", previous.FrameIndex);
                writer.WriteEndObject();
            }

            if (sameAs is { } sameSequence)
            {
                writer.WriteNumber("same", sameSequence);
            }
            else
            {
                writer.WriteStartArray("lines");
                foreach (var line in frame.Lines)
                {
                    writer.WriteStartArray();
                    writer.WriteStringValue(line.Text);
                    writer.WriteNumberValue(BranchCollectFormat.ToRelative(line.Region.X, frame.Width));
                    writer.WriteNumberValue(BranchCollectFormat.ToRelative(line.Region.Y, frame.Height));
                    writer.WriteNumberValue(BranchCollectFormat.ToRelative(line.Region.Width, frame.Width));
                    writer.WriteNumberValue(BranchCollectFormat.ToRelative(line.Region.Height, frame.Height));
                    writer.WriteNumberValue(RoundFinite(line.Score, 3));
                    writer.WriteEndArray();
                }

                writer.WriteEndArray();
            }

            return End(writer);
        }
    }

    private BranchCollectPreviousAction? AttributeToPreviousAction(DateTimeOffset capturedAt)
    {
        for (var index = _actions.Count - 1; index >= 0; index--)
        {
            var action = _actions[index];
            if (action.At > capturedAt)
            {
                continue;
            }

            action.Frames++;
            return new BranchCollectPreviousAction(
                action.Route,
                action.Key,
                action.Action,
                action.Sequence,
                (long)Math.Round((capturedAt - action.At).TotalMilliseconds, MidpointRounding.AwayFromZero),
                action.Frames);
        }

        return null;
    }

    private bool IsSameAsLastFrame(BranchCollectFrameInfo frame)
    {
        var last = _lastLines;
        if (last is null
            || _lastWidth != frame.Width
            || _lastHeight != frame.Height
            || last.Count != frame.Lines.Count)
        {
            return false;
        }

        if (ReferenceEquals(last, frame.Lines))
        {
            return true;
        }

        for (var index = 0; index < last.Count; index++)
        {
            var a = last[index];
            var b = frame.Lines[index];
            if (!string.Equals(a.Text, b.Text, StringComparison.Ordinal) || a.Region != b.Region)
            {
                return false;
            }
        }

        return true;
    }

    private void EnterScope(string sessionId, string runId)
    {
        if (string.Equals(_scopeSessionId, sessionId, StringComparison.Ordinal)
            && string.Equals(_scopeRunId, runId, StringComparison.Ordinal))
        {
            return;
        }

        _scopeSessionId = sessionId;
        _scopeRunId = runId;
        _actions.Clear();
        _lastLines = null;
        _lastWidth = 0;
        _lastHeight = 0;
        _lastSequence = 0;
    }

    private Utf8JsonWriter Begin(string kind, DateTimeOffset at, string sessionId, string runId)
    {
        _buffer.ResetWrittenCount();
        if (_writer is null)
        {
            _writer = new Utf8JsonWriter(_buffer, WriterOptions);
        }
        else
        {
            _writer.Reset(_buffer);
        }

        var writer = _writer;
        writer.WriteStartObject();
        writer.WriteString("k", kind);
        writer.WriteNumber("v", BranchCollectFormat.Version);
        writer.WriteString("t", BranchCollectFormat.FormatTimestamp(at));
        writer.WriteString("sid", sessionId);
        writer.WriteString("run", runId);
        return writer;
    }

    private string End(Utf8JsonWriter writer)
    {
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(_buffer.WrittenSpan);
    }

    private static void WriteStringOrNull(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteNumberOrNull(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteBoolOrNull(Utf8JsonWriter writer, string name, bool? value)
    {
        if (value is { } flag)
        {
            writer.WriteBoolean(name, flag);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteRoundedOrNull(Utf8JsonWriter writer, string name, double? value, int digits)
    {
        if (value is { } number && double.IsFinite(number))
        {
            writer.WriteNumber(name, Math.Round(number, digits, MidpointRounding.AwayFromZero));
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteMilliseconds(Utf8JsonWriter writer, string name, double value)
        => writer.WriteNumber(name, RoundMilliseconds(value));

    private static void WriteMillisecondsOrNull(Utf8JsonWriter writer, string name, double? value)
    {
        if (value is { } number && double.IsFinite(number))
        {
            writer.WriteNumber(name, RoundMilliseconds(number));
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static long RoundMilliseconds(double value)
        => double.IsFinite(value) ? (long)Math.Round(value, MidpointRounding.AwayFromZero) : 0;

    private static double RoundFinite(double value, int digits)
        => double.IsFinite(value) ? Math.Round(value, digits, MidpointRounding.AwayFromZero) : 0;

    private sealed class RememberedAction(
        DateTimeOffset at,
        string? route,
        string? key,
        string action,
        long sequence)
    {
        public DateTimeOffset At { get; } = at;
        public string? Route { get; } = route;
        public string? Key { get; } = key;
        public string Action { get; } = action;
        public long Sequence { get; } = sequence;
        public int Frames { get; set; }
    }
}
