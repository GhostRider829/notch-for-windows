using System.Diagnostics;
using System.IO;

namespace Notch;

/// <summary>
/// Brings the notch back after a native crash. Some crashes (access violations inside Windows' media API)
/// cannot be caught in-process, so a second hidden Notch.exe waits on the first one's exit code.
/// Quit, updates and Stop-Process do not trigger it: only crash codes do.
/// </summary>
internal static class CrashWatch
{
    private static readonly string LogPath = Path.Combine(FocusSessionFile.Dir, "crash-restarts.log");

    private static readonly HashSet<uint> CrashCodes =
    [
        0xC0000005, // access violation
        0xC0000374, // heap corruption
        0xC0000409, // fail fast
        0xC00000FD, // stack overflow
        0xE0434352, // unhandled .NET exception
        0x80131506, // runtime execution engine error
    ];

    public static void Start()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--watch {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.Dispose();
        }
        catch (Exception ex) { Log("watcher did not start: " + ex.Message); }
    }

    public static async Task RunAsync(int pid)
    {
        try
        {
            using var target = Process.GetProcessById(pid);
            _ = target.SafeHandle; // Hold the handle now, or the exit code is gone later.
            var started = target.StartTime;
            await target.WaitForExitAsync();
            uint code = unchecked((uint)target.ExitCode);
            if (!CrashCodes.Contains(code)) return;

            // A notch that dies within a minute would just loop.
            if (DateTime.Now - started < TimeSpan.FromMinutes(1))
            {
                Log($"crash 0x{code:X8} within a minute of starting, not restarted");
                return;
            }
            await Task.Delay(1500);
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false })?.Dispose();
            Log($"crash 0x{code:X8}, restarted");
        }
        catch (Exception ex) { Log("watcher failed: " + ex.Message); }
    }

    private static void Log(string line)
    {
        try { File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}"); }
        catch (Exception) { /* Logging must never take the watcher down. */ }
    }
}
