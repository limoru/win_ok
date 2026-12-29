using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automation.Core.Dispatching;
using Automation.Core.Frames;
using Automation.Core.Targeting;
using Automation.Core.Vision;

namespace Automation.Core.Diagnostics;

/// <summary>
/// 分支预测数据采集（实机连续运行）的记录格式。每条记录是一行 JSON，<c>k</c> 区分类型
/// （<see cref="RunKind"/> / <see cref="FrameKind"/> / <see cref="ActionKind"/> / <see cref="SettleKind"/>），
/// <c>v</c> 是格式版本。任务通过日志通道（tag <see cref="LogTag"/>）发出，界面写到
/// <c>logs\collect\collect-yyyyMMdd.jsonl</c>。字段说明见 18-frame-branch-prediction.md「数据采集（实机连续运行）」。
/// </summary>
public static class BranchCollectFormat
{
    public const string LogTag = "collect";

    /// <summary>
    /// 格式版本：2 增加了 settle 记录（run / frame / action 的字段没变）。批次 W7 在 v2 里加了新字段
    /// （action 的 <c>in</c>、frame 的 <c>cap</c>、settle 轮询的第 6 项），旧字段不变，按名字 / 位置读的程序不受影响。
    /// </summary>
    public const int Version = 2;

    public const string RunKind = "run";
    public const string FrameKind = "frame";
    public const string ActionKind = "action";

    /// <summary>稳定模式下一次输入之后的等待（点击后等待 / 自适应轮询）。</summary>
    public const string SettleKind = "settle";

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

    /// <summary>这一帧的抓帧耗时细分（批次 W7，写成 <c>cap</c>）；帧源不提供（测试替身）时为 null。</summary>
    public FrameCaptureStats? Capture { get; init; }
    public IReadOnlyList<OcrTextLine> Lines { get; init; } = [];
}

/// <summary>action 记录的输入：一次真正发出的输入（点击、拖动、滚动、按键）。</summary>
/// <param name="Input">这次输入的耗时细分（批次 W7，写成 <c>in</c>）；拿不到为 null。</param>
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
    bool ExpectCenter,
    BranchCollectInputTiming? Input = null);

/// <summary>
/// action 记录的 <c>in</c>：这次输入的耗时细分（批次 W7）。任务侧测得的几段 + 输入通道自己的细分
/// （<see cref="InputCallStats"/>，测试替身不提供时为 null）。字段说明见 18-frame-branch-prediction.md。
/// </summary>
public sealed record BranchCollectInputTiming
{
    /// <summary>输入种类（<see cref="InputCallKinds"/>）。</summary>
    public required string Kind { get; init; }

    /// <summary>点击前写的两条日志（<c>[click] ok</c> 和 activity）；只有点击有。</summary>
    public double? LogMs { get; init; }

    /// <summary>TaskContext 等输入通道发完（含通道里的全部各段）。</summary>
    public double? CallMs { get; init; }

    /// <summary>TaskContext 记下输入完成时间（MarkInputCompleted）。</summary>
    public double? MarkMs { get; init; }

    /// <summary>输入通道的细分：等串行锁、找窗口、PostMessage / 前台 SendInput。</summary>
    public InputCallStats? Sink { get; init; }

    /// <summary>写路由样本（route-samples.jsonl 那一行，WriteClickSample 的前半）；只有点击有。</summary>
    public double? SampleMs { get; init; }

    /// <summary>从点击计时开始到开始写这条 action 记录（log + call + mark + smp）；非点击为 call + mark。</summary>
    public double? TotalMs { get; init; }

    /// <summary>
    /// 开始写这条记录（采集 OnClick / OnInputMarked）时的 <see cref="Stopwatch"/> 时间戳。记录器写 <c>col</c> 时用它算
    /// 到那一刻的毫秒数（包含组装这条记录本身，不含最后交给日志通道）；0 表示不写。
    /// </summary>
    public long CollectStartedTimestamp { get; init; }
}

/// <summary>settle 记录的 <c>end</c>：这次等待怎么结束的。</summary>
public static class BranchCollectSettleEnd
{
    /// <summary>自适应等待在设定值之前就拿到了「已切换并停稳」的轮询帧。</summary>
    public const string Early = "early";

    /// <summary>等满「输入 + 设定值」后再抓帧。</summary>
    public const string Full = "full";

    /// <summary>开始取帧时「输入 + 设定值」已经过了（消费者在输入后又忙了一阵），没有等。</summary>
    public const string Passed = "passed";

    /// <summary>等满后没拿到合格的新帧（帧源超时），这一轮跳过。</summary>
    public const string Timeout = "timeout";
}

/// <summary>settle 记录的 <c>stop</c>：自适应轮询为什么停（或为什么没开始）。</summary>
public static class BranchCollectSettleStop
{
    /// <summary>轮询帧已切换并停稳，提前结束（end = early）。</summary>
    public const string Settled = "settled";

