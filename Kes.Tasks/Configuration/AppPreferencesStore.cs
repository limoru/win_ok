using System.Text;
using System.Text.Json;

namespace Kes.Tasks.Configuration;

/// <summary>应用级开关（与任务方案无关）。新增字段要给默认值：旧文件里没有的字段按默认值读。</summary>
public sealed record AppPreferences
{
    /// <summary>「采集分支预测数据」：界面把 collect 记录写到 logs\collect（默认开）。</summary>
    public bool CollectBranchPredictionData { get; init; } = true;

    /// <summary>「OCR 推理后端」：cpu（默认）或 openvino（重启后生效；OpenVINO 不可用时自动用 CPU）。</summary>
    public string OcrBackend { get; init; } = "cpu";
}

/// <summary>
/// 应用级开关的持久化：%LOCALAPPDATA%\KesAutomation\configs\app-preferences.json，
/// 写法与 <see cref="SessionSelectionStore"/> 相同（先写 .tmp 再替换）。读失败时保留默认值并记 <see cref="LastError"/>。
/// </summary>
public sealed class AppPreferencesStore
{
    private readonly string _filePath;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public AppPreferencesStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("配置文件路径不能为空。", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
    }

    public string FilePath => _filePath;

    public AppPreferences Current { get; private set; } = new();

    public string? LastError { get; private set; }

    public static string GetDefaultFilePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KesAutomation",
            "configs",
            "app-preferences.json");

    public void Load()
    {
        Current = new AppPreferences();
        LastError = null;
        if (!File.Exists(_filePath))
        {
            return;
        }

        try
        {
            Current = JsonSerializer.Deserialize<AppPreferences>(
                          File.ReadAllText(_filePath, Encoding.UTF8),
                          _jsonOptions)
                      ?? new AppPreferences();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LastError = exception.Message;
        }
    }

    public void Save(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Current = preferences;
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(preferences, _jsonOptions);
        var temporaryPath = _filePath + ".tmp";
        File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
        File.Move(temporaryPath, _filePath, true);
        LastError = null;
    }
}
