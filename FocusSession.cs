using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Notch;

public sealed class FocusStep
{
    public string Text { get; set; } = "";
    public int? Minutes { get; set; }
    public bool Done { get; set; }
}

public sealed class FocusSession
{
    public string Title { get; set; } = "";
    public List<FocusStep> Tasks { get; set; } = [];

    [JsonIgnore] public int DoneCount => Tasks.Count(t => t.Done);
    [JsonIgnore] public FocusStep? Current => Tasks.FirstOrDefault(t => !t.Done);
}

/// <summary>
/// The hand-off point between Claude and the notch: ~/.notch/session.json.
/// Claude's /focus skill writes the steps; the notch watches the file and writes back check-offs.
/// </summary>
public sealed class FocusSessionFile : IDisposable
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("NOTCH_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".notch");
    public static readonly string FilePath = Path.Combine(Dir, "session.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Keep "+", emoji, etc. literal so the file stays readable when Claude edits it.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly FileSystemWatcher _watcher;

    /// <summary>Fires on a background thread, possibly several times per save. Debounce on the UI side.</summary>
    public event Action? Changed;

    public FocusSessionFile()
    {
        Directory.CreateDirectory(Dir);
        _watcher = new FileSystemWatcher(Dir, "session.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => Changed?.Invoke();
        _watcher.Created += (_, _) => Changed?.Invoke();
        _watcher.Deleted += (_, _) => Changed?.Invoke();
        _watcher.Renamed += (_, _) => Changed?.Invoke();
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Null session with null error = no file, nothing to show.</summary>
    public (FocusSession? Session, string? Error) Load()
    {
        if (!File.Exists(FilePath)) return (null, null);

        // The writer may still hold the file for a moment.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                string text = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(text)) return (null, null);
                var session = JsonSerializer.Deserialize<FocusSession>(text, Json);
                return (session, null);
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(50);
            }
            catch (JsonException ex)
            {
                return (null, $"session.json is broken: {ex.Message}");
            }
        }
    }

    /// <summary>When the file was last written: a /focus session from an earlier day is stale.</summary>
    public static DateTime? LastWritten => File.Exists(FilePath) ? File.GetLastWriteTime(FilePath) : null;

    public void Save(FocusSession session)
    {
        // Write-then-rename so a reader never sees half a file.
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(session, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public void Dispose() => _watcher.Dispose();
}
