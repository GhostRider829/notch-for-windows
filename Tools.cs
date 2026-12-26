using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;

namespace Notch;

/// <summary>Keeps the PC from idle-sleeping while a Claude session is working or waiting on you. Display can still turn off.</summary>
public static class KeepAwake
{
    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;
    public static bool Holding { get; private set; }

    /// <summary>Call from the UI thread: the request belongs to the calling thread and lasts until changed.</summary>
    public static void Set(bool hold)
    {
        if (hold == Holding) return;
        if (SetThreadExecutionState(hold ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS) != 0) Holding = hold;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}

/// <summary>Small persisted toggles: ~/.notch/settings.json.</summary>
public sealed class NotchSettings
{
    public bool KeepAwake { get; set; } = true;
    public bool Dictation { get; set; } = true;
    /// <summary>The lid part of keep-awake (right-click menu). Off by default: a closed laptop that stays awake gets hot in a bag.</summary>
    public bool LidAwake { get; set; } = false;
    /// <summary>Last expanded tab: "Now", "Claude" or "Tools".</summary>
    public string Tab { get; set; } = "Now";
    /// <summary>Non-null only while the notch has the lid action overridden: the values to put back.</summary>
    public LidOverride? LidOverride { get; set; }

    public static readonly string DefaultPath = Path.Combine(FocusSessionFile.Dir, "settings.json");
    /// <summary>Self-tests point this at a temp file so they never touch the real settings.</summary>
    public static string FilePath { get; set; } = DefaultPath;

    [System.Text.Json.Serialization.JsonIgnore] public string? LastSaveError { get; private set; }

    public static NotchSettings Load()
    {
        try { return JsonSerializer.Deserialize<NotchSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception) { return new(); }
    }

    /// <summary>Atomic write (tmp + move), so a crash mid-save can't lose the recorded lid values.</summary>
    public bool Save()
    {
        try
        {
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
            LastSaveError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastSaveError = ex.Message;
            return false;
        }
    }
}

/// <summary>Per-app volume: Core Audio sessions on the default playback device, one row per app.</summary>
public static class VolumeMixer
{
    public sealed record App(string Key, string Name, float Volume, bool Playing, int Pid);

    /// <summary>Apps with an active (playing) session; system sounds excluded.</summary>
    public static List<App> List(bool includeSilent = false)
    {
        var apps = new Dictionary<string, App>();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var mgr = device.AudioSessionManager;
        mgr.RefreshSessions();
        var sessions = mgr.Sessions;
        for (int i = 0; i < sessions.Count; i++)
        {
            using var s = sessions[i];
            if (s.IsSystemSoundsSession) continue;
            bool playing = s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
            if (!playing && !includeSilent) continue;
            int pid = (int)s.GetProcessID;
            string name = AppName(pid, s.DisplayName);
            string key = name.ToLowerInvariant();
            float vol = s.SimpleAudioVolume.Volume;
            if (apps.TryGetValue(key, out var have)) apps[key] = have with { Playing = have.Playing || playing };
            else apps[key] = new App(key, name, vol, playing, pid);
        }
        return apps.Values.OrderBy(a => a.Name).ToList();
    }

    /// <summary>Sets every session of that app (browsers open several).</summary>
    public static void SetVolume(string key, float volume)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var mgr = device.AudioSessionManager;
        mgr.RefreshSessions();
        var sessions = mgr.Sessions;
        for (int i = 0; i < sessions.Count; i++)
        {
            using var s = sessions[i];
            if (s.IsSystemSoundsSession) continue;
            if (AppName((int)s.GetProcessID, s.DisplayName).ToLowerInvariant() == key)
                s.SimpleAudioVolume.Volume = Math.Clamp(volume, 0f, 1f);
        }
    }

    private static readonly Dictionary<int, string> Names = [];

    private static string AppName(int pid, string display)
    {
        if (Names.TryGetValue(pid, out var cached)) return cached;
        string name = display.StartsWith('@') ? "" : display;
        if (name.Length == 0)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                try { name = p.MainModule?.FileVersionInfo.FileDescription ?? ""; } catch (Exception) { }
                if (string.IsNullOrWhiteSpace(name)) name = p.ProcessName;
            }
            catch (Exception) { name = $"PID {pid}"; }
        }
        Names[pid] = name;
        return name;
    }
}

