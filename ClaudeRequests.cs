using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Notch;

public sealed class QuestionOption
{
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class ClaudeQuestion
{
    public string Question { get; set; } = "";
    public string Header { get; set; } = "";
    public bool MultiSelect { get; set; }
    public List<QuestionOption> Options { get; set; } = [];
}

/// <summary>One waiting permission prompt, written by ~/.claude/hooks/notch-permission.py.</summary>
public sealed class PendingRequest
{
    public string Id { get; set; } = "";
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Cwd { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    /// <summary>"tool", "question" (AskUserQuestion) or "plan" (ExitPlanMode).</summary>
    public string Kind { get; set; } = "tool";
    public List<ClaudeQuestion> Questions { get; set; } = [];
    public int Pid { get; set; }
    public long Ts { get; set; }
    public long Expires { get; set; }

    [JsonIgnore] public bool IsQuestion => Kind == "question" && Questions.Count > 0;
}

/// <summary>
/// ~/.notch/pending/*.json in, ~/.notch/responses/&lt;id&gt;.json out. The hook process owns both files and
/// deletes them when it finishes; the notch only drops pending files whose hook process is gone.
/// </summary>
public sealed class ClaudeRequestQueue : IDisposable
{
    public static readonly string PendingDir = Path.Combine(FocusSessionFile.Dir, "pending");
    public static readonly string ResponseDir = Path.Combine(FocusSessionFile.Dir, "responses");
    /// <summary>The hook only waits for the notch while this file is fresh (rewritten every 2 s).</summary>
    public static readonly string HeartbeatPath = Path.Combine(FocusSessionFile.Dir, "notch.alive");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly FileSystemWatcher _watcher;

    /// <summary>Background thread, several times per write. Debounce on the UI side.</summary>
    public event Action? Changed;

    public ClaudeRequestQueue()
    {
        Directory.CreateDirectory(PendingDir);
        Directory.CreateDirectory(ResponseDir);
        _watcher = new FileSystemWatcher(PendingDir, "*.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => Changed?.Invoke();
        _watcher.Created += (_, _) => Changed?.Invoke();
        _watcher.Deleted += (_, _) => Changed?.Invoke();
        _watcher.Renamed += (_, _) => Changed?.Invoke();
        _watcher.EnableRaisingEvents = true;
    }

    public static void Beat()
    {
        try
        {
            File.WriteAllText(HeartbeatPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Stop the hooks from waiting on us right away (on quit), instead of after the heartbeat goes stale.</summary>
    public static void Retire()
    {
        try { File.Delete(HeartbeatPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Open requests, oldest first. Skips half-written files and ones whose hook process died.</summary>
    public List<PendingRequest> Load()
    {
        var list = new List<PendingRequest>();
        string[] files;
        try { files = Directory.GetFiles(PendingDir, "*.json"); }
        catch (IOException) { return list; }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var path in files)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                var req = JsonSerializer.Deserialize<PendingRequest>(reader.ReadToEnd(), Json);
                if (req == null || string.IsNullOrEmpty(req.Id)) continue;
                bool expired = req.Expires > 0 && now > req.Expires + 15_000;
                if (expired || !IsAlive(req.Pid))
                {
                    TryDelete(path);
                    continue;
                }
                list.Add(req);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Mid-write or just deleted; the watcher fires again.
            }
        }
        return list.OrderBy(r => r.Ts).ToList();
    }

    /// <summary>decision: "allow", "deny" or "pass" (leave it to the editor / terminal dialog).</summary>
    public static bool Respond(string id, string decision, Dictionary<string, string>? answers = null, string? message = null)
    {
        var body = new Dictionary<string, object> { ["decision"] = decision };
        if (answers != null) body["answers"] = answers;
        if (!string.IsNullOrWhiteSpace(message)) body["message"] = message;
        var path = Path.Combine(ResponseDir, id + ".json");
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(ResponseDir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(body));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsAlive(int pid)
    {
        if (pid <= 0) return true; // Unknown: let the expiry handle it.
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _watcher.Dispose();
}
