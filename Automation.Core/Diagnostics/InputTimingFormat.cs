using System.Globalization;
using System.Text;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;

namespace Automation.Core.Diagnostics;

/// <summary>
/// 输入 / 抓帧耗时细分在 analysis 日志里的写法（批次 W7，<c>[click] sent</c>、<c>[input] sent</c> 行）。
/// 毫秒保留 1 位小数，固定用 InvariantCulture。字段名与采集记录的 <c>in</c> / <c>cap</c> 相同。
/// </summary>
public static class InputTimingFormat
{
    /// <summary>
    /// 例：<c> call=801.7 via=post gate=0.0 res=801.3(win=143 q=21 name=3.2 pq=1 path=797.0 hit=797.9) post=0.2 mark=0.0</c>；
    /// 输入通道不提供细分时只有 <c> call=… via=- mark=…</c>；还没有输入时为空串。
    /// </summary>
    public static string FormatInput(InputTiming? timing)
    {
        if (timing is null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(160);
        builder.Append(' ');
        Append(builder, "call", timing.CallMs);
        var sink = timing.Sink;
        if (sink is null)
        {
            builder.Append(" via=-");
        }
        else
        {
            builder.Append(" via=").Append(sink.Method);
            Append(builder, "gate", sink.GateMs);
            Append(builder, "res", sink.ResolveMs);
            builder.Append(FormatResolve(sink.Resolve));
            if (sink.PostMs is { } post)
            {
                Append(builder, "post", post);
            }

            if (sink.ForegroundMs is { } foreground)
            {
                Append(builder, "fg", foreground);
            }
        }

        Append(builder, "mark", timing.MarkMs);
        return builder.ToString();
    }

    /// <summary>例：<c>(win=143 q=21 name=3.2 pq=1 path=797.0 hit=797.9)</c>；固定句柄 <c>(fixed)</c>；没有细分为空串。</summary>
    public static string FormatResolve(WindowResolveStats? resolve)
    {
        if (resolve is null)
        {
            return string.Empty;
        }

        if (resolve.FixedHandle)
        {
            return "(fixed)";
        }

        if (resolve.CachedHandle)
        {
            return "(cached)";
        }

        var builder = new StringBuilder(80);
        builder.Append("(win=").Append(resolve.Windows.ToString(CultureInfo.InvariantCulture));
        builder.Append(" q=").Append(resolve.ProcessQueries.ToString(CultureInfo.InvariantCulture));
        Append(builder, "name", resolve.ProcessNameMs);
        builder.Append(" pq=").Append(resolve.PathQueries.ToString(CultureInfo.InvariantCulture));
        Append(builder, "path", resolve.ProcessPathMs);
        Append(builder, "hit", resolve.MatchMs);
        if (!resolve.Found)
        {
            builder.Append(" not-found");
        }

        builder.Append(')');
        return builder.ToString();
    }

    /// <summary>
    /// 例：<c>be=PrintWindow wake=idle wait=598.7/600 res=801.2(win=…) grab=38.5 cvt=9.1 tot=849.0</c>；没有细分为空串。
    /// </summary>
    public static string FormatCapture(FrameCaptureStats? capture)
    {
        if (capture is null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(160);
        builder.Append("be=").Append(capture.Backend);
        builder.Append(" wake=").Append(capture.Wake);
        Append(builder, "wait", capture.WaitMs);
        builder.Append('/').Append(capture.WaitPlanMs.ToString(CultureInfo.InvariantCulture));
        Append(builder, "res", capture.ResolveMs);
        builder.Append(FormatResolve(capture.Resolve));
        if (capture.FallbackMs is { } fallback)
        {
            Append(builder, "fb", fallback);
        }

        Append(builder, "grab", capture.GrabMs);
        Append(builder, "cvt", capture.ConvertMs);
        Append(builder, "tot", capture.TotalMs);
        return builder.ToString();
    }

    /// <summary>毫秒保留 1 位小数（InvariantCulture）；非有限值写 <c>-</c>。</summary>
    public static string Tenths(double value)
        => double.IsFinite(value)
            ? Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture)
            : "-";

    private static void Append(StringBuilder builder, string name, double value)
    {
        if (builder.Length > 0 && builder[^1] is not ('(' or ' '))
        {
            builder.Append(' ');
        }

        builder.Append(name).Append('=').Append(Tenths(value));
    }
}