/// <summary>Quick conversions for files dropped on the notch. Output lands next to the source.</summary>
public static class Converter
{
    public static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff" };
    public static readonly HashSet<string> Heic = new(StringComparer.OrdinalIgnoreCase) { ".heic", ".heif" };
    public static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v", ".wmv" };
    public static readonly HashSet<string> Docs = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".doc", ".pptx", ".ppt", ".xlsx", ".xls", ".odt", ".odp", ".ods", ".rtf" };

    /// <summary>Target formats offered for a file, e.g. ["jpg", "webp"] for a .png.</summary>
    public static List<string> Targets(string path)
    {
        string ext = Path.GetExtension(path);
        string self = ext.TrimStart('.').ToLowerInvariant().Replace("jpeg", "jpg");
        IEnumerable<string> all =
            Images.Contains(ext) ? ["png", "jpg", "webp"] :
            Heic.Contains(ext) ? ["jpg", "png"] :
            Videos.Contains(ext) ? ["mp4", "gif"] :
            Docs.Contains(ext) && Soffice != null ? ["pdf"] : [];
        return all.Where(t => t != self).ToList();
    }

    private static readonly Lazy<string?> FfmpegPath = new(() => Find("ffmpeg.exe",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages"),
        "Gyan.FFmpeg*", Path.Combine("bin", "ffmpeg.exe")));
    public static string? Ffmpeg => FfmpegPath.Value;

    private static readonly Lazy<string?> SofficePath = new(() =>
        new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LibreOffice", "program", "soffice.exe"),
        }.FirstOrDefault(File.Exists) ?? OnPath("soffice.exe"));
    public static string? Soffice => SofficePath.Value;

    private static string? OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim(), exe)).FirstOrDefault(File.Exists);

    /// <summary>PATH first, then winget's package folder (the notch may start before PATH picks it up).</summary>
    private static string? Find(string exe, string root, string pattern, string tail)
    {
        if (OnPath(exe) is { } hit) return hit;
        if (!Directory.Exists(root)) return null;
        foreach (var pkg in Directory.GetDirectories(root, pattern))
            foreach (var build in Directory.GetDirectories(pkg))
                if (File.Exists(Path.Combine(build, tail))) return Path.Combine(build, tail);
        return null;
    }

    /// <summary>"photo.webp", or "photo (1).webp" when that's taken. Never overwrites.</summary>
    public static string OutputPath(string source, string target)
    {
        string dir = Path.GetDirectoryName(source)!, stem = Path.GetFileNameWithoutExtension(source);
        string path = Path.Combine(dir, $"{stem}.{target}");
        for (int n = 1; File.Exists(path); n++) path = Path.Combine(dir, $"{stem} ({n}).{target}");
        return path;
    }

    public static async Task<string> ConvertAsync(string source, string target, CancellationToken ct = default)
    {
        string ext = Path.GetExtension(source);
        string output = OutputPath(source, target);
        if (Heic.Contains(ext))
        {
            await Task.Run(() => HeicToImage(source, output, target), ct);
            return output;
        }
        if (target == "pdf")
        {
            if (Soffice == null) throw new InvalidOperationException("LibreOffice isn't installed");
            string outDir = Path.Combine(Path.GetTempPath(), "notch-pdf-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(outDir);
            await Run(Soffice, ["--headless", "--convert-to", "pdf", "--outdir", outDir, source], ct);
            string made = Path.Combine(outDir, Path.GetFileNameWithoutExtension(source) + ".pdf");
            if (!File.Exists(made)) throw new InvalidOperationException("LibreOffice made no PDF");
            File.Move(made, output);
            Directory.Delete(outDir, true);
            return output;
        }

        string ff = Ffmpeg ?? throw new InvalidOperationException("ffmpeg not found (winget install Gyan.FFmpeg)");
        List<string> args = ["-hide_banner", "-loglevel", "error", "-nostdin", "-i", source];
        args.AddRange(target switch
        {
            "jpg" => ["-frames:v", "1", "-q:v", "2", "-vf", "format=yuvj444p"],
            "png" => ["-frames:v", "1"],
            "webp" => ["-frames:v", "1", "-c:v", "libwebp", "-quality", "90"],
            "mp4" => ["-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p",
                      "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart"],
            "gif" => ["-vf", "fps=12,scale='min(480,iw)':-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse", "-loop", "0"],
            _ => throw new InvalidOperationException($"Can't make .{target}"),
        });
        args.Add(output);
        try
        {
            await Run(ff, args, ct);
        }
        catch
        {
            try { File.Delete(output); } catch (IOException) { }
            throw;
        }
        if (!File.Exists(output)) throw new InvalidOperationException("ffmpeg made no file");
        return output;
    }

    /// <summary>HEIC through Windows' own HEIF codec (WIC; needs the HEIF + HEVC extensions, both on this PC).</summary>
    private static void HeicToImage(string source, string output, string target)
    {
        using var input = File.OpenRead(source);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapEncoder encoder = target == "png" ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
        using var outStream = File.Create(output);
        encoder.Save(outStream);
    }

    private static async Task Run(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{Path.GetFileName(exe)} didn't start");
        var err = p.StandardError.ReadToEndAsync(ct);
        _ = p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
        {
            string e = (await err).Trim();
            throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(exe)}: {(e.Length > 160 ? e[^160..] : e)}");
        }
    }
}

/// <summary>Files dropped on the notch, kept in ~/.notch/shelf.json so they survive a restart.</summary>
public sealed class Shelf
{
    private static readonly string FilePath = Path.Combine(FocusSessionFile.Dir, "shelf.json");
    public List<string> Files { get; private set; } = [];

    public static Shelf Load()
    {
        var shelf = new Shelf();
        try { shelf.Files = (JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? []).Where(File.Exists).ToList(); }
        catch (Exception) { }
        return shelf;
    }

    public void Add(IEnumerable<string> paths)
    {
        foreach (var p in paths.Where(p => File.Exists(p) || Directory.Exists(p)))
        {
            Files.RemoveAll(f => string.Equals(f, p, StringComparison.OrdinalIgnoreCase));
            Files.Insert(0, p);
        }
        Save();
    }

    public void Remove(string path)
    {
        Files.RemoveAll(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
        Save();
    }

    public void Clear()
    {
        Files.Clear();
        Save();
    }

    private void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(Files)); }
        catch (IOException) { }
    }
}
