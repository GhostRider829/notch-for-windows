using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Notch;

/// <summary>The lid-close action values we replaced, persisted in settings.json until they're put back.</summary>
public sealed class LidOverride
{
    public Guid Scheme { get; set; }
    public uint Ac { get; set; }
    public uint Dc { get; set; }
    public DateTime Since { get; set; }
}

/// <summary>Read/write the lid-close action. Real = PowrProf (same calls powercfg makes), Fake = in memory for tests.</summary>
public interface ILidPower
{
    Guid ActiveScheme();
    (uint Ac, uint Dc) Read(Guid scheme);
    void Write(Guid scheme, uint ac, uint dc);
    /// <summary>Re-applies the active scheme so a write to it takes effect now.</summary>
    void Apply(Guid scheme);
    (bool OnBattery, int Percent) Battery();
}

/// <summary>
/// While keep-awake is on and a Claude session is working, set the power scheme's lid-close action to
/// "Do nothing" (AC and DC), so closing the lid doesn't sleep the laptop mid-job. The original values are
/// written to settings.json BEFORE anything changes, and restored when work stops, Awake goes off, the app
/// exits or crashes, or (after a hard kill) on the next start. On battery under 20% it never overrides.
/// </summary>
public sealed class LidGuard
{
    public const uint DoNothing = 0;
    public const int MinBatteryPercent = 20;
    public static readonly Guid SubButtons = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    public static readonly Guid LidAction = new("5ca83367-6e45-459f-a27b-476b1d01c936");

    /// <summary>The live guard, so crash / exit handlers can put the lid back.</summary>
    public static LidGuard? Current { get; set; }

    private readonly ILidPower _power;
    private readonly NotchSettings _settings;
    private readonly object _lock = new();

    public LidGuard(ILidPower power, NotchSettings settings)
    {
        _power = power;
        _settings = settings;
    }

    /// <summary>True while the lid action is ours ("Do nothing").</summary>
    public bool Active => _settings.LidOverride != null;
    public bool BatteryBlocked { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Startup: a recorded override means the last run never restored it (crash, hard kill, power loss).</summary>
    public bool RecoverStale()
    {
        if (_settings.LidOverride == null) return false;
        Restore();
        return true;
    }

    /// <summary>wanted = keep-awake on AND lid option on AND a session is working.</summary>
    public void Update(bool wanted)
    {
        lock (_lock)
        {
            var (onBattery, percent) = SafeBattery();
            BatteryBlocked = wanted && onBattery && percent >= 0 && percent < MinBatteryPercent;
            if (wanted && !BatteryBlocked) Apply();
            else Restore();
        }
    }

    private void Apply()
    {
        if (Active) return;
        try
        {
            var scheme = _power.ActiveScheme();
            var (ac, dc) = _power.Read(scheme);
            _settings.LidOverride = new LidOverride { Scheme = scheme, Ac = ac, Dc = dc, Since = DateTime.Now };
            // Record first: if we can't remember the originals, we don't touch them.
            if (!_settings.Save())
            {
                _settings.LidOverride = null;
                Error = $"Couldn't save settings.json, lid left alone: {_settings.LastSaveError}";
                return;
            }
            _power.Write(scheme, DoNothing, DoNothing);
            _power.Apply(scheme);
            Error = null;
        }
        catch (Exception ex)
        {
            string error = $"Lid override failed: {ex.Message}";
            var o = _settings.LidOverride;
            Restore(); // Put back whatever half-applied.
            // Restore can fail for the same reason the write did; if nothing actually changed, drop the record.
            if (o != null && Active)
            {
                try
                {
                    if (_power.Read(o.Scheme) == (o.Ac, o.Dc))
                    {
                        _settings.LidOverride = null;
                        _settings.Save();
                    }
                }
                catch (Exception) { }
            }
            Error = error;
        }
    }

    /// <summary>Put the recorded values back. Safe to call any time, from any thread, any number of times.</summary>
    public void Restore()
    {
        lock (_lock)
        {
            var o = _settings.LidOverride;
            if (o == null) return;
            try
            {
                var (ac, dc) = _power.Read(o.Scheme);
                // Only undo what's still ours: if he changed the lid action himself meanwhile, keep his choice.
                _power.Write(o.Scheme, ac == DoNothing ? o.Ac : ac, dc == DoNothing ? o.Dc : dc);
                if (_power.ActiveScheme() == o.Scheme) _power.Apply(o.Scheme);
                _settings.LidOverride = null;
                _settings.Save();
                if (Error?.StartsWith("Lid restore") == true) Error = null;
            }
            catch (Exception ex)
            {
                // Keep the record so the next start (or the next Update) tries again.
                Error = $"Lid restore failed: {ex.Message}";
            }
        }
    }

    private (bool, int) SafeBattery()
    {
        try { return _power.Battery(); }
        catch (Exception) { return (false, -1); }
    }

    /// <summary>Static entry for crash / exit handlers.</summary>
    public static void RestoreCurrent()
    {
        try { Current?.Restore(); } catch (Exception) { }
    }
}

/// <summary>PowrProf: no admin needed to change a setting index on the current user's active scheme.</summary>
public sealed class RealLidPower : ILidPower
{
    public Guid ActiveScheme()
    {
        Check(PowerGetActiveScheme(IntPtr.Zero, out var ptr), "PowerGetActiveScheme");
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { LocalFree(ptr); }
    }

    public (uint Ac, uint Dc) Read(Guid scheme)
    {
        Guid sub = LidGuard.SubButtons, set = LidGuard.LidAction;
        Check(PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out uint ac), "PowerReadACValueIndex");
        Check(PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out uint dc), "PowerReadDCValueIndex");
        return (ac, dc);
    }

    public void Write(Guid scheme, uint ac, uint dc)
    {
        Guid sub = LidGuard.SubButtons, set = LidGuard.LidAction;
        Check(PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, ac), "PowerWriteACValueIndex");
        Check(PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, dc), "PowerWriteDCValueIndex");
    }

    public void Apply(Guid scheme) => Check(PowerSetActiveScheme(IntPtr.Zero, ref scheme), "PowerSetActiveScheme");

    public (bool OnBattery, int Percent) Battery()
    {
        if (!GetSystemPowerStatus(out var s)) return (false, -1);
        return (s.ACLineStatus == 0, s.BatteryLifePercent == 255 ? -1 : s.BatteryLifePercent);
    }

    private static void Check(uint err, string call)
    {
        if (err != 0) throw new Win32Exception((int)err, $"{call}: {new Win32Exception((int)err).Message} (0x{err:X})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
}

/// <summary>In-memory power settings for --test-lid dry runs. Never touches the real scheme.</summary>
public sealed class FakeLidPower : ILidPower
{
    public Guid Scheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public uint Ac = 1, Dc = 1;
    public bool OnBattery;
    public int Percent = 80;
    public int Writes, Applies;
    public bool FailWrites;

    public Guid ActiveScheme() => Scheme;
    public (uint Ac, uint Dc) Read(Guid scheme) => (Ac, Dc);
    public void Write(Guid scheme, uint ac, uint dc)
    {
        if (FailWrites) throw new Win32Exception(5, "PowerWriteACValueIndex: Access is denied. (0x5)");
        Writes++;
        Ac = ac;
        Dc = dc;
    }
    public void Apply(Guid scheme) => Applies++;
    public (bool OnBattery, int Percent) Battery() => (OnBattery, Percent);
}