    /// <summary>剩下的时间不够再拍一帧，交回去等满设定值。</summary>
    public const string Deadline = "deadline";

    /// <summary>最短等待 + 一个轮询间隔已经超过设定值（设定值太短），没有轮询。</summary>
    public const string Short = "short";

    /// <summary>还没有决策帧可比，没有轮询。</summary>
    public const string NoDecision = "no-decision";

    /// <summary>帧源不能主动抓帧（或这次没抓到），没有 / 停止轮询。</summary>
    public const string NoCapture = "no-capture";

    /// <summary>「点击后自适应等待」关闭。</summary>
    public const string Off = "off";
}

/// <summary>settle 记录的 <c>imgSkip</c>：这次等待为什么没有存轮询截图。</summary>
public static class BranchCollectSettleImageSkip
{
    /// <summary>没有截图存储（测试、没有界面）或采集开关关闭。</summary>
    public const string Off = "off";

    /// <summary>这个（动作 route + 动作）本次运行已经存满。</summary>
    public const string Quota = "quota";

    /// <summary>截图目录已经超过总量上限。</summary>
    public const string Limit = "limit";

    /// <summary>后台写盘队列满了，这次丢掉。</summary>
    public const string QueueFull = "queue-full";
}

/// <summary>settle 记录里的一次轮询。差异算不出来（不是 BGRA 帧、没有可比的帧）为 NaN，写 null。</summary>
/// <param name="Milliseconds">轮询帧开始拍摄时间距输入完成的毫秒数。</param>
/// <param name="ChangeFromDecision">与决策帧的整屏差异（64×36 灰度签名平均绝对亮度差，同 frame 记录的 chg）。</param>
/// <param name="ChangeFromPrevious">与上一张轮询帧的整屏差异；第一张轮询帧为 NaN。</param>
/// <param name="CaptureMs">这次主动抓帧从发起请求到拿到帧的毫秒数。</param>
/// <param name="ChangeFromFinal">
/// 与最后拿去做决策的那一帧的整屏差异（等待结束后才算）：很小说明这时画面已经是最后决策用的样子，
/// 离线估算「停稳就结束等待」用它。超时没有最后的帧时为 NaN。
/// </param>
/// <param name="Capture">这张轮询帧的抓帧耗时细分（批次 W7，第 6 项，与 frame 记录的 <c>cap</c> 同形）；帧源不提供时为 null。</param>
public readonly record struct BranchCollectSettlePoll(
    double Milliseconds,
    double ChangeFromDecision,
    double ChangeFromPrevious,
    double CaptureMs,
    double ChangeFromFinal = double.NaN,
    FrameCaptureStats? Capture = null);

/// <summary>等待之前最近一次输入对应的 action 记录（同一 sid + run，时间不晚于输入完成时间）。</summary>
public sealed record BranchCollectInputAction(
    string? Route,
    string? Key,
    string Action,
    long Sequence,
    DateTimeOffset At);

/// <summary>settle 记录的输入：稳定模式下一次输入之后的等待（每次输入之后第一次取帧一条）。</summary>
public sealed record BranchCollectSettleInfo
{
    public required string SessionId { get; init; }
    public required string RunId { get; init; }

    /// <summary>输入完成时间（<c>TaskContext.LastInputCompletedAt</c>），写成 <c>t</c>，与 action 记录的 <c>t</c> 相同。</summary>
    public required DateTimeOffset InputAt { get; init; }

    /// <summary>决策帧（发出这次输入的那一帧）序号，写成 <c>seq</c>，与 action 记录的 <c>seq</c> 相同。</summary>
    public long DecisionSequence { get; init; }

    /// <summary>决策帧开始拍摄时间；拿不到为 null。</summary>
    public DateTimeOffset? DecisionCapturedAt { get; init; }

    /// <summary>对应的 action 记录；本轮没有记过 action 为 null。</summary>
    public BranchCollectInputAction? Action { get; init; }

    /// <summary>开始取帧（进入稳定模式取帧）的时间，写成距输入的 <c>ams</c>；拿不到为 null。</summary>
    public DateTimeOffset? AcquireStartedAt { get; init; }

    public int SettleMs { get; init; }
    public bool Adaptive { get; init; }

    /// <summary>自适应等待的最短等待；关闭自适应时为 null。</summary>
    public int? MinimumMs { get; init; }

    public IReadOnlyList<BranchCollectSettlePoll> Polls { get; init; } = [];
    public string Stop { get; init; } = BranchCollectSettleStop.Off;
    public string End { get; init; } = BranchCollectSettleEnd.Full;

    /// <summary>等满之后抓到、但因为太早或不比上一帧新而丢掉重拍的帧数。</summary>
    public int Rejected { get; init; }

