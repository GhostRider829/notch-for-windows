using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Notch;

/// <summary>
/// Two read-only feeds: Claude plan usage in the Claude tab (~/.notch/usage.json, written by the
/// Claude Code plugin) and the next calendar event in the Now tab (Google's secret iCal URL in NOTCH_ICS_URL).
/// </summary>
public partial class MainWindow
{
    private static readonly Brush Dim = Frozen("#8E8E93"), Bright = Frozen("#D7DBE2"), Orange = Frozen("#FF9F43"),
                                  Green = Frozen("#4CD964"), Red = Frozen("#FF453A");

    private readonly ClaudeUsageFile _usageFile = new();
    private readonly DispatcherTimer _usageDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _calendarPoll = new() { Interval = TimeSpan.FromMinutes(10) };
    // Once a minute: advance "Next" past events that started, drop usage windows that reset, notice NOTCH_ICS_URL being set.
    private readonly DispatcherTimer _feedTick = new() { Interval = TimeSpan.FromMinutes(1) };

    private List<CalEvent>? _calEvents;
    private string? _calError;
    private string? _calUrlSeen;
    private bool _calFetching;

    private void InitFeeds()
    {
        _usageDebounce.Tick += (_, _) => { _usageDebounce.Stop(); LoadUsage(); };
        _usageFile.Changed += () => Dispatcher.BeginInvoke(() => { _usageDebounce.Stop(); _usageDebounce.Start(); });
        _calendarPoll.Tick += async (_, _) => await RefreshCalendarAsync();
        _feedTick.Tick += async (_, _) =>
        {
            LoadUsage();
            if (CalendarFeed.Url != _calUrlSeen) await RefreshCalendarAsync(); // Set, changed or cleared: act now.
            else ShowNextEvent(CalendarFeed.NowLocal());
        };
        if (SelfTest.Active) return; // Renders drive the feeds by hand; no timers, no network.

        Loaded += async (_, _) =>
        {
            LoadUsage();
            _feedTick.Start();
            _calendarPoll.Start();
            await RefreshCalendarAsync();
        };
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
                Dispatcher.BeginInvoke(async () => { LoadUsage(); await RefreshCalendarAsync(); });
        };
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume)
                Dispatcher.BeginInvoke(async () => { LoadUsage(); await RefreshCalendarAsync(); });
        };
        Closed += (_, _) => _usageFile.Dispose();
    }

    // ---------- Claude plan usage ----------

    private void LoadUsage() => ShowUsage(_usageFile.Load(DateTimeOffset.Now), DateTimeOffset.Now);

    private void ShowUsage(UsageSnapshot? snap, DateTimeOffset now)
    {
        if (snap == null || snap.IsEmpty)
        {
            UsageRow.Visibility = Visibility.Collapsed;
            return;
        }
        UsageRow.Visibility = Visibility.Visible;
        SetWindow(snap.FiveHour, UsageFiveText, UsageFiveBar, now);
        SetWindow(snap.Week, UsageWeekText, UsageWeekBar, now);
        string asOf = snap.Updated == DateTimeOffset.MinValue ? "unknown time"
            : TimeZoneInfo.ConvertTime(snap.Updated, CalendarFeed.Zone).ToString("ddd h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        UsageRow.ToolTip = $"Claude plan usage as of Claude Code's last reply ({asOf}). Chats on claude.ai since then show up after the next reply.";
    }

    private static void SetWindow(UsageWindow? w, System.Windows.Controls.TextBlock text, System.Windows.Controls.Border bar, DateTimeOffset now)
    {
        var scale = (ScaleTransform)bar.RenderTransform;
        if (w == null)
        {
            // No reading, or the window reset since the last one.
            text.Text = "reset";
            text.Foreground = Dim;
            scale.ScaleX = 0;
            return;
        }
        text.Text = ClaudeUsageFile.Describe(w, now);
        text.Foreground = Bright;
        scale.ScaleX = Math.Clamp(w.Percent / 100.0, 0, 1);
        bar.Background = w.Percent >= 90 ? Red : w.Percent >= 70 ? Orange : Green;
    }

    // ---------- Calendar ----------

    private async Task RefreshCalendarAsync()
    {
        if (_calFetching) return;
        string? url = CalendarFeed.Url;
        _calUrlSeen = url;
        if (url == null)
        {
            _calEvents = null;
            _calError = null;
            ShowNextEvent(CalendarFeed.NowLocal());
            return;
        }
        _calFetching = true;
        try
        {
            string ics = await CalendarFeed.FetchAsync(url);
            var now = CalendarFeed.NowLocal();
            // Parse off the UI thread: a big feed with years of recurring events takes a moment.
            _calEvents = await Task.Run(() => CalendarFeed.Occurrences(ics, now, now.Date.AddDays(2)));
            _calError = null;
        }
        catch (CalendarException ex) { _calError = ex.Message; }
        catch (Exception ex) { _calError = "calendar feed unreadable (" + ex.GetType().Name + ")"; }
        finally { _calFetching = false; }
        ShowNextEvent(CalendarFeed.NowLocal());
    }

    private void ShowNextEvent(DateTime localNow)
    {
        NextEventRow.Visibility = Visibility.Visible;
        NextEventText.Inlines.Clear();
        NextEventText.ToolTip = null;
        if (_calUrlSeen == null)
        {
            NextEventText.Inlines.Add(new Run("calendar: set NOTCH_ICS_URL") { Foreground = Dim });
            NextEventText.FontSize = 11;
            return;
        }
        NextEventText.FontSize = 12;
        var next = _calEvents == null ? null : CalendarFeed.Next(_calEvents, localNow);
        if (next != null)
        {
            NextEventText.Inlines.Add(new Run("Next · ") { Foreground = Orange, FontWeight = FontWeights.SemiBold });
            NextEventText.Inlines.Add(new Run(CalendarFeed.Label(next, localNow)) { Foreground = Bright });
            NextEventText.ToolTip = $"{next.Title}\n{next.Start:ddd MMM d, h:mm tt} - {next.End:h:mm tt}"
                                    + (_calError != null ? $"\n(last refresh failed: {_calError})" : "");
        }
        else if (_calError != null && _calEvents == null)
        {
            NextEventText.Inlines.Add(new Run("calendar: " + _calError) { Foreground = Dim });
            NextEventText.FontSize = 11;
        }
        else if (_calEvents == null)
        {
            NextEventText.Inlines.Add(new Run("calendar: loading…") { Foreground = Dim });
            NextEventText.FontSize = 11;
        }
        else
        {
            NextEventText.Inlines.Add(new Run("Nothing else on the calendar through tomorrow") { Foreground = Dim });
            NextEventText.FontSize = 11;
        }
    }

    /// <summary>QA: drive both feeds with fixture data, no network, no real files.</summary>
    internal void SetFeedsForTest(string? calUrl, List<CalEvent>? events, string? calError, DateTime localNow,
                                  UsageSnapshot? usage, DateTimeOffset usageNow)
    {
        _calUrlSeen = calUrl;
        _calEvents = events;
        _calError = calError;
        ShowNextEvent(localNow);
        ShowUsage(usage, usageNow);
    }

    /// <summary>--test-render states. Plain "now"/"claude" read the real env var and the real usage.json (no fetch).</summary>
    internal void ApplyFeedStateForTest(string state)
    {
        var mon = new DateTime(2026, 11, 9);
        var events = new List<CalEvent>
        {
            new("Biology Lecture", mon.AddHours(9), mon.AddHours(10).AddMinutes(15)),
            new("Research", mon.AddHours(13.5), mon.AddHours(15)),
            new("Study group with a very long title that has to trim before the edge", mon.AddHours(20), mon.AddHours(21)),
            new("Boxing", mon.AddDays(1).AddHours(7), mon.AddDays(1).AddHours(8)),
        };
        var nowOff = new DateTimeOffset(2026, 11, 9, 11, 0, 0, TimeSpan.FromHours(-5));
        var usage = new UsageSnapshot(nowOff.AddMinutes(-3),
            new UsageWindow("five_hour", 27, nowOff.AddHours(3).AddMinutes(10)),
            new UsageWindow("seven_day", 4, nowOff.AddDays(4).AddHours(-2)));
        switch (state)
        {
            case "now":
                _calUrlSeen = CalendarFeed.Url;
                ShowNextEvent(CalendarFeed.NowLocal());
                break;
            case "claude":
                LoadUsage();
                break;
            case "now-cal":
                SetFeedsForTest("https://example.invalid/basic.ics", events, null, mon.AddHours(11), null, nowOff);
                break;
            case "now-cal-late":
                SetFeedsForTest("https://example.invalid/basic.ics", events, null, mon.AddHours(20.5), null, nowOff);
                break;
            case "now-cal-empty":
                SetFeedsForTest("https://example.invalid/basic.ics", [], null, mon.AddHours(11), null, nowOff);
                break;
            case "now-cal-error":
                SetFeedsForTest("https://example.invalid/basic.ics", null, "calendar unreachable (offline?)", mon.AddHours(11), null, nowOff);
                break;
            case "now-cal-unset":
                SetFeedsForTest(null, null, null, mon.AddHours(11), null, nowOff);
                break;
            case "claude-usage":
                SetFeedsForTest(null, null, null, mon.AddHours(11), usage, nowOff);
                break;
            case "claude-usage-hot":
                SetFeedsForTest(null, null, null, mon.AddHours(11), usage with
                {
                    FiveHour = new UsageWindow("five_hour", 92.4, nowOff.AddMinutes(40)),
                    Week = new UsageWindow("seven_day", 74, nowOff.AddDays(1).AddHours(-1)),
                }, nowOff);
                break;
            case "claude-usage-reset":
                SetFeedsForTest(null, null, null, mon.AddHours(11), usage with { FiveHour = null }, nowOff);
                break;
        }
    }

    /// <summary>The visible text of the Next line, for tests and UIA checks.</summary>
    internal string NextEventLine => string.Concat(NextEventText.Inlines.OfType<Run>().Select(r => r.Text));
    internal bool UsageVisible => UsageRow.Visibility == Visibility.Visible;
    internal string UsageLine => $"5h {UsageFiveText.Text} | week {UsageWeekText.Text}";
}
