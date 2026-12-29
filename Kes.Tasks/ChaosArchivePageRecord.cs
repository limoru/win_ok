using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automation.Core.Frames;

namespace Kes.Tasks;

/// <summary>相对坐标矩形（0–1，左上 / 右下）。</summary>
public readonly record struct ChaosArchiveBox(double Left, double Top, double Right, double Bottom)
{
    public double CenterX => (Left + Right) / 2;
    public double CenterY => (Top + Bottom) / 2;

    public bool ContainsCenterOf(int x, int y, int width, int height, int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
        {
            return false;
        }

        var centerX = (x + (width / 2d)) / frameWidth;
        var centerY = (y + (height / 2d)) / frameHeight;
        return centerX >= Left && centerX <= Right && centerY >= Top && centerY <= Bottom;
    }
}

/// <summary>星标 / 锁图标框内的颜色统计：亮度（0–255）、HSV 饱和度（0–255）均值，亮像素（亮度 ≥ 200）占比。</summary>
public sealed record ChaosArchiveIconSample(double Luma, double Saturation, double BrightRatio);

/// <summary>
/// 「存储数据收集完成」页面一列存档的版面（按 1600×900 实机截图 issues/capture-20261228-234235.png 量的，
/// 相对坐标，全部相对于这一列垃圾桶的中心推算）：
/// <list type="bullet">
/// <item>存档价值（TB）：垃圾桶左上方 (−0.107, −0.025) 处的文字（原有读法）。</item>
/// <item>pt 进度：垃圾桶左上方，「0/150pt」文字左端在 −0.264，文字向右变长，所以给一块区域。</item>
/// <item>「最佳」：价值右上方（−0.055, −0.072）处的小标签。</item>
/// <item>星标 / 锁：垃圾桶正上方两格（−0.152 / −0.0756），图标框取 32×32 像素。</item>
/// </list>
/// </summary>
public static class ChaosArchivePageLayout
{
    public const double ValueOffsetX = -0.107;
    public const double ValueOffsetY = -0.025;
    public const double StarOffsetY = -0.152;
    public const double LockOffsetY = -0.0756;

    /// <summary>图标框半宽 / 半高（1600×900 下 16 像素）。</summary>
    public const double IconHalfWidth = 0.010;
    public const double IconHalfHeight = 0.0178;

    /// <summary>亮像素的亮度下限。</summary>
    public const int BrightLuma = 200;

    private static readonly Regex PointsPattern = new(
        @"(\d+)\s*/\s*(\d+)\s*[pP]\s*[tT]",
        RegexOptions.CultureInvariant);

    public static ChaosArchiveBox PointsRegion(double trashX, double trashY)
        => Clamp(new ChaosArchiveBox(trashX - 0.29, trashY - 0.19, trashX - 0.13, trashY - 0.115));

    public static ChaosArchiveBox BestRegion(double trashX, double trashY)
        => Clamp(new ChaosArchiveBox(trashX - 0.12, trashY - 0.11, trashX - 0.02, trashY - 0.045));

    public static ChaosArchiveBox StarIcon(double trashX, double trashY)
        => IconAround(trashX, trashY + StarOffsetY);

    public static ChaosArchiveBox LockIcon(double trashX, double trashY)
        => IconAround(trashX, trashY + LockOffsetY);

