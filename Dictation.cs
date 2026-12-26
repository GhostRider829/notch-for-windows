using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace Notch;

/// <summary>
/// Push-to-talk: hold Ctrl+Alt+D, speak, release. Audio is recorded with NAudio (WinMM, 16 kHz mono), transcribed
/// locally by whisper.cpp (whisper-cli, base.en), and typed into the focused app with SendInput (Unicode).
/// </summary>
public sealed class Dictation : IDisposable
{
    public enum Phase { Idle, Listening, Transcribing }

    public const string HotkeyLabel = "Ctrl+Alt+D";
    private const ushort Vk = 0x44; // D
    private static readonly TimeSpan MinClip = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan MaxClip = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Named event any process in his session can set to toggle dictation (start, or stop + type). PenDictate.exe
    /// (the Surface pen button) sets it, so a pen click works like a latched Ctrl+Alt+D.
    /// </summary>
    public const string ToggleEventName = @"Local\Notch.DictationToggle";

    /// <summary>Release Ctrl+Alt+D sooner than this = a tap: keep listening until the next press (hands free).</summary>
    private static readonly TimeSpan TapLatch = TimeSpan.FromMilliseconds(400);

    private readonly PushToTalkHook _hook;
    private MicRecorder? _mic;
    private readonly string _wavPath = Path.Combine(Path.GetTempPath(), "notch-dictation.wav");
    private DateTime _started;
    private CancellationTokenSource? _maxTimer;
    private readonly object _gate = new();
    private bool _latched;
    private IntPtr _target; // Window that had focus when listening started; the text goes back there.
    private readonly EventWaitHandle? _toggle;
    private readonly ManualResetEvent _quit = new(false);

    /// <summary>Raised on the hook thread / thread pool. Marshal to the UI yourself.</summary>
    public event Action<Phase, string>? Changed;

    public Phase Current { get; private set; } = Phase.Idle;
    public string? HookError => _hook.Error;

    public Dictation()
    {
        _hook = new PushToTalkHook(Vk);
        _hook.Down += OnKeyDown;
        _hook.Up += OnKeyUp;
        _hook.Start();
        try
        {
            _toggle = new EventWaitHandle(false, EventResetMode.AutoReset, ToggleEventName);
            new Thread(ToggleLoop) { IsBackground = true, Name = "Notch dictation toggle" }.Start();
        }
        catch (Exception ex) { Log($"toggle event failed: {ex.Message}"); }
        Log(_hook.Error ?? $"ready: hold or tap {HotkeyLabel}, pen toggle {(_toggle != null ? "on" : "OFF")}");
    }

    private void ToggleLoop()
    {
        var handles = new WaitHandle[] { _toggle!, _quit };
        while (WaitHandle.WaitAny(handles) == 0)
        {
            Log("pen toggle");
            Toggle();
        }
    }

    /// <summary>Idle = start listening (latched). Listening = stop and type. Transcribing = ignored.</summary>
    public void Toggle()
    {
        lock (_gate)
        {
            if (Current == Phase.Idle)
            {
                Start();
                if (Current == Phase.Listening) Latch();
            }
            else if (Current == Phase.Listening) _ = StopAsync();
        }
    }

    private void OnKeyDown()
    {
        lock (_gate)
        {
            if (Current == Phase.Listening && _latched) _ = StopAsync(); // Second press ends a latched clip.
            else Start();
        }
    }

    private void OnKeyUp()
    {
        lock (_gate)
        {
            if (Current != Phase.Listening || _latched) return;
            if (DateTime.UtcNow - _started < TapLatch) Latch(); // Quick tap: stay on, hands free.
            else _ = StopAsync();
        }
    }

    private void Latch()
    {
        _latched = true;
        Set(Phase.Listening, "Listening… tap again to stop");
    }

    /// <summary>Self-test: record from the default mic exactly like a dictation does, then report what came in.</summary>
    public static async Task<string> TestRecordAsync(string wavPath, TimeSpan length, bool wasapi) => await Task.Run(async () =>
    {
        var sw = Stopwatch.StartNew();
        var mic = new MicRecorder(wavPath, wasapi);
        mic.Start();
        long startMs = sw.ElapsedMilliseconds;
        await Task.Delay(length);
        sw.Restart();
        await mic.StopAsync();
        long stopMs = sw.ElapsedMilliseconds;
        using var r = new WaveFileReader(wavPath);
        return $"{(wasapi ? "WASAPI" : "WinMM")}: started in {startMs} ms, stop took {stopMs} ms, recorded {r.TotalTime.TotalSeconds:0.00}s " +
               $"({r.WaveFormat.SampleRate} Hz, {r.WaveFormat.Channels} ch, {r.WaveFormat.Encoding}), peak level {mic.Peak * 100:0.0}%, reopens {mic.Reopens}" + (mic.Error != null ? $", error: {mic.Error}" : "");
    });

