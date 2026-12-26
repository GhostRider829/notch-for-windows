using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace Notch;

/// <summary>Global hotkeys (RegisterHotKey): the software macropad keys. Works from any app.</summary>
public sealed class Hotkeys : IDisposable
{
    public const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;

    // Ids double as the wParam of WM_HOTKEY, which is also how the QA run presses them without touching the keyboard.
    public const int Approve = 1, Reject = 2, Terminal = 3, Jump = 4, Option1 = 11; // Option1..Option4 = 11..14

    public static readonly IReadOnlyDictionary<int, (uint Vk, string Label)> Keys = new Dictionary<int, (uint, string)>
    {
        [Approve] = (0x59, "Ctrl+Alt+Y"),   // Y
        [Reject] = (0x4E, "Ctrl+Alt+N"),    // N
        [Terminal] = (0x54, "Ctrl+Alt+T"),  // T: hand it back to the editor / terminal dialog
        [Jump] = (0x47, "Ctrl+Alt+G"),      // G (go): focus the window running the session. Ctrl+Alt+J/K are taken on this PC.
        [Option1] = (0x31, "Ctrl+Alt+1"),
        [Option1 + 1] = (0x32, "Ctrl+Alt+2"),
        [Option1 + 2] = (0x33, "Ctrl+Alt+3"),
        [Option1 + 3] = (0x34, "Ctrl+Alt+4"),
    };

    private readonly IntPtr _hwnd;
    private readonly HashSet<int> _active = [];
    private readonly HwndSource _source;

    public event Action<int>? Pressed;

    /// <summary>Labels of combos another app already owns, so the UI can say so instead of silently failing.</summary>
    public HashSet<int> Failed { get; } = [];

    public Hotkeys(HwndSource source)
    {
        _source = source;
        _hwnd = source.Handle;
        _source.AddHook(WndProc);
    }

    /// <summary>Registers exactly this set; anything else is released so the combos only steal keys while needed.</summary>
    public void Set(IEnumerable<int> ids)
    {
        var want = ids.ToHashSet();
        foreach (var id in _active.Where(id => !want.Contains(id)).ToList())
        {
            UnregisterHotKey(_hwnd, id);
            _active.Remove(id);
        }
        foreach (var id in want.Where(id => !_active.Contains(id)))
        {
            if (RegisterHotKey(_hwnd, id, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, Keys[id].Vk))
            {
                _active.Add(id);
                Failed.Remove(id);
            }
            else Failed.Add(id);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && Keys.ContainsKey(wParam.ToInt32()))
        {
            handled = true;
            Pressed?.Invoke(wParam.ToInt32());
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (var id in _active) UnregisterHotKey(_hwnd, id);
        _active.Clear();
        _source.RemoveHook(WndProc);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}

/// <summary>
/// Best-effort "jump to session": the state hook records the process chain above Claude (Cursor, VS Code,
/// Windows Terminal...). Find the nearest ancestor that owns a visible window, prefer the one whose title
/// names the project folder, and bring it to the front.
/// </summary>
public static class WindowJumper
{
    public sealed record Target(IntPtr Hwnd, string Title, string Exe);

    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude.exe", "bash.exe", "sh.exe", "python.exe", "node.exe", "conhost.exe", "explorer.exe",
    };

    public static Target? Find(ClaudeSession session)
    {
        var windows = TopLevelWindows();
        string folder = System.IO.Path.GetFileName(session.Cwd.TrimEnd('\\', '/'));
        foreach (var p in session.Pids)
        {
            if (Skip.Contains(p.Exe)) continue;
            var mine = windows.Where(w => w.Pid == p.Pid).ToList();
            if (mine.Count == 0) continue;
            var best = mine.FirstOrDefault(w => folder.Length > 0 && w.Title.Contains(folder, StringComparison.OrdinalIgnoreCase)) ?? mine[0];
            return new Target(best.Hwnd, best.Title, p.Exe);
        }
        // Chain broken (e.g. Cursor's main process restarted): fall back to any editor window naming the folder.
        if (folder.Length > 0)
        {
            var any = windows.FirstOrDefault(w => w.Title.Contains(folder, StringComparison.OrdinalIgnoreCase)
                && (w.Exe is "Cursor.exe" or "Code.exe" or "WindowsTerminal.exe"));
            if (any != null) return new Target(any.Hwnd, any.Title, any.Exe);
        }
        return null;
    }

    public static bool Focus(Target t)
    {
        if (IsIconic(t.Hwnd)) ShowWindow(t.Hwnd, SW_RESTORE);
        if (SetForegroundWindow(t.Hwnd)) return true;
        // Foreground lock: borrow the current foreground thread's input state for a moment.
        uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint me = GetCurrentThreadId();
        AttachThreadInput(me, fg, true);
        try
        {
            BringWindowToTop(t.Hwnd);
            return SetForegroundWindow(t.Hwnd);
        }
        finally
        {
            AttachThreadInput(me, fg, false);
        }
    }

    private sealed record Win(IntPtr Hwnd, int Pid, string Title, string Exe);

    private static List<Win> TopLevelWindows()
    {
        var list = new List<Win>();
        var names = new Dictionary<int, string>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            GetWindowThreadProcessId(h, out uint pid);
            if (!names.TryGetValue((int)pid, out var exe))
            {
                try { using var p = Process.GetProcessById((int)pid); exe = p.ProcessName + ".exe"; }
                catch (Exception) { exe = ""; }
                names[(int)pid] = exe;
            }
            list.Add(new Win(h, (int)pid, sb.ToString(), exe));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private const int SW_RESTORE = 9;
    private const uint GW_OWNER = 4;
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