    /// <summary>「100/150pt」→ 100、150（允许中间有空格、pt 大小写）。</summary>
    public static bool TryParsePoints(string? text, out int current, out int maximum)
    {
        current = 0;
        maximum = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = PointsPattern.Match(text);
        return match.Success
               && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out current)
               && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out maximum);
    }

    /// <summary>图标框内的颜色统计；框完全在画面外返回 null。</summary>
    public static ChaosArchiveIconSample? MeasureIcon(BgraFrame frame, ChaosArchiveBox box)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var left = (int)Math.Clamp(Math.Round(box.Left * frame.Width), 0, frame.Width);
        var right = (int)Math.Clamp(Math.Round(box.Right * frame.Width), 0, frame.Width);
        var top = (int)Math.Clamp(Math.Round(box.Top * frame.Height), 0, frame.Height);
        var bottom = (int)Math.Clamp(Math.Round(box.Bottom * frame.Height), 0, frame.Height);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        double lumaSum = 0;
        double saturationSum = 0;
        var bright = 0;
        var count = 0;
        var pixels = frame.Pixels;
        for (var y = top; y < bottom; y++)
        {
            var offset = (y * frame.Stride) + (left * 4);
            for (var x = left; x < right; x++, offset += 4)
            {
                int blue = pixels[offset];
                int green = pixels[offset + 1];
                int red = pixels[offset + 2];
                var luma = (0.299 * red) + (0.587 * green) + (0.114 * blue);
                var max = Math.Max(red, Math.Max(green, blue));
                var min = Math.Min(red, Math.Min(green, blue));
                lumaSum += luma;
                saturationSum += max == 0 ? 0 : (max - min) * 255d / max;
                if (luma >= BrightLuma)
                {
                    bright++;
                }

                count++;
            }
        }

        return new ChaosArchiveIconSample(
            Math.Round(lumaSum / count, 1),
            Math.Round(saturationSum / count, 1),
            Math.Round(bright / (double)count, 3));
    }

    private static ChaosArchiveBox IconAround(double x, double y)
        => Clamp(new ChaosArchiveBox(x - IconHalfWidth, y - IconHalfHeight, x + IconHalfWidth, y + IconHalfHeight));

    private static ChaosArchiveBox Clamp(ChaosArchiveBox box)
        => new(
            Math.Clamp(box.Left, 0, 1),
            Math.Clamp(box.Top, 0, 1),
            Math.Clamp(box.Right, 0, 1),
            Math.Clamp(box.Bottom, 0, 1));
}

/// <summary>
/// 一列存档在一帧里读到的信息（垃圾桶中心是相对坐标）。<see cref="Column"/> 是固定列号 1–3：
/// 由垃圾桶命中的特征决定（deletecards = 第 1 列、deletecards2 = 第 2 列、deletecards3 = 第 3 列），删除后不会变。
/// </summary>
public sealed record ChaosArchiveColumnReading(
    int Column,
    double TrashX,
    double TrashY,
    int? Value,
    string? ValueText,
    int? Points,
    int? PointsMax,
    string? PointsText,
    bool Best,
    ChaosArchiveIconSample? Star,
    ChaosArchiveIconSample? Lock);

/// <summary>对一列存档的最终处理。</summary>
public enum ChaosArchiveColumnAction
{
    /// <summary>未处理：没做决定（读不到价值、还没轮到就离开了页面）。</summary>
    None,

    /// <summary>保留。</summary>
    Keep,

    /// <summary>删除（点了垃圾桶）。</summary>
    Delete
}

/// <summary>存档保留条件的判定结果。</summary>
public enum ChaosArchiveVerdictKind
{
    /// <summary>⚙「存档保留条件」= 存档价值（TB）：按阈值逐个判断，没有整局判定。</summary>
    ArchiveValue,

    /// <summary>装备满足 / 卡牌满足：达标。</summary>
    Satisfied,

    /// <summary>装备满足 / 卡牌满足：未达标。</summary>
    NotSatisfied,

    /// <summary>证据不全（程序不是从这一局开头就在运行），全部保留。</summary>
    Incomplete
}

/// <summary>存档记录里的一列。</summary>
public sealed class ChaosArchiveColumnRecord(ChaosArchiveColumnReading reading)
{
    /// <summary>固定列号 1–3（见 <see cref="ChaosArchiveColumnReading.Column"/>）。</summary>
    public int Column { get; } = reading.Column;

    public ChaosArchiveColumnReading Reading { get; } = reading;
    public ChaosArchiveColumnAction Action { get; internal set; }
    public string? Reason { get; internal set; }