    private void Set(Phase p, string text)
    {
        Current = p;
        Changed?.Invoke(p, text);
    }

    private void Start()
    {
        if (Current != Phase.Idle) return;
        if (!Whisper.IsInstalled(out var missing))
        {
            Set(Phase.Idle, $"Dictation needs {missing}");
            return;
        }
        try
        {
            // WinMM at 16 kHz mono: exactly what whisper wants, and it opened/stopped faster than WASAPI here (33 / 7-32 ms).
            _mic = new MicRecorder(_wavPath, wasapi: false);
            _mic.Start();
            _started = DateTime.UtcNow;
            _latched = false;
            _target = Focus.Foreground();
            _maxTimer = new CancellationTokenSource();
            _ = Task.Delay(MaxClip, _maxTimer.Token).ContinueWith(t => { if (!t.IsCanceled) _ = StopAsync(); });
            Set(Phase.Listening, "Listening…");
        }
        catch (Exception ex)
        {
            _mic?.Dispose();
            _mic = null;
            Set(Phase.Idle, $"Mic error: {ex.Message}");
        }
    }

    private async Task StopAsync()
    {
        var mic = _mic;
        if (Current != Phase.Listening || mic == null) return;
        _mic = null;
        _latched = false;
        _maxTimer?.Cancel();
        var length = DateTime.UtcNow - _started;
        var target = _target;
        var released = Stopwatch.StartNew();
        Set(Phase.Transcribing, "Transcribing…");
        await mic.StopAsync();

        if (mic.Bytes == 0 && length >= MinClip)
        {
            Log($"mic gave no audio ({mic.Error ?? "no error"})");
            Set(Phase.Idle, "Mic gave no audio. Try again.");
            return;
        }
        if (length < MinClip)
        {
            Set(Phase.Idle, "");
            return;
        }

        try
        {
            var result = await Whisper.TranscribeAsync(_wavPath);
            if (result.Text.Length == 0)
            {
                Set(Phase.Idle, "Didn't catch that");
                return;
            }
            await KeyTyper.WaitForModifiersUpAsync(TimeSpan.FromSeconds(3));
            // He may have switched windows while talking (reading, scrolling elsewhere): put the text where he started.
            string refocus = Focus.Restore(target);
            int sent = KeyTyper.Type(result.Text);
            Log($"clip {length.TotalSeconds:0.0}s, mic reopens {mic.Reopens}, whisper {result.Elapsed.TotalMilliseconds:0} ms, release-to-typed {released.ElapsedMilliseconds} ms, " +
                $"focus {refocus}, typed {sent / 2}/{result.Text.Length} chars: {result.Text}");
            Set(Phase.Idle, sent > 0 ? "" : "Couldn't type into that window");
        }
        catch (Exception ex)
        {
            Log($"error: {ex.Message}");
            Set(Phase.Idle, $"Dictation failed: {ex.Message}");
        }
    }

    private void Cleanup()
    {
        _mic?.Dispose();
        _mic = null;
    }

    private static void Log(string line)
    {
        try { File.AppendAllText(Path.Combine(FocusSessionFile.Dir, "dictation.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}\n"); }
        catch (IOException) { }
    }

    public void Dispose()
    {
        _quit.Set();
        _hook.Dispose();
        _toggle?.Dispose();
        Cleanup();
    }
}

/// <summary>Remember and restore the foreground window around a dictation.</summary>
public static class Focus
{
    public static IntPtr Foreground() => GetForegroundWindow();

