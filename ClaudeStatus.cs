using System.IO;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Notch;

public enum ClaudeState { Idle, Done, Working, NeedsYou }

public sealed class ClaudeSession
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string Name { get; set; } = "";
    public string Cwd { get; set; } = "";
    public string Message { get; set; } = "";
    /// <summary>Unix ms when the hook fired.</summary>
    public long Ts { get; set; }
    /// <summary>Hook event that set the state ("Stop", "PreToolUse"...).</summary>
    public string Event { get; set; } = "";
    /// <summary>This turn's tool calls, oldest first ("Read cart.ts", "Bash: npm test").</summary>
    public List<ClaudeStep> Steps { get; set; } = [];
    /// <summary>Finished tool calls this turn by kind: reads, searches, edits, commands, other.</summary>
    public Dictionary<string, int> Counts { get; set; } = [];
    /// <summary>Files edited or written this turn (basenames).</summary>
    public List<string> Files { get; set; } = [];
    /// <summary>Process chain above Claude, nearest first, for jump-to-window.</summary>
    public List<ClaudePid> Pids { get; set; } = [];

    /// <summary>"1 file read, 1 command, changed checkout.ts"</summary>
    [JsonIgnore]
    public string Summary
    {
        get
        {
            static string N(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
            var parts = new List<string>();
            if (Counts.GetValueOrDefault("reads") is int r and > 0) parts.Add(N(r, "file read", "files read"));
            if (Counts.GetValueOrDefault("searches") is int f and > 0) parts.Add(N(f, "search", "searches"));
            if (Counts.GetValueOrDefault("commands") is int c and > 0) parts.Add(N(c, "command", "commands"));
            if (Counts.GetValueOrDefault("other") is int o and > 0) parts.Add(N(o, "other tool", "other tools"));
            if (Files.Count > 0) parts.Add("changed " + string.Join(", ", Files.Take(3)) + (Files.Count > 3 ? $" +{Files.Count - 3}" : ""));
            else if (Counts.GetValueOrDefault("edits") is int e and > 0) parts.Add(N(e, "edit", "edits"));
            return parts.Count == 0 ? "No tools used" : string.Join(", ", parts);
        }
    }

    [JsonIgnore]
    public ClaudeState Kind => State switch
    {
        "needs_you" => ClaudeState.NeedsYou,
        "working" => ClaudeState.Working,
        "done" => ClaudeState.Done,
        _ => ClaudeState.Idle,
    };

    [JsonIgnore] public DateTime When => DateTimeOffset.FromUnixTimeMilliseconds(Ts).LocalDateTime;

    /// <summary>
    /// Nothing updated for a while = treat as idle (Claude was interrupted, or you already saw it).
    /// A pending question gets longer, since that's the one thing you can't afford to miss.
    /// </summary>
    public bool IsStale(DateTime now) => now - When > (Kind == ClaudeState.NeedsYou ? TimeSpan.FromMinutes(60) : TimeSpan.FromMinutes(10));
}

public sealed class ClaudeStep
{
    public long Ts { get; set; }
    public string Text { get; set; } = "";
}

public sealed class ClaudePid
{
    public int Pid { get; set; }
    public string Exe { get; set; } = "";
}

file sealed class ClaudeStateDoc
{
    public Dictionary<string, ClaudeSession> Sessions { get; set; } = [];
}

/// <summary>
/// ~/.notch/claude-state.json, written by the plugin's notch-state.py from Claude Code hooks.
/// Read-only on this side.
/// </summary>
public sealed class ClaudeStatusFile : IDisposable
{
    public static readonly string FilePath = Path.Combine(FocusSessionFile.Dir, "claude-state.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly FileSystemWatcher _watcher;

    /// <summary>Fires on a background thread, several times per write. Debounce on the UI side.</summary>
    public event Action? Changed;

    public ClaudeStatusFile()
    {
        Directory.CreateDirectory(FocusSessionFile.Dir);
        _watcher = new FileSystemWatcher(FocusSessionFile.Dir, "claude-state.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => Changed?.Invoke();
        _watcher.Created += (_, _) => Changed?.Invoke();
        _watcher.Deleted += (_, _) => Changed?.Invoke();
        _watcher.Renamed += (_, _) => Changed?.Invoke();
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Every session in the file, stale ones included. Empty on a missing or half-written file.</summary>
    public List<ClaudeSession> Load()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath)) return [];
                // Share Delete too: the hook swaps the file in with a rename while we may be reading.
                using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                var doc = JsonSerializer.Deserialize<ClaudeStateDoc>(reader.ReadToEnd(), Json);
                if (doc == null) return [];
                foreach (var (id, s) in doc.Sessions) s.Id = id;
                return doc.Sessions.Values.ToList();
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(30);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    /// <summary>The session the pill should show: most urgent first, newest within a tier.</summary>
    public static ClaudeSession? MostUrgent(IEnumerable<ClaudeSession> sessions, DateTime now) =>
        sessions.Where(s => s.Kind != ClaudeState.Idle && !s.IsStale(now))
                .OrderByDescending(s => s.Kind)
                .ThenByDescending(s => s.Ts)
                .FirstOrDefault();

    public void Dispose() => _watcher.Dispose();
}

/// <summary>Plain Windows toasts for an unpackaged app: register an AppUserModelID under HKCU, then show.</summary>
public static class Toasts
{
    private const string AppId = "Notch.Claude";
    private static ToastNotifier? _notifier;
    private static bool _failed;

    public static void Show(string title, string body)
    {
        if (_failed) return;
        try
        {
            if (_notifier == null)
            {
                using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
                    key.SetValue("DisplayName", "Claude (Notch)");
                _notifier = ToastNotificationManager.CreateToastNotifier(AppId);
            }

            var xml = new XmlDocument();
            xml.LoadXml($"""
                <toast>
                  <visual>
                    <binding template="ToastGeneric">
                      <text>{SecurityElement.Escape(title)}</text>
                      <text>{SecurityElement.Escape(body)}</text>
                    </binding>
                  </visual>
                </toast>
                """);
            _notifier.Show(new ToastNotification(xml) { Tag = "claude", ExpirationTime = DateTimeOffset.Now.AddMinutes(30) });
        }
        catch (Exception)
        {
            // Toasts are a nice-to-have. If Windows refuses (policy, missing WinRT), the pill still shows the state.
            _failed = true;
        }
    }
}