    /// <summary>点过垃圾桶之后，页面上已经没有这个价值的存档了。</summary>
    public bool DeleteConfirmed { get; internal set; }
}

/// <summary>
/// 一次进入「存储数据收集完成」页面的存档记录（同一页只记一条）：进入后第一张存档最全的画面定下每一列的
/// 识别结果（之后不再改，删除导致的页面变化不另记），处理过程中补上每一列的去留，离开页面时写成一行 JSON。
/// 列按固定列号记（<see cref="ChaosArchiveColumnReading.Column"/>，删除后其余存档不会左移）。
/// </summary>
public sealed class ChaosArchivePageVisit(DateTimeOffset startedAt, string mode)
{
    public const string RecordKind = "archive";
    public const int RecordVersion = 1;

    public const string IconNote =
        "star/lock 是图标框（32×32）内的亮度 luma、饱和度 sat（0–255）均值和亮像素（luma≥200）占比；"
        + "样本截图里星标和锁都是未点亮的样子，点亮状态的数值待实机样本确认";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false
    };

    private readonly List<ChaosArchiveColumnRecord> _columns = [];
    private readonly List<string> _problems = [];
    private bool _keepColumnMissingNoted;

    public DateTimeOffset StartedAt { get; } = startedAt;
    public string Mode { get; set; } = mode;

    /// <summary>存档价值（TB）模式下的⚙「保留大于多少TB的存档」。</summary>
    public int? Threshold { get; set; }

    public long SnapshotFrameSequence { get; private set; }
    public DateTimeOffset? SnapshotAt { get; private set; }

    /// <summary>定下各列识别结果的那一帧（离开页面时存成截图）。</summary>
    public BgraFrame? SnapshotFrame { get; private set; }

    public IReadOnlyList<ChaosArchiveColumnRecord> Columns => _columns;
    public ChaosArchiveVerdictKind? Verdict { get; private set; }
    public string? VerdictSummary { get; private set; }

    public string? TargetName { get; set; }

    /// <summary>刷存档主战员的队伍位次 0..2（null = 未知）。</summary>
    public int? TargetPosition { get; set; }

    public bool TargetPositionConflict { get; set; }

    /// <summary>
    /// 刷存档主战员的存档在第几列（0–2，固定列号）：队伍位次已知时就是位次（三种保留条件都记，只用于记录时不影响删除），
    /// 否则是按名字 / 头像认出的那一列；都没有为 null。
    /// </summary>
    public int? TargetColumn { get; private set; }

    /// <summary>怎么认出刷存档主战员的存档：队伍位次 / 名字或头像。</summary>
    public string? TargetSource { get; private set; }

    /// <summary>
    /// 装备满足 / 卡牌满足达标时作为刷存档主战员的存档保留下来的那一列（0–2）。定下之后本页不再重新认列。
    /// 没有按刷存档主战员保留（存档价值模式、未达标、证据不全、认不出、名字/头像冲突）时为 null。
    /// </summary>
    public int? KeepColumn { get; private set; }

    /// <summary>
    /// <see cref="KeepColumn"/> 那一列进入页面时读到的存档价值（TB）。<see cref="KeepColumn"/> 为 null 时为 null；
    /// 这一列的垃圾桶没认出来（<see cref="Problems"/> 里有说明）或价值没读到（这一列的 tb 也是 null）时也为 null。
    /// </summary>
    public int? KeepValue => KeepColumn is { } keep ? FindColumn(keep)?.Reading.Value : null;

    /// <summary>名字 / 头像明确指向队伍位次以外的另一列，三个都保留、本页不再删除。</summary>
    public bool KeepStopped { get; private set; }

    public IReadOnlyList<string> Problems => _problems;
    public bool AnyDeleteClicked => _columns.Any(column => column.Action == ChaosArchiveColumnAction.Delete);

    /// <summary>连续几帧不在这个页面（达到 2 帧才算离开）。</summary>
    public int OffPageFrames { get; set; }

    /// <summary>
    /// 用本帧读到的各列更新记录：还没点过垃圾桶、且本帧存档比已记下的多（或一样多但读到的价值更多）时换成本帧的读数
    /// （本帧没认出、之前认出过的列留着）。不换时，之前没认出过的列补进记录，已有的列不改（列号固定，删除后也能补）。
    /// 返回是否换成了本帧。
    /// </summary>
    public bool UpdateSnapshot(
        IReadOnlyList<ChaosArchiveColumnReading> readings,
        long frameSequence,
        DateTimeOffset capturedAt,
        BgraFrame? frame)
    {
        ArgumentNullException.ThrowIfNull(readings);
        if (readings.Count == 0)
        {
            return false;
        }

        var known = _columns.Count;
        var knownValues = _columns.Count(column => column.Reading.Value is not null);
        var readValues = readings.Count(reading => reading.Value is not null);
        var replace = !AnyDeleteClicked
                      && (known == 0 || readings.Count > known || (readings.Count == known && readValues > knownValues));
        if (!replace)
        {
            foreach (var reading in readings.Where(reading => _columns.All(column => column.Column != reading.Column)))
            {
                _columns.Add(new ChaosArchiveColumnRecord(reading));
            }

            _columns.Sort((left, right) => left.Column.CompareTo(right.Column));
            return false;
        }

        var previous = _columns.ToArray();
        _columns.Clear();
        foreach (var reading in readings)
        {
            var record = new ChaosArchiveColumnRecord(reading);
            // 换成更全的一帧时，已做的「保留」决定按列号带过来（列号固定）。
            var old = previous.FirstOrDefault(column => column.Column == record.Column);
            if (old is not null)
            {
                record.Action = old.Action;
                record.Reason = old.Reason;
            }

            _columns.Add(record);
        }

        _columns.AddRange(previous.Where(old => readings.All(reading => reading.Column != old.Column)));
        _columns.Sort((left, right) => left.Column.CompareTo(right.Column));
        SnapshotFrameSequence = frameSequence;
        SnapshotAt = capturedAt;
        SnapshotFrame = frame;
        return true;
    }

    public void SetVerdict(ChaosArchiveVerdictKind verdict, string summary)
    {
        Verdict = verdict;
        VerdictSummary = summary;
    }

    /// <summary>刷存档主战员的存档是第 <paramref name="column"/> 列（0–2）。只记第一次。</summary>
    public void SetTarget(int column, string source)
    {
        if (TargetColumn is not null || column is < 0 or > 2)
        {
            return;
        }

        TargetColumn = column;
        TargetSource = source;
    }

    /// <summary>达标：第 <paramref name="column"/> 列（0–2）作为刷存档主战员的存档保留。只记第一次。</summary>
    public void KeepTarget(int column, string reason)
    {
        KeepColumn ??= column;
        MarkKeep(column, reason);
    }

    /// <summary>
    /// 要保留的那一列（第 <paramref name="column"/> 列，0–2）本帧没认出垃圾桶：列号固定，不影响删除其他列，
    /// 只在记录里写明（第一次出现的帧）。
    /// </summary>
    public void NoteKeepColumnMissing(int column, long frameSequence)
    {
        if (_keepColumnMissingNoted)
        {
            return;
        }

        _keepColumnMissingNoted = true;
        AddProblem($"要保留的刷存档主战员存档（第{column + 1}列）在帧 #{frameSequence} 没认出垃圾桶；列号固定，照常删除其他列");
    }

    public void MarkKeep(int column, string reason)
        => Mark(FindColumn(column), ChaosArchiveColumnAction.Keep, reason);

    public void MarkDelete(int column, string reason)
        => Mark(FindColumn(column), ChaosArchiveColumnAction.Delete, reason);

    /// <summary>本帧这一列（0–2）没做决定（例如读不到价值）：只在还没有任何决定时记下原因。</summary>
    public void NoteUndecided(int column, string reason)
    {
        var record = FindColumn(column);
        if (record is not null && record.Action == ChaosArchiveColumnAction.None)
        {
            record.Reason = reason;
        }
    }

    /// <summary>还没有决定的列全部记成 <paramref name="action"/>。</summary>
    public void MarkUndecided(ChaosArchiveColumnAction action, string reason)
    {
        foreach (var column in _columns.Where(column => column.Action == ChaosArchiveColumnAction.None))
        {
            column.Action = action;
            column.Reason = reason;
        }
    }

    /// <summary>名字 / 头像和队伍位次冲突，停止删除：记下原因，之后本页只保留。</summary>
    public void Stop(string reason)
    {
        KeepStopped = true;
        AddProblem(reason);
    }

    public void AddProblem(string problem)
    {
        if (!string.IsNullOrWhiteSpace(problem) && !_problems.Contains(problem, StringComparer.Ordinal))
        {
            _problems.Add(problem);
        }
    }

    /// <summary>点过垃圾桶的存档：本帧所有存档的价值都读到了、其中已经没有它时，确认已删除。</summary>
    public void ConfirmDeletions(IReadOnlyList<int?> currentValues)
    {
        ArgumentNullException.ThrowIfNull(currentValues);
        if (currentValues.Any(value => value is null))
        {
            return;
        }

        foreach (var column in _columns.Where(column =>
                     column.Action == ChaosArchiveColumnAction.Delete
                     && !column.DeleteConfirmed
                     && column.Reading.Value is not null))
        {
            var sameValueBefore = _columns.Count(other =>
                other.Reading.Value == column.Reading.Value
                && !(other.Action == ChaosArchiveColumnAction.Delete && other.DeleteConfirmed));
            var sameValueNow = currentValues.Count(value => value == column.Reading.Value);
            if (sameValueNow < sameValueBefore)
            {
                column.DeleteConfirmed = true;
            }
        }
    }

    /// <summary>写进日志列表的一行摘要。</summary>
    public string Summarize()
    {
        var columns = string.Join(
            "，",
            _columns.Select(column =>
                $"第{column.Column}列{(TargetColumn == column.Column - 1 ? "（刷存档主战员）" : string.Empty)}"
                + $" {FormatValue(column.Reading.Value)} {ActionText(column.Action)}"));
        return $"存档记录：{Mode}，{VerdictText(Verdict) ?? "未判定"}；{(columns.Length == 0 ? "没有认出存档" : columns)}";
    }

    /// <summary>一行 JSON（<c>k</c>=archive）。字段见 20-live-run-backlog.md「存储数据收集完成」一节。</summary>
    public string BuildRecord(
        string sessionId,
        string runId,
        DateTimeOffset endedAt,
        string endReason,
        string? screenshot)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("k", RecordKind);
            writer.WriteNumber("v", RecordVersion);
            writer.WriteString("t", FormatTimestamp(StartedAt));
            writer.WriteString("sid", sessionId);
            writer.WriteString("run", runId);
            writer.WriteString("end", FormatTimestamp(endedAt));
            writer.WriteString("endReason", endReason);
            writer.WriteNumber("frame", SnapshotFrameSequence);
            writer.WriteString("mode", Mode);
            WriteNumberOrNull(writer, "threshold", Threshold);
            WriteStringOrNull(writer, "verdict", VerdictText(Verdict));
            WriteStringOrNull(writer, "verdictSummary", VerdictSummary);
            writer.WriteStartObject("target");
            WriteStringOrNull(writer, "name", string.IsNullOrWhiteSpace(TargetName) ? null : TargetName);
            WriteNumberOrNull(writer, "teamSlot", TargetPosition is { } position ? position + 1 : null);
            writer.WriteBoolean("teamSlotConflict", TargetPositionConflict);
            WriteNumberOrNull(writer, "column", TargetColumn is { } target ? target + 1 : null);
            WriteStringOrNull(writer, "source", TargetSource);
            writer.WriteEndObject();
            WriteNumberOrNull(writer, "keepTb", KeepValue);
            writer.WriteBoolean("deleteStopped", KeepStopped);
            writer.WriteStartArray("problems");
            foreach (var problem in _problems)
            {
                writer.WriteStringValue(problem);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("columns");
            foreach (var column in _columns)
            {
                var reading = column.Reading;
                writer.WriteStartObject();
                writer.WriteNumber("column", column.Column);
                if (TargetColumn is { } targetColumn)
                {
                    writer.WriteBoolean("isTarget", targetColumn == column.Column - 1);
                }
                else
                {
                    writer.WriteNull("isTarget");
                }

                WriteNumberOrNull(writer, "pt", reading.Points);
                WriteNumberOrNull(writer, "ptMax", reading.PointsMax);
                WriteStringOrNull(writer, "ptText", reading.PointsText);
                WriteNumberOrNull(writer, "tb", reading.Value);
                WriteStringOrNull(writer, "tbText", reading.ValueText);
                writer.WriteBoolean("best", reading.Best);
                WriteIcon(writer, "star", reading.Star);
                WriteIcon(writer, "lock", reading.Lock);
                writer.WriteStartArray("trash");
                writer.WriteNumberValue(Math.Round(reading.TrashX, 4));
                writer.WriteNumberValue(Math.Round(reading.TrashY, 4));
                writer.WriteEndArray();
                writer.WriteString("action", ActionText(column.Action));
                WriteStringOrNull(writer, "reason", column.Reason);
                if (column.Action == ChaosArchiveColumnAction.Delete)
                {
                    writer.WriteBoolean("deleteConfirmed", column.DeleteConfirmed);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("iconNote", IconNote);
            WriteStringOrNull(writer, "screenshot", screenshot);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string? VerdictText(ChaosArchiveVerdictKind? verdict)
        => verdict switch
        {
            ChaosArchiveVerdictKind.ArchiveValue => "按存档价值",
            ChaosArchiveVerdictKind.Satisfied => "达标",
            ChaosArchiveVerdictKind.NotSatisfied => "未达标",
            ChaosArchiveVerdictKind.Incomplete => "证据不全",
            _ => null
        };

    public static string ActionText(ChaosArchiveColumnAction action)
        => action switch
        {
            ChaosArchiveColumnAction.Keep => "保留",
            ChaosArchiveColumnAction.Delete => "删除",
            _ => "未处理"
        };

    /// <summary>ISO-8601，本地时区，精确到毫秒（与 collect 记录相同）。</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    /// <summary>记录里第 <paramref name="column"/> 列（0–2）；定下读数的那一帧没认出这一列时为 null（决定不记）。</summary>
    private ChaosArchiveColumnRecord? FindColumn(int column)
        => _columns.FirstOrDefault(record => record.Column == column + 1);

    private static void Mark(ChaosArchiveColumnRecord? column, ChaosArchiveColumnAction action, string reason)
    {
        if (column is null)
        {
            return;
        }

        // 点过垃圾桶就是删除；之后的帧不会把它改回保留。
        if (column.Action == ChaosArchiveColumnAction.Delete && action != ChaosArchiveColumnAction.Delete)
        {
            return;
        }

        column.Action = action;
        column.Reason = reason;
    }

    private static string FormatValue(int? value) => value is { } tb ? $"{tb}TB" : "价值未读到";

    private static void WriteIcon(Utf8JsonWriter writer, string name, ChaosArchiveIconSample? sample)
    {
        if (sample is null)
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteNumber("luma", sample.Luma);
        writer.WriteNumber("sat", sample.Saturation);
        writer.WriteNumber("bright", sample.BrightRatio);
        writer.WriteEndObject();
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
}
