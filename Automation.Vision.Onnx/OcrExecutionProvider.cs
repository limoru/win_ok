using Microsoft.ML.OnnxRuntime;

namespace Automation.Vision.Onnx;

/// <summary>OCR 推理后端（应用级设置「OCR 推理后端」）。</summary>
public static class OcrBackends
{
    /// <summary>ONNX Runtime 自带的 CPU 推理（默认）。</summary>
    public const string Cpu = "cpu";

    /// <summary>
    /// OpenVINO 插件（Intel.ML.OnnxRuntime.EP.OpenVINO）跑在 CPU 上。i5-12500T 实测：24 张实机截图整帧 OCR
    /// 388～459 → 约 295 ms/张，CPU 占用 6.4 → 3.5 核，识别文字 504 行完全一致（2026-12-30）。
    /// 只对 Intel CPU 有效：12-31 实机（AMD CPU）上插件没有给出任何设备
    /// （「OpenVINO 没有 CPU 设备；可用: CPUExecutionProvider/CPU/AMD」），自动退回了 CPU。
    /// </summary>
    public const string OpenVino = "openvino";

    public static string Normalize(string? value)
        => string.Equals(value?.Trim(), OpenVino, StringComparison.OrdinalIgnoreCase) ? OpenVino : Cpu;
}

/// <summary>
/// 建 OCR 模型（检测 / 识别）的 ONNX 会话选项。后端取 <see cref="Preferred"/>（界面启动时按设置写入），
/// 环境变量 KES_OCR_EP 优先（cpu / openvino / openvino-gpu，测试用）；KES_OCR_OV_OPTIONS 追加 OpenVINO 选项
/// （key=value;key=value）。OpenVINO 加载失败时留在 CPU，<see cref="Status"/> 写明原因，不影响 OCR 本身。
/// </summary>
internal static class OcrExecutionProvider
{
    /// <summary>OpenVINO 插件注册名（每个进程只注册一次）。</summary>
    private const string RegistrationName = "kes_openvino_ep";

    /// <summary>插件 DLL（来自 Intel.ML.OnnxRuntime.EP.OpenVINO 包的 runtimes\win-x64\native）。</summary>
    private const string PluginFileName = "onnxruntime_providers_openvino_plugin.dll";

    private const string OpenVinoEpName = "OpenVINOExecutionProvider";

    private static readonly object Gate = new();
    private static bool _registered;
    private static string? _registrationError;

    /// <summary>界面设置的后端（<see cref="OcrBackends"/>）；要在第一次建 OCR 引擎之前写入。</summary>
    public static string Preferred { get; set; } = OcrBackends.Cpu;

    /// <summary>实际用上的后端说明（写进 [ocr] 日志和 collect 的 run 记录）。</summary>
    public static string Status { get; private set; } = "cpu";

    private static string Requested
    {
        get
        {
            var fromEnvironment = Environment.GetEnvironmentVariable("KES_OCR_EP");
            return string.IsNullOrWhiteSpace(fromEnvironment)
                ? Preferred
                : fromEnvironment.Trim().ToLowerInvariant();
        }
    }

    /// <summary>
    /// 按选定的后端建会话；OpenVINO 下建会话失败（模型编译出错等）时改用 CPU 重建，并记下原因，
    /// 之后的模型也都直接用 CPU。
    /// </summary>
    public static InferenceSession CreateSession(string modelPath)
    {
        using (var options = CreateSessionOptions())
        {
            if (!Status.StartsWith("openvino", StringComparison.Ordinal))
            {
                return new InferenceSession(modelPath, options);
            }

            try
            {
                return new InferenceSession(modelPath, options);
            }
            catch (Exception exception) when (exception is OnnxRuntimeException or InvalidOperationException)
            {
                lock (Gate)
                {
                    _registrationError = $"cpu (OpenVINO 建会话失败，已改用 CPU: {exception.Message})";
                    Status = _registrationError;
                }
            }
        }

        using var cpuOptions = CreateCpuOptions();
        return new InferenceSession(modelPath, cpuOptions);
    }

    private static SessionOptions CreateCpuOptions()
        => new()
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = OcrRuntimeOptions.Threads,
            InterOpNumThreads = 1
        };

    public static SessionOptions CreateSessionOptions()
    {
        var options = CreateCpuOptions();
        var requested = Requested;
        if (requested is OcrBackends.OpenVino or "openvino-cpu" or "openvino-gpu")
        {
            TryAppendOpenVino(
                options,
                requested == "openvino-gpu" ? OrtHardwareDeviceType.GPU : OrtHardwareDeviceType.CPU);
        }
        else
        {
            Status = "cpu";
        }

        return options;
    }

    /// <summary>插件 DLL 的位置：输出目录本身，或 runtimes\win-x64\native（不指定 RID 的构建）。</summary>
    internal static string? FindPluginLibrary()
    {
        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDirectory, PluginFileName),
                     Path.Combine(baseDirectory, "runtimes", "win-x64", "native", PluginFileName)
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void TryAppendOpenVino(SessionOptions options, OrtHardwareDeviceType deviceType)
    {
        try
        {
            var env = OrtEnv.Instance();
            lock (Gate)
            {
                if (_registrationError is not null)
                {
                    Status = _registrationError;
                    return;
                }

                if (!_registered)
                {
                    var library = FindPluginLibrary();
                    if (library is null)
                    {
                        _registrationError = "cpu (OpenVINO 组件不在程序目录：offline-nuget 里缺 intel.ml.onnxruntime.ep.openvino.1.9.0.nupkg？)";
                        Status = _registrationError;
                        return;
                    }

                    env.RegisterExecutionProviderLibrary(RegistrationName, library);
                    _registered = true;
                }
            }

            var devices = env.GetEpDevices();
            var device = devices.FirstOrDefault(candidate =>
                string.Equals(candidate.EpName, OpenVinoEpName, StringComparison.OrdinalIgnoreCase)
                && candidate.HardwareDevice.Type == deviceType);
            if (device is null)
            {
                Status = $"cpu (OpenVINO 没有 {deviceType} 设备；可用: "
                    + string.Join(", ", devices.Select(d => $"{d.EpName}/{d.HardwareDevice.Type}/{d.HardwareDevice.Vendor}"))
                    + ")";
                return;
            }

            options.AppendExecutionProvider(env, [device], ReadProviderOptions());
            Status = $"openvino-{deviceType.ToString().ToLowerInvariant()} ({device.HardwareDevice.Vendor})";
        }
        catch (Exception exception)
        {
            lock (Gate)
            {
                _registrationError = $"cpu (OpenVINO 加载失败: {exception.Message})";
                Status = _registrationError;
            }
        }
    }

    private static Dictionary<string, string> ReadProviderOptions()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var raw = Environment.GetEnvironmentVariable("KES_OCR_OV_OPTIONS");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        foreach (var pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator > 0)
            {
                result[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
            }
        }

        return result;
    }
}