    /// <summary>Returns "same", "restored", "failed" or "gone" (for the log).</summary>
    public static string Restore(IntPtr target)
    {
        if (target == IntPtr.Zero || !IsWindow(target)) return "gone";
        var fg = GetForegroundWindow();
        if (fg == target) return "same";
        // A background process can't normally take the foreground; joining the current foreground thread's input
        // queue for the call is the standard way around that.
        uint me = GetCurrentThreadId(), theirs = GetWindowThreadProcessId(fg, out _);
        bool attached = theirs != 0 && theirs != me && AttachThreadInput(me, theirs, true);
        try
        {
            if (IsIconic(target)) ShowWindow(target, 9); // SW_RESTORE
            SetForegroundWindow(target);
        }
        finally { if (attached) AttachThreadInput(me, theirs, false); }
        for (int i = 0; i < 10 && GetForegroundWindow() != target; i++) Thread.Sleep(20);
        return GetForegroundWindow() == target ? "restored" : "failed";
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}

/// <summary>
/// Mic to WAV, recording on NAudio's capture thread (never the UI thread). WinMM gives 16 kHz mono PCM directly;
/// WASAPI records the device mix format and whisper-cli resamples it.
/// This laptop's Qualcomm mic array delivers nothing on the first open after it has idled for a minute or two, while
/// an immediate reopen works. So a watchdog reopens the device (same WAV file) if no audio arrives within 500 ms.
/// </summary>
public sealed class MicRecorder : IDisposable
{
    private const int MaxReopens = 3;
    private static readonly TimeSpan Watchdog = TimeSpan.FromMilliseconds(500);

    private readonly bool _wasapi;
    private readonly WaveFileWriter _writer;
    private readonly WaveFormat _format;
    private readonly bool _float;
    private readonly object _gate = new();
    private IWaveIn _in;
    private TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed, _stopping, _disposed;

    /// <summary>Why capture stopped on its own (NAudio reports device errors only here).</summary>
    public string? Error { get; private set; }

    /// <summary>Loudest sample seen, 0..1.</summary>
    public float Peak { get; private set; }

    /// <summary>Bytes of audio written so far (0 = the device never delivered anything).</summary>
    public long Bytes { get; private set; }

    /// <summary>How many times the watchdog had to reopen a silent device.</summary>
    public int Reopens { get; private set; }

    public MicRecorder(string wavPath, bool wasapi)
    {
        _wasapi = wasapi;
        _in = Create();
        _format = _in.WaveFormat;
        _float = _format.Encoding == WaveFormatEncoding.IeeeFloat
            || (_format is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        _writer = new WaveFileWriter(wavPath, _format);
        Attach(_in);
    }

    private IWaveIn Create() => _wasapi
        ? new NAudio.CoreAudioApi.WasapiCapture { ShareMode = NAudio.CoreAudioApi.AudioClientShareMode.Shared }
        : new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };

    private void Attach(IWaveIn source)
    {
        var stopped = _stopped;
        source.DataAvailable += (_, e) =>
        {
            lock (_gate)
            {
                if (_closed || !ReferenceEquals(source, _in)) return; // A replaced device's late buffers are dropped.
                _writer.Write(e.Buffer, 0, e.BytesRecorded);
                Bytes += e.BytesRecorded;
            }
            float peak = Peak;
            if (_float)
                for (int i = 0; i + 3 < e.BytesRecorded; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(e.Buffer, i)));
            else if (_format.BitsPerSample == 16)
                for (int i = 0; i + 1 < e.BytesRecorded; i += 2) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f));
            Peak = peak;
        };
        source.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) Error = e.Exception.Message;
            stopped.TrySetResult();
        };
    }

    public void Start()
    {
        _in.StartRecording();
        _ = WatchAsync();
    }

    private async Task WatchAsync()
    {
        for (int i = 0; i < MaxReopens; i++)
        {
            await Task.Delay(Watchdog);
            IWaveIn old;
            lock (_gate)
            {
                if (_stopping || _closed || Bytes > 0) return;
                old = _in;
                _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _in = Create();
                Attach(_in);
                Reopens++;
            }
            ReleaseInBackground(old);
            try { _in.StartRecording(); }
            catch (Exception ex) { Error = ex.Message; return; }
        }
    }

    /// <summary>A silent or stuck device can block StopRecording for a long time; never wait on it.</summary>
    private static void ReleaseInBackground(IWaveIn source) => _ = Task.Run(() =>
    {
        try { source.StopRecording(); } catch (Exception) { }
        try { source.Dispose(); } catch (Exception) { }
    });

    /// <summary>
    /// Stops, waits for the last buffer and closes the WAV. A cold mic driver was seen blocking StopRecording for over
    /// a minute once, so the wait is capped at 1.5 s and a stuck device is released in the background.
    /// </summary>
    public async Task StopAsync()
    {
        IWaveIn source;
        Task stopped;
        lock (_gate)
        {
            _stopping = true;
            source = _in;
            stopped = _stopped.Task;
        }
        var stop = Task.Run(() => { try { source.StopRecording(); } catch (Exception) { } });
        await Task.WhenAny(Task.WhenAll(stop, stopped), Task.Delay(1500));
        CloseWriter();
        if (stop.IsCompleted) Dispose();
        else _ = stop.ContinueWith(_ => Dispose());
    }

    private void CloseWriter()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            try { _writer.Dispose(); } catch (Exception) { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseWriter();
        try { _in.Dispose(); } catch (Exception) { }
    }
}