    /// <summary>最后拿去做决策的帧；超时为 null。</summary>
    public long? FinalSequence { get; init; }

    public DateTimeOffset? FinalCapturedAt { get; init; }
    public double FinalChangeFromDecision { get; init; } = double.NaN;
    public double FinalChangeFromPrevious { get; init; } = double.NaN;

    /// <summary>拿到最后那一帧的那次抓帧耗时；取的是后台抓帧循环的帧时为 null。</summary>
    public double? FinalCaptureMs { get; init; }

    /// <summary>这次取帧（AcquireStableFrameAsync）从开始到返回的毫秒数。</summary>
    public double WaitMs { get; init; }

    /// <summary>轮询截图的路径前缀（<c>diagnostics/collect-frames/yyyyMMdd/&lt;route&gt;__&lt;动作&gt;/&lt;seq&gt;</c>）；没存为 null。</summary>
    public string? Images { get; init; }

    public int ImageCount { get; init; }

    /// <summary>没存截图的原因（<see cref="BranchCollectSettleImageSkip"/>）；存了为 null。</summary>
    public string? ImageSkip { get; init; }
}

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
            writer.WritePropertyName("in");
            WriteInputTimingValue(writer, action.Input);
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
            writer.WritePropertyName("cap");
            WriteCaptureValue(writer, frame.Capture);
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

    /// <summary>
    /// 同一 sid + run 里时间不晚于 <paramref name="inputAt"/> 的最近一条 action（settle 记录用它填 route / key / action）。
    /// 还没有 action、或已经换了运行时返回 null。不改变 frame 的 <c>prev</c> 计数。
    /// </summary>
    public BranchCollectInputAction? FindInputAction(string sessionId, string runId, DateTimeOffset inputAt)
    {
        lock (_gate)
        {
            if (!string.Equals(_scopeSessionId, sessionId, StringComparison.Ordinal)
                || !string.Equals(_scopeRunId, runId, StringComparison.Ordinal))
            {
                return null;
            }

            for (var index = _actions.Count - 1; index >= 0; index--)
            {
                var action = _actions[index];
                if (action.At <= inputAt)
                {
                    return new BranchCollectInputAction(action.Route, action.Key, action.Action, action.Sequence, action.At);
                }
            }

            return null;
        }
    }

    /// <summary>返回 settle 记录（一次输入之后的等待）。</summary>
    public string BuildSettle(BranchCollectSettleInfo settle)
    {
        ArgumentNullException.ThrowIfNull(settle);
        lock (_gate)
        {
            EnterScope(settle.SessionId, settle.RunId);
            var writer = Begin(BranchCollectFormat.SettleKind, settle.InputAt, settle.SessionId, settle.RunId);
            writer.WriteNumber("seq", settle.DecisionSequence);
            var action = settle.Action;
            WriteStringOrNull(writer, "route", action?.Route);
            WriteStringOrNull(writer, "key", action?.Key);
            WriteStringOrNull(writer, "action", action?.Action);
            WriteMillisecondsOrNull(
                writer,
                "alag",
                action is null ? null : (settle.InputAt - action.At).TotalMilliseconds);
            writer.WriteNumber("settleMs", settle.SettleMs);
            writer.WriteBoolean("adaptive", settle.Adaptive);
            WriteNumberOrNull(writer, "minMs", settle.MinimumMs);
            WriteMillisecondsOrNull(
                writer,
                "dms",
                settle.DecisionCapturedAt is { } decisionAt ? (decisionAt - settle.InputAt).TotalMilliseconds : null);
            WriteMillisecondsOrNull(
                writer,
                "ams",
                settle.AcquireStartedAt is { } acquireAt ? (acquireAt - settle.InputAt).TotalMilliseconds : null);
            writer.WriteStartArray("polls");
            foreach (var poll in settle.Polls)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(RoundMilliseconds(poll.Milliseconds));
                WriteRoundedValueOrNull(writer, poll.ChangeFromDecision, 1);
                WriteRoundedValueOrNull(writer, poll.ChangeFromPrevious, 1);
                writer.WriteNumberValue(RoundMilliseconds(poll.CaptureMs));
                WriteRoundedValueOrNull(writer, poll.ChangeFromFinal, 1);
                WriteCaptureValue(writer, poll.Capture);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
            writer.WriteString("stop", settle.Stop);
            writer.WriteString("end", settle.End);
            writer.WriteNumber("rej", settle.Rejected);
            if (settle.FinalSequence is { } finalSequence)
            {
                writer.WriteNumber("fseq", finalSequence);
            }
            else
            {
                writer.WriteNull("fseq");
            }

            WriteMillisecondsOrNull(
                writer,
                "fms",
                settle.FinalCapturedAt is { } finalAt ? (finalAt - settle.InputAt).TotalMilliseconds : null);
            writer.WriteStartArray("fchg");
            WriteRoundedValueOrNull(writer, settle.FinalChangeFromDecision, 1);
            WriteRoundedValueOrNull(writer, settle.FinalChangeFromPrevious, 1);
            writer.WriteEndArray();
            WriteMillisecondsOrNull(writer, "fcap", settle.FinalCaptureMs);
            WriteMilliseconds(writer, "waitMs", settle.WaitMs);
            WriteStringOrNull(writer, "img", settle.Images);
            writer.WriteNumber("nImg", settle.ImageCount);
            WriteStringOrNull(writer, "imgSkip", settle.ImageSkip);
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

    private static void WriteRoundedValueOrNull(Utf8JsonWriter writer, double value, int digits)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(Math.Round(value, digits, MidpointRounding.AwayFromZero));
        }
        else
        {
            writer.WriteNullValue();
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

    /// <summary>action 记录的 <c>in</c>（批次 W7）：毫秒保留 1 位小数；拿不到的段写 null。</summary>
    private static void WriteInputTimingValue(Utf8JsonWriter writer, BranchCollectInputTiming? timing)
    {
        if (timing is null)
        {
            writer.WriteNullValue();
            return;
        }

        var sink = timing.Sink;
        writer.WriteStartObject();
        writer.WriteString("kind", timing.Kind);
        WriteStringOrNull(writer, "via", sink?.Method);
        WriteTenthsOrNull(writer, "log", timing.LogMs);
        WriteTenthsOrNull(writer, "call", timing.CallMs);
        WriteTenthsOrNull(writer, "gate", sink?.GateMs);
        WriteTenthsOrNull(writer, "res", sink?.ResolveMs);
        writer.WritePropertyName("win");
        WriteResolveValue(writer, sink?.Resolve);
        WriteTenthsOrNull(writer, "post", sink?.PostMs);
        WriteTenthsOrNull(writer, "fg", sink?.ForegroundMs);
        WriteTenthsOrNull(writer, "sink", sink?.TotalMs);
        WriteTenthsOrNull(writer, "mark", timing.MarkMs);
        WriteTenthsOrNull(writer, "smp", timing.SampleMs);
        WriteTenthsOrNull(writer, "tot", timing.TotalMs);
        // 最后一个字段：到这一刻为止采集（OnClick / OnInputMarked）花的时间，包含组装这条记录本身。
        WriteTenthsOrNull(
            writer,
            "col",
            timing.CollectStartedTimestamp == 0
                ? null
                : Stopwatch.GetElapsedTime(timing.CollectStartedTimestamp).TotalMilliseconds);
        writer.WriteEndObject();
    }

    /// <summary>frame 记录的 <c>cap</c>、settle 轮询的第 6 项（批次 W7）。</summary>
    private static void WriteCaptureValue(Utf8JsonWriter writer, FrameCaptureStats? capture)
    {
        if (capture is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("be", capture.Backend);
        writer.WriteString("wake", capture.Wake);
        WriteTenthsOrNull(writer, "wait", capture.WaitMs);
        writer.WriteNumber("plan", capture.WaitPlanMs);
        WriteTenthsOrNull(writer, "res", capture.ResolveMs);
        writer.WritePropertyName("win");
        WriteResolveValue(writer, capture.Resolve);
        WriteTenthsOrNull(writer, "grab", capture.GrabMs);
        WriteTenthsOrNull(writer, "cvt", capture.ConvertMs);
        WriteTenthsOrNull(writer, "fb", capture.FallbackMs);
        WriteTenthsOrNull(writer, "tot", capture.TotalMs);
        writer.WriteEndObject();
    }

    /// <summary>找窗口句柄的细分（<c>in.win</c>、<c>cap.win</c>）。</summary>
    private static void WriteResolveValue(Utf8JsonWriter writer, WindowResolveStats? resolve)
    {
        if (resolve is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteNumber("n", resolve.Windows);
        writer.WriteNumber("q", resolve.ProcessQueries);
        WriteTenthsOrNull(writer, "name", resolve.ProcessNameMs);
        writer.WriteNumber("pq", resolve.PathQueries);
        WriteTenthsOrNull(writer, "path", resolve.ProcessPathMs);
        WriteTenthsOrNull(writer, "hit", resolve.MatchMs);
        writer.WriteBoolean("found", resolve.Found);
        writer.WriteBoolean("fixed", resolve.FixedHandle);
        writer.WriteBoolean("cached", resolve.CachedHandle);
        writer.WriteEndObject();
    }

    private static void WriteTenthsOrNull(Utf8JsonWriter writer, string name, double? value)
    {
        if (value is { } number && double.IsFinite(number))
        {
            writer.WriteNumber(name, Math.Round(number, 1, MidpointRounding.AwayFromZero));
        }
        else
        {
            writer.WriteNull(name);
        }
    }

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
