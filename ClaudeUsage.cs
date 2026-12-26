using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Notch;

/// <summary>One plan window: five_hour or seven_day.</summary>
public sealed record UsageWindow(string Kind, double Percent, DateTimeOffset? ResetsAt);

/// <summary>What ~/.notch/usage.json said, already judged against "now" (windows past their reset are dropped).</summary>
public sealed record UsageSnapshot(DateTimeOffset Updated, UsageWindow? FiveHour, UsageWindow? Week)
{
    public bool IsEmpty => FiveHour == null && Week == null;
}

/// <summary>
/// Plan usage written by the Claude Code plugin (~/.claude/skills/notch-usage): every Claude Code session hands it
/// $.session.usage().rateLimits on session.measure (after each turn, and whenever a window moves a whole point),
/// the same figures the documented status line rate_limits carry. Format:
/// {"updated":"ISO","rateLimits":[{"kind":"five_hour","percentUsed":23.5,"resetsAt":"ISO"}]}
/// </summary>
public sealed class ClaudeUsageFile : IDisposable
{
    public static readonly string FilePath = Path.Combine(FocusSessionFile.Dir, "usage.json");

    private readonly FileSystemWatcher _watcher;

    /// <summary>Fires on a background thread, several times per write. Debounce on the UI side.</summary>
    public event Action? Changed;

    public ClaudeUsageFile()
    {
        Directory.CreateDirectory(FocusSessionFile.Dir);
        _watcher = new FileSystemWatcher(FocusSessionFile.Dir, "usage.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => Changed?.Invoke();
        _watcher.Created += (_, _) => Changed?.Invoke();
        _watcher.Deleted += (_, _) => Changed?.Invoke();
        _watcher.Renamed += (_, _) => Changed?.Invoke();
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Null when missing or unreadable. The mod's write isn't atomic, so a half-written file retries twice.</summary>
    public UsageSnapshot? Load(DateTimeOffset now)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return Parse(reader.ReadToEnd(), now);
            }
            catch (Exception) when (attempt < 2) { Thread.Sleep(40); }
            catch (Exception) { return null; }
        }
    }

    /// <summary>Throws on malformed JSON (Load turns that into null). Windows whose reset already passed are dropped.</summary>
    public static UsageSnapshot? Parse(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        DateTimeOffset updated = root.TryGetProperty("updated", out var u) && u.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var up) ? up : DateTimeOffset.MinValue;
        UsageWindow? five = null, week = null;
        if (root.TryGetProperty("rateLimits", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var w in arr.EnumerateArray())
            {
                if (w.ValueKind != JsonValueKind.Object) continue;
                string kind = w.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : "";
                if (!w.TryGetProperty("percentUsed", out var p) || p.ValueKind != JsonValueKind.Number) continue;
                DateTimeOffset? resets = w.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ro) ? ro : null;
                // Past its reset the window has rolled over; the old percent is wrong, so show nothing for it.
                if (resets is { } at && at <= now) continue;
                var win = new UsageWindow(kind, Math.Clamp(p.GetDouble(), 0, 100), resets);
                if (kind == "five_hour") five = win;
                else if (kind == "seven_day") week = win;
            }
        }
        return new UsageSnapshot(updated, five, week);
    }

    /// <summary>"23% · resets 3:10 PM" / "41% · resets Thu 9 AM", in the PC's time zone.</summary>
    public static string Describe(UsageWindow w, DateTimeOffset now)
    {
        string pct = $"{Math.Round(w.Percent):0}%";
        if (w.ResetsAt is not { } at) return pct;
        var tz = CalendarFeed.Zone;
        var local = TimeZoneInfo.ConvertTime(at, tz);
        var today = TimeZoneInfo.ConvertTime(now, tz).Date;
        var inv = CultureInfo.InvariantCulture;
        string time = local.Minute == 0 ? local.ToString("h tt", inv) : local.ToString("h:mm tt", inv);
        string when = local.Date == today ? time
                    : local.Date == today.AddDays(1) ? "tmrw " + time
                    : local.ToString("ddd ", inv) + time;
        return $"{pct} · resets {when}";
    }

    public void Dispose() => _watcher.Dispose();
}