/// <summary>whisper.cpp CLI, tuned for short dictation clips.</summary>
public static class Whisper
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "whisper.cpp");
    public static readonly string Cli = Path.Combine(Root, "Release", "whisper-cli.exe");
    public static readonly string Model = Path.Combine(Root, "ggml-base.en.bin");

    public sealed record Result(string Text, TimeSpan Elapsed, int AudioCtx, double Seconds);

    public static bool IsInstalled(out string missing)
    {
        missing = !File.Exists(Cli) ? "whisper-cli.exe" : !File.Exists(Model) ? "ggml-base.en.bin" : "";
        return missing.Length == 0;
    }

    /// <summary>
    /// Greedy decoding plus an encoder context sized to the clip (whisper pads everything to 30 s otherwise):
    /// a 9 s clip goes from ~4 s to ~2 s on a laptop with the same text.
    /// </summary>
    public static async Task<Result> TranscribeAsync(string wav, CancellationToken ct = default)
    {
        double seconds = WavSeconds(wav);
        // 50 encoder frames per second of audio, plus headroom; 0 = full 30 s window for long clips.
        // Floor 768 (~15 s): a 256 ctx on a 2.6 s clip looped "you can go ahead and send it" 20x.
        int ctx = seconds >= 28 ? 0 : Math.Clamp((int)Math.Ceiling(seconds * 50) + 256, 768, 1500);
        int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        var psi = new ProcessStartInfo(Cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-m", Model, "-f", wav, "-nt", "-np", "-t", threads.ToString(), "-bs", "1", "-bo", "1", "-nf", "-mc", "0", "-ac", ctx.ToString() })
            psi.ArgumentList.Add(a);

        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("whisper-cli didn't start");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        sw.Stop();
        if (p.ExitCode != 0)
        {
            var err = (await stderr).Trim();
            throw new InvalidOperationException($"whisper-cli exit {p.ExitCode}: {err[Math.Max(0, err.Length - 200)..]}");
        }
        return new Result(Clean(await stdout, seconds), sw.Elapsed, ctx, seconds);
    }

    /// <summary>
    /// Drop whisper's non-speech tags ([BLANK_AUDIO], (music)), join the lines, then guard against
    /// hallucination loops: drop a sentence that repeats one already typed, and cap the word count
    /// to what a person can say in the clip (~5 words/s, min 12).
    /// </summary>
    public static string Clean(string raw, double seconds = 0)
    {
        string s = Regex.Replace(raw, @"\[[^\]]*\]|\([^)]*\)", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();

        var seen = new HashSet<string>();
        var kept = new List<string>();
        foreach (var sentence in Regex.Split(s, @"(?<=[.!?])\s+"))
        {
            string key = Regex.Replace(sentence.ToLowerInvariant(), @"[^a-z0-9 ]", "").Trim();
            if (key.Length == 0 || seen.Add(key)) kept.Add(sentence);
        }
        s = string.Join(" ", kept);

        if (seconds > 0)
        {
            int maxWords = Math.Max(12, (int)Math.Ceiling(seconds * 5));
            var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > maxWords) s = string.Join(" ", words[..maxWords]);
        }
        return s;
    }

    private static double WavSeconds(string wav)
    {
        try
        {
            using var r = new WaveFileReader(wav);
            return r.TotalTime.TotalSeconds;
        }
        catch (Exception)
        {
            return 30;
        }
    }
}

