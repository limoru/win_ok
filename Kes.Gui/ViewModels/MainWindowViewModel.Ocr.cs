using System.IO;
using Automation.Vision.Onnx;

namespace Kes.Gui.ViewModels;

/// <summary>
/// 「开发测试」页「OCR 推理后端」开关（用户 2026-12-30 同意）：开 = OpenVINO（CPU 上跑），关 = ONNX Runtime CPU。
/// 保存在 app-preferences.json，OCR 引擎第一次建好后就不再换，改了要重启。OpenVINO 加载失败时自动用 CPU，
/// 会话日志里写一行「OCR 推理后端：…」。
/// </summary>
public sealed partial class MainWindowViewModel
{
    private bool _isOpenVinoOcrEnabled;
    private string _ocrBackendStatusText = string.Empty;

    public bool IsOpenVinoOcrEnabled
    {
        get => _isOpenVinoOcrEnabled;
        set
        {
            if (!SetProperty(ref _isOpenVinoOcrEnabled, value))
            {
                return;
            }

            var backend = value ? OcrBackends.OpenVino : OcrBackends.Cpu;
            try
            {
                AppPreferences.Save(AppPreferences.Current with { OcrBackend = backend });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppendLog("developer", $"OCR 推理后端保存失败：{exception.Message}", "warning");
            }

            OcrBackendStatusText = $"已改为{Describe(backend)}，重启程序后生效（本次运行：{Describe(_startupOcrBackend)}）。";
        }
    }

    public string OcrBackendStatusText
    {
        get => _ocrBackendStatusText;
        private set => SetProperty(ref _ocrBackendStatusText, value);
    }

    private string _startupOcrBackend = OcrBackends.Cpu;

    /// <summary>InitializeBranchCollect 读完 app-preferences.json 后调用：在任何会话建 OCR 引擎之前定下后端。</summary>
    private void InitializeOcrBackend()
    {
        _startupOcrBackend = OcrBackends.Normalize(AppPreferences.Current.OcrBackend);
        PpOcrEngine.PreferredBackend = _startupOcrBackend;
        _isOpenVinoOcrEnabled = _startupOcrBackend == OcrBackends.OpenVino;
        _ocrBackendStatusText = $"本次运行：{Describe(_startupOcrBackend)}。实际用上的后端在会话日志「OCR 推理后端：」那一行。";
    }

    private static string Describe(string backend)
        => backend == OcrBackends.OpenVino ? "OpenVINO" : "CPU（ONNX Runtime）";
}
