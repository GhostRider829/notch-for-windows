using System.Windows.Threading;

namespace Notch;

/// <summary>
/// 25/5 focus timer with a 15 min break after every 4th round. Phases don't auto-start:
/// when one ends it fires PhaseEnded and waits for Start.
/// </summary>
public sealed class Pomodoro
{
    public static readonly TimeSpan FocusLength = TimeSpan.FromMinutes(25);
    public static readonly TimeSpan ShortBreakLength = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LongBreakLength = TimeSpan.FromMinutes(15);
    public const int RoundsPerSet = 4;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private DateTime _endsAt;

    public bool IsBreak { get; private set; }
    public int Round { get; private set; } = 1;
    public bool IsRunning { get; private set; }
    public TimeSpan Remaining { get; private set; } = FocusLength;

    public bool IsLongBreak => IsBreak && Round == RoundsPerSet;
    public TimeSpan PhaseLength => !IsBreak ? FocusLength : IsLongBreak ? LongBreakLength : ShortBreakLength;
    public bool IsMidPhase => IsRunning || Remaining < PhaseLength;

    /// <summary>Any state change: tick, start, pause, reset, phase switch.</summary>
    public event Action? Changed;

    /// <summary>A phase ran out on its own (not skipped). Argument is the phase that just ended.</summary>
    public event Action<bool>? PhaseEnded;

    public Pomodoro()
    {
        _timer.Tick += (_, _) => Tick();
    }

    public void StartOrPause()
    {
        if (IsRunning)
        {
            Remaining = _endsAt - DateTime.UtcNow;
            _timer.Stop();
            IsRunning = false;
        }
        else
        {
            _endsAt = DateTime.UtcNow + Remaining;
            _timer.Start();
            IsRunning = true;
        }
        Changed?.Invoke();
    }

    public void Skip() => Advance(endedNaturally: false);

    public void Reset()
    {
        _timer.Stop();
        IsRunning = false;
        IsBreak = false;
        Round = 1;
        Remaining = FocusLength;
        Changed?.Invoke();
    }

    private void Tick()
    {
        Remaining = _endsAt - DateTime.UtcNow;
        if (Remaining <= TimeSpan.Zero)
        {
            Advance(endedNaturally: true);
            return;
        }
        Changed?.Invoke();
    }

    private void Advance(bool endedNaturally)
    {
        bool wasBreak = IsBreak;
        _timer.Stop();
        IsRunning = false;

        if (wasBreak)
        {
            Round = Round == RoundsPerSet ? 1 : Round + 1;
            IsBreak = false;
        }
        else
        {
            IsBreak = true;
        }
        Remaining = PhaseLength;

        if (endedNaturally) PhaseEnded?.Invoke(wasBreak);
        Changed?.Invoke();
    }
}
