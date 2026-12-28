using System.Globalization;
using Automation.Core.Targeting;
using System.Text;
using System.Text.Json;

namespace Kes.Tasks;

/// <summary>
/// 路由样本采集（预测式区域 OCR 的第一步，只收集不影响现有行为）：
/// 每次点击发出后，往 diagnostics/route-samples.jsonl 追加一行：
/// 什么时候、哪个 route、什么动作、点了相对坐标哪里、帧序号、当时的 PageStateKey。
/// 与 branch-prediction.jsonl 的 from/to route 按时间+帧序号对齐，即可统计
/// 「某 route 点击后 → 到哪个 route → 下一屏第一下大概点哪」。
/// </summary>
public sealed partial class ChaosModeTask
{
    private static readonly object RouteSampleLock = new();
    /// <summary>样本目录固定在仓库根（AutomationPlatform.slnx 所在目录）的 diagnostics/ 下。</summary>
    private static string ResolveDiagnosticsRoot(string baseDir)
    {
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AutomationPlatform.slnx")))
            {
                return Path.Combine(dir.FullName, "diagnostics");
            }
        }

        return Path.Combine(baseDir, "diagnostics");
    }

    private static void WriteClickSample(ChaosModePage page, RelativePoint point, string message)
    {
        try
        {
            page.State.LastClickRelativeX = point.X;
            page.State.LastClickRelativeY = point.Y;
            var root = ResolveDiagnosticsRoot(AppContext.BaseDirectory);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "route-samples.jsonl");
            var line = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"at\":\"{0:o}\",\"route\":{1},\"action\":{2},\"x\":{3:0.000},\"y\":{4:0.000},\"frame\":{5},\"stateKey\":{6}}}\n",
                DateTimeOffset.Now,
                JsonSerializer.Serialize(page.State.CurrentRouteId ?? string.Empty),
                JsonSerializer.Serialize(message ?? string.Empty),
                point.X,
                point.Y,
                page.FrameSequence,
                JsonSerializer.Serialize(page.Observation?.StateKey.Value ?? string.Empty));
            lock (RouteSampleLock)
            {
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 采样失败不能影响主流程。
        }
    }
}