/// <summary>Types text into whatever window has keyboard focus, as Unicode key events (no clipboard involved).</summary>
public static class KeyTyper
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi; // Largest member: sets the union size the OS expects.
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    /// <summary>The key events SendInput gets for this text: a down + up per UTF-16 unit. Exposed for the self-test.</summary>
    public static List<KEYBDINPUT> Payload(string text)
    {
        var list = new List<KEYBDINPUT>(text.Length * 2);
        foreach (char c in text)
        {
            if (c == '\r') continue;
            list.Add(new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE, dwExtraInfo = PushToTalkHook.OwnTag });
            list.Add(new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, dwExtraInfo = PushToTalkHook.OwnTag });
        }
        return list;
    }

    /// <summary>Returns the number of events Windows accepted (0 = blocked, e.g. an elevated window).</summary>
    public static int Type(string text)
    {
        var events = Payload(text);
        if (events.Count == 0) return 0;
        var inputs = events.Select(k => new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = k } }).ToArray();
        int sent = 0;
        // Chunks keep a slow target from dropping keys out of one giant batch.
        for (int i = 0; i < inputs.Length; i += 64)
        {
            var chunk = inputs.Skip(i).Take(64).ToArray();
            sent += (int)SendInput((uint)chunk.Length, chunk, Marshal.SizeOf<INPUT>());
        }
        return sent;
    }

    public static int InputSize => Marshal.SizeOf<INPUT>();

    /// <summary>Tap VK 0xE8 (unassigned): breaks an Alt-tap so the focused app's menu bar doesn't activate.</summary>
    public static void Mask()
    {
        var inputs = new[] { 0u, KEYEVENTF_KEYUP }.Select(f => new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = 0xE8, dwFlags = f, dwExtraInfo = PushToTalkHook.OwnTag } },
        }).ToArray();
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    /// <summary>Typing while Ctrl/Alt are still held would turn letters into shortcuts.</summary>
    public static async Task WaitForModifiersUpAsync(TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until && new[] { 0x11, 0x12, 0x10, 0x5B, 0x5C }.Any(vk => (GetAsyncKeyState(vk) & 0x8000) != 0))
            await Task.Delay(25);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint n, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vk);
}

/// <summary>
/// Low-level keyboard hook on its own thread (so a busy UI thread can never lag his keyboard). Ctrl+Alt+key down =
/// Down, key up (or Ctrl/Alt let go) = Up. The key itself is swallowed, auto-repeat included, so the focused app
/// never sees Ctrl+Alt+D.
/// </summary>
public sealed class PushToTalkHook : IDisposable
{
    /// <summary>dwExtraInfo on events we inject ourselves, so the hook ignores them.</summary>
    public static readonly IntPtr OwnTag = new(0x4E4F5443); // "NOTC"

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, WM_QUIT = 0x12;
    private const uint LLKHF_INJECTED = 0x10;

    private readonly ushort _vk;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private HookProc? _proc; // Held so the GC can't collect the delegate the OS calls.
    private bool _active;

    public event Action? Down;
    public event Action? Up;
    public string? Error { get; private set; }

    public PushToTalkHook(ushort vk) => _vk = vk;

    public void Start()
    {
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _proc = Proc;
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero) Error = $"keyboard hook failed ({Marshal.GetLastWin32Error()})";
            ready.Set();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        })
        { IsBackground = true, Name = "Notch push-to-talk hook" };
        _thread.Start();
        ready.Wait(2000);
    }

    private static bool Held(int vk) => (KeyTyper.GetAsyncKeyState(vk) & 0x8000) != 0;

    private IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN, up = msg is WM_KEYUP or WM_SYSKEYUP;
            bool injected = (k.flags & LLKHF_INJECTED) != 0;
            if (!injected || k.dwExtraInfo != OwnTag)
            {
                if (k.vkCode == _vk)
                {
                    if (down && (_active || (Held(0x11) && Held(0x12) && !Held(0x10) && !injected)))
                    {
                        if (!_active)
                        {
                            _active = true;
                            Post(() => Down?.Invoke());
                        }
                        return 1; // Swallow the press and its auto-repeat.
                    }
                    if (up && _active)
                    {
                        Release();
                        return 1;
                    }
                }
                else if (up && _active && k.vkCode is 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x11 or 0x12)
                {
                    Release(); // Let go of Ctrl or Alt first: stop too, and let the modifier through.
                }
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void Release()
    {
        _active = false;
        Post(() =>
        {
            // An unassigned key between Alt down and Alt up stops apps from opening their menu bar on the Alt release.
            KeyTyper.Mask();
            Up?.Invoke();
        });
    }

    // Down and Up run one at a time, in the order they happened (the thread pool could run a quick tap's Up first).
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _events = new();
    private Thread? _worker;

    private void Post(Action a)
    {
        if (_worker == null)
        {
            _worker = new Thread(() =>
            {
                foreach (var e in _events.GetConsumingEnumerable())
                    try { e(); } catch (Exception) { }
            })
            { IsBackground = true, Name = "Notch push-to-talk events" };
            _worker.Start();
        }
        try { _events.Add(a); } catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _events.CompleteAdding();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, int msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
