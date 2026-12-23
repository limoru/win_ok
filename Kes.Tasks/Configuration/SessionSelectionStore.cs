using System.Text;
using System.Text.Json;

namespace Kes.Tasks.Configuration;

public sealed record SessionSelectionState(
    string? TaskPlanModuleId,
    string? ChaosModeProfileId);

public sealed class SessionSelectionStore
{
    private readonly string _filePath;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
    private readonly Dictionary<string, SessionSelectionState> _sessions =
        new(StringComparer.Ordinal);

    public SessionSelectionStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("配置文件路径不能为空。", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
    }

    public string? LastError { get; private set; }

    public static string GetDefaultFilePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KesAutomation",
            "configs",
            "session-selections.json");

    public void Load()
    {
        _sessions.Clear();
        LastError = null;
        if (!File.Exists(_filePath))
        {
            return;
        }

        try
        {
            var document = JsonSerializer.Deserialize<SelectionDocument>(
                File.ReadAllText(_filePath, Encoding.UTF8),
                _jsonOptions);
            if (document?.Sessions is null)
            {
                return;
            }

            foreach (var (sessionId, selection) in document.Sessions)
            {
                if (!string.IsNullOrWhiteSpace(sessionId) && selection is not null)
                {
                    _sessions[sessionId.Trim()] = selection;
                }
            }
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
        }
    }

    public SessionSelectionState? Get(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _sessions.GetValueOrDefault(sessionId.Trim());
    }

    public void Save(
        string sessionId,
        string? taskPlanModuleId,
        string? chaosModeProfileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessions[sessionId.Trim()] = new SessionSelectionState(
            NormalizeId(taskPlanModuleId),
            NormalizeId(chaosModeProfileId));
        Persist();
    }

    private void Persist()
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var document = new SelectionDocument
        {
            Sessions = new Dictionary<string, SessionSelectionState>(
                _sessions,
                StringComparer.Ordinal)
        };
        var json = JsonSerializer.Serialize(document, _jsonOptions);
        var temporaryPath = _filePath + ".tmp";
        File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
        File.Move(temporaryPath, _filePath, true);
        LastError = null;
    }

    private static string? NormalizeId(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class SelectionDocument
    {
        public Dictionary<string, SessionSelectionState> Sessions { get; init; } =
            new(StringComparer.Ordinal);
    }
}
