using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Notch;

/// <summary>
/// Headless QA entry points: Notch.exe --test-&lt;name&gt; ... &lt;out.txt&gt;. No window, no single-instance lock,
/// never touches the keyboard or mouse. Results go to the out file.
/// </summary>
public static class SelfTest
{
    /// <summary>True in --test-* runs: the window built for renders must not install the keyboard hook.</summary>
    public static bool Active { get; private set; }

    public static async Task<int> RunAsync(string[] args)
    {
        Active = true;
        // The fixtures are written for US Eastern.
        CalendarFeed.Zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        // Tests never read or write the real ~/.notch/settings.json.
        NotchSettings.FilePath = Path.Combine(Path.GetTempPath(), $"notch-selftest-settings-{Environment.ProcessId}.json");
        string outPath = args[^1];
        var sb = new StringBuilder();
        int code = 0;
        try
        {
            switch (args[0])
            {
                case "--test-transcribe": // <wav> <out>
                    for (int i = 0; i < 3; i++)
                    {
                        var r = await Whisper.TranscribeAsync(args[1]);
                        sb.AppendLine($"run {i + 1}: clip {r.Seconds:0.00}s audio_ctx {r.AudioCtx} whisper {r.Elapsed.TotalMilliseconds:0} ms");
                        sb.AppendLine($"text: {r.Text}");
                    }
                    break;
                case "--test-convert": // <file> <fmt> <out>
                    sb.AppendLine($"targets offered: {string.Join(",", Converter.Targets(args[1]))}");
                    sb.AppendLine($"ffmpeg: {Converter.Ffmpeg}");
                    sb.AppendLine($"soffice: {Converter.Soffice ?? "(none)"}");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var made = await Converter.ConvertAsync(args[1], args[2]);
                    sb.AppendLine($"made: {made} ({new FileInfo(made).Length} bytes, {sw.ElapsedMilliseconds} ms)");
                    break;
                case "--test-mixer": // <out>
                    foreach (var a in VolumeMixer.List(includeSilent: true))
                        sb.AppendLine($"{(a.Playing ? "PLAYING" : "silent ")} {a.Name} pid {a.Pid} vol {a.Volume:0.00}");
                    sb.AppendLine("--- playing only (what the panel shows):");
                    foreach (var a in VolumeMixer.List()) sb.AppendLine($"{a.Name} {a.Volume * 100:0}%");
                    break;
                case "--test-setvolume": // <app key> <0..1> <out>
                    VolumeMixer.SetVolume(args[1], float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
                    foreach (var a in VolumeMixer.List(includeSilent: true).Where(a => a.Key == args[1]))
                        sb.AppendLine($"{a.Name} now {a.Volume:0.00}");
                    break;
                case "--test-payload": // <text> <out>
                    var events = KeyTyper.Payload(args[1]);
                    sb.AppendLine($"INPUT size {KeyTyper.InputSize} (x64/arm64 expects 40)");
                    sb.AppendLine($"events {events.Count} for {args[1].Length} chars");
                    var rebuilt = new StringBuilder();
                    bool ok = true;
                    for (int i = 0; i < events.Count; i++)
                    {
                        var k = events[i];
                        bool up = (k.dwFlags & 0x2) != 0;
                        ok &= k.wVk == 0 && (k.dwFlags & 0x4) != 0 && up == (i % 2 == 1) && k.dwExtraInfo == PushToTalkHook.OwnTag;
                        if (!up) rebuilt.Append((char)k.wScan);
                    }
                    sb.AppendLine($"round trip: {rebuilt}");
                    sb.AppendLine($"all unicode, down/up alternating, tagged: {ok}");
                    sb.AppendLine($"matches: {rebuilt.ToString() == args[1].Replace("\r", "")}");
                    break;
                case "--test-render": // <png dir> <shelf file>... <out>
                    foreach (var state in new[] { "collapsed", "listening", "transcribing", "now", "claude", "tools", "mixer", "shelf", "lid", "approval",
                                                   "now-cal", "now-cal-late", "now-cal-empty", "now-cal-error", "now-cal-unset",
                                                   "claude-usage", "claude-usage-hot", "claude-usage-reset" })
                    {
                        var w = new MainWindow();
                        string png = Path.Combine(args[1], $"render-{state}.png");
                        w.RenderForTest(state, png, args[2..^1]);
                        sb.AppendLine($"{state}: {png} ({new FileInfo(png).Length} bytes)");
                    }
                    break;
                case "--test-record": // <wav> <out>: 2 s from the mic, then the same transcribe call
                    // WinMM first: that's the dictation path, and the first open after idle is the one that fails.
                    var winmm = Dictation.TestRecordAsync(args[1], TimeSpan.FromSeconds(2), wasapi: false);
                    sb.AppendLine(await Task.WhenAny(winmm, Task.Delay(8000)) == winmm ? await winmm : "WinMM: hung (no stop after 8 s)");
                    sb.AppendLine(await Dictation.TestRecordAsync(args[1] + ".wasapi.wav", TimeSpan.FromSeconds(2), wasapi: true));
                    var rec = await Whisper.TranscribeAsync(args[1]);
                    sb.AppendLine($"whisper {rec.Elapsed.TotalMilliseconds:0} ms, text: '{rec.Text}'");
                    break;
                case "--test-exec-state": // <out>: what the system says about sleep blockers right now
                    sb.AppendLine($"system execution state: 0x{SystemState():X8} (ES_SYSTEM_REQUIRED bit 0x1 = {(SystemState() & 1) != 0})");
                    break;
                case "--test-tabs": // <png dir> <out>
                    code = TestTabs(args[1], sb);
                    break;
                case "--test-ics": // <fixture.ics> <out>: recurrence, all-day, overrides, labels
                    code = TestIcs(args[1], sb);
                    break;
                case "--test-usage": // <fixture usage.json> <out>: parse, reset drop, labels, broken file
                    code = TestUsage(args[1], sb);
                    break;
                case "--test-lid": // <out>: dry run, fake power backend, never touches the real scheme
                    code = TestLidDry(sb);
                    break;
                case "--test-lid-real": // <out>: ONE real round trip on the active scheme, then restore
                    code = TestLidReal(sb);
                    break;
                default:
                    sb.AppendLine($"unknown test {args[0]}");
                    code = 2;
                    break;
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
            code = 1;
        }
        await File.WriteAllTextAsync(outPath, sb.ToString());
        return code;
    }

    /// <summary>ICS fixture: weekly RRULE across DST, EXDATE, RECURRENCE-ID override, all-day, UTC, cancelled, ended.</summary>
    private static int TestIcs(string fixture, StringBuilder sb)
    {
        _fails = 0;
        string ics = File.ReadAllText(fixture);
        List<CalEvent> At(DateTime now, out CalEvent? next)
        {
            var list = CalendarFeed.Occurrences(ics, now, now.Date.AddDays(2));
            next = CalendarFeed.Next(list, now);
            sb.AppendLine($"-- now {now:ddd yyyy-MM-dd HH:mm} ET: {list.Count} occurrences");
            foreach (var e in list) sb.AppendLine($"   {e.Start:ddd MM-dd HH:mm}-{e.End:HH:mm} {e.Title}");
            sb.AppendLine($"   next: {(next == null ? "(none)" : CalendarFeed.Label(next, now))}");
            return list;
        }
        var mon = new DateTime(2026, 11, 9);
        var l1 = At(mon.AddHours(11), out var n1);
        Check(sb, n1 != null && CalendarFeed.Label(n1, mon.AddHours(11)) == "1:30 PM Research", "Mon 11:00 next = '1:30 PM Research' (weekly RRULE that started in EDT still 1:30 PM after DST ended)");
        Check(sb, !l1.Any(e => e.Title.Contains("All-day")), "all-day event skipped");
        Check(sb, !l1.Any(e => e.Title.Contains("Cancelled")), "STATUS:CANCELLED skipped");
        Check(sb, !l1.Any(e => e.Title.Contains("Ended")), "COUNT=3 series from October not expanded into November");
        Check(sb, l1.Any(e => e.Title == "Call with Alex" && e.Start == mon.AddDays(1).AddHours(15)), "UTC 20:00Z event lands at 3:00 PM ET (EST)");
        Check(sb, l1.Any(e => e.Title == "Biology Lecture" && e.Start == mon.AddDays(1).AddHours(9.5)), "TU/TH weekly lecture on Tue 9:30");

        At(mon.AddHours(22), out var n2);
        Check(sb, n2 != null && CalendarFeed.Label(n2, mon.AddHours(22)) == "tmrw 9:30 AM Biology Lecture", "Mon 22:00 next = 'tmrw 9:30 AM Biology Lecture'");

        At(mon.AddHours(14), out var n3);
        Check(sb, n3 != null && n3.Title == "Biology Lecture", "during Research (in progress) next moves on to the next start");

        var fri = new DateTime(2026, 11, 13);
        var l4 = At(fri.AddHours(8), out _);
        Check(sb, !l4.Any(e => e.Title == "Research" && e.Start.Date == fri), "EXDATE removes Fri 11-13 Research");

        var mon2 = new DateTime(2026, 11, 16);
        var l5 = At(mon2.AddHours(8), out var n5);
        Check(sb, l5.Count(e => e.Start.Date == mon2 && e.Title.StartsWith("Research")) == 1, "RECURRENCE-ID override replaces (not duplicates) Mon 11-16");
        Check(sb, n5 != null && CalendarFeed.Label(n5, mon2.AddHours(8)) == "2:00 PM Research (moved)", "override moved to '2:00 PM Research (moved)'");

        var dec = new DateTime(2026, 12, 15); // Tue after the lecture's UNTIL.
        var l6 = At(dec.AddHours(8), out _);
        Check(sb, !l6.Any(e => e.Title == "Biology Lecture"), "UNTIL ends the lecture series");

        bool threw = false;
        try { CalendarFeed.Occurrences("not a calendar", mon, mon.AddDays(1)); } catch (Exception) { threw = true; }
        sb.AppendLine($"   garbage input threw: {threw} (the notch shows 'calendar feed unreadable')");
        Check(sb, CalendarFeed.FetchAsync("ftp://nope").Exception?.InnerException is CalendarException, "non-http URL refused with a CalendarException, no request made");
        sb.AppendLine(_fails == 0 ? "ALL PASS" : $"{_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    /// <summary>usage.json fixture.</summary>
    private static int TestUsage(string fixture, StringBuilder sb)
    {
        _fails = 0;
        string json = File.ReadAllText(fixture);
        var at = DateTimeOffset.Parse("2026-11-09T00:40:00Z");
        var s = ClaudeUsageFile.Parse(json, at)!;
        sb.AppendLine($"5h: {(s.FiveHour == null ? "-" : ClaudeUsageFile.Describe(s.FiveHour, at))}");
        sb.AppendLine($"week: {(s.Week == null ? "-" : ClaudeUsageFile.Describe(s.Week, at))}");
        Check(sb, s.FiveHour?.Percent == 27 && s.Week?.Percent == 4, "percentages 27 / 4");
        Check(sb, s.FiveHour != null && ClaudeUsageFile.Describe(s.FiveHour, at) == "27% · resets 11:50 PM", "5h label '27% · resets 11:50 PM' (04:50Z = 11:50 PM EST)");
        Check(sb, s.Week != null && ClaudeUsageFile.Describe(s.Week, at) == "4% · resets Sun 3 PM", "week label '4% · resets Sun 3 PM'");
        Check(sb, s.Updated == DateTimeOffset.Parse("2026-11-09T00:35:34.800Z"), "updated timestamp read");
        var later = DateTimeOffset.Parse("2026-11-09T05:00:00Z");
        var s2 = ClaudeUsageFile.Parse(json, later)!;
        Check(sb, s2.FiveHour == null && s2.Week != null, "after 04:50Z the 5h window is dropped (reset), week kept");
        var tmrw = ClaudeUsageFile.Parse("""{"rateLimits":[{"kind":"five_hour","percentUsed":99.9,"resetsAt":"2026-11-09T14:00:00Z"}]}""", at)!;
        Check(sb, tmrw.FiveHour != null && ClaudeUsageFile.Describe(tmrw.FiveHour, at) == "100% · resets tmrw 9 AM", "rounding + 'tmrw' label");
        var empty = ClaudeUsageFile.Parse("""{"updated":"2026-11-09T00:00:00Z","rateLimits":[]}""", at)!;
        Check(sb, empty.IsEmpty, "empty rateLimits = empty snapshot (row hidden)");
        var junk = ClaudeUsageFile.Parse("""{"rateLimits":[{"kind":"five_hour"},{"kind":"x","percentUsed":5},"str",{"kind":"seven_day","percentUsed":150}]}""", at)!;
        Check(sb, junk.FiveHour == null && junk.Week?.Percent == 100, "missing percent skipped, unknown kind ignored, >100 clamped");
        bool threw = false;
        try { ClaudeUsageFile.Parse("""{"rateLimits":[{"kind":""", at); } catch (System.Text.Json.JsonException) { threw = true; }
        Check(sb, threw, "half-written file throws JsonException (Load retries, then returns null)");
        sb.AppendLine(_fails == 0 ? "ALL PASS" : $"{_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    private static int _fails;

    private static void Check(StringBuilder sb, bool ok, string what)
    {
        if (!ok) _fails++;
        sb.AppendLine($"{(ok ? "PASS" : "FAIL")} {what}");
    }

    private static void Click(System.Windows.Controls.Button b) =>
        b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static string SavedTabOnDisk() =>
        File.Exists(NotchSettings.FilePath) ? NotchSettings.Load().Tab : "(no file)";

    /// <summary>Tab bar: each tab shows exactly its panel, clicks persist, the approval card still wins.</summary>
    private static int TestTabs(string pngDir, StringBuilder sb)
    {
        _fails = 0;
        File.Delete(NotchSettings.FilePath);
        var w = new MainWindow();
        Check(sb, w.CurrentTab == MainWindow.MainTab.Now, $"fresh settings open on Now ({w.VisibilityReport()})");

        var cases = new (System.Windows.Controls.Button Button, MainWindow.MainTab Tab, System.Windows.FrameworkElement Panel)[]
        {
            (w.ClaudeTab, MainWindow.MainTab.Claude, w.ClaudePanel),
            (w.ToolsTab, MainWindow.MainTab.Tools, w.ToolsPanel),
            (w.NowTab, MainWindow.MainTab.Now, w.NowPanel),
            (w.ToolsTab, MainWindow.MainTab.Tools, w.ToolsPanel),
        };
        var panels = new System.Windows.FrameworkElement[] { w.NowPanel, w.ClaudePanel, w.ToolsPanel };
        foreach (var (button, tab, panel) in cases)
        {
            Click(button);
            int visible = panels.Count(p => p.Visibility == System.Windows.Visibility.Visible);
            Check(sb, w.CurrentTab == tab && panel.Visibility == System.Windows.Visibility.Visible && visible == 1,
                $"click {button.Name}: only {panel.Name} visible ({visible} panel visible) | {w.VisibilityReport()}");
            Check(sb, SavedTabOnDisk() == tab.ToString(), $"settings.json Tab = {SavedTabOnDisk()} after {button.Name}");
            string png = Path.Combine(pngDir, $"tab-{tab.ToString().ToLowerInvariant()}.png");
            w.RenderCurrent(png, expanded: true);
            sb.AppendLine($"     render {png} ({new FileInfo(png).Length} bytes)");
        }

        // The lid option ships off; this test covers it switched on.
        Check(sb, !new NotchSettings().LidAwake, "lid option is off by default");
        var lidOn = NotchSettings.Load();
        lidOn.LidAwake = true;
        lidOn.Save();
        var w2 = new MainWindow();
        Check(sb, w2.CurrentTab == MainWindow.MainTab.Tools, $"new window reopens on the last tab: {w2.CurrentTab}");

        // A peek / file drag switches without saving; collapse goes back to the saved tab.
        w2.SelectTab(MainWindow.MainTab.Claude, remember: false);
        Check(sb, SavedTabOnDisk() == "Tools", $"unsaved switch leaves settings at {SavedTabOnDisk()}");
        w2.CollapseForTest();
        Check(sb, w2.CurrentTab == MainWindow.MainTab.Tools, $"collapse returns to saved tab: {w2.CurrentTab}");

        // Pending approval replaces the whole tabbed view, from any tab, and gives it back after.
        foreach (var tab in new[] { MainWindow.MainTab.Tools, MainWindow.MainTab.Claude, MainWindow.MainTab.Now })
        {
            w2.SelectTab(tab, remember: false);
            w2.ShowFakeRequestForTest();
            Check(sb, w2.Expanded.Visibility == System.Windows.Visibility.Collapsed && w2.ApprovalView.Visibility == System.Windows.Visibility.Visible,
                $"pending request on {tab}: approval card replaces tabs | {w2.VisibilityReport()}");
            if (tab == MainWindow.MainTab.Tools)
            {
                string png = Path.Combine(pngDir, "tab-approval-over-tools.png");
                w2.RenderCurrent(png, expanded: true);
                sb.AppendLine($"     render {png} ({new FileInfo(png).Length} bytes)");
            }
            w2.ClearFakeRequestForTest();
            Check(sb, w2.Expanded.Visibility == System.Windows.Visibility.Visible && w2.ApprovalView.Visibility == System.Windows.Visibility.Collapsed && w2.CurrentTab == tab,
                $"request answered: back on {w2.CurrentTab} | {w2.VisibilityReport()}");
        }

        // Lid badge on the Awake button follows the guard (fake backend in test mode).
        w2.SelectTab(MainWindow.MainTab.Tools, remember: false);
        w2.SetClaudeForTest(busy: true, working: true);
        Check(sb, w2.LidForTest?.Active == true && w2.LidBadge.Visibility == System.Windows.Visibility.Visible && w2.ToolsTabDot.Visibility == System.Windows.Visibility.Visible,
            $"working + Awake on: lid override live, 'lid ok' badge shown (KeepAwake.Holding={KeepAwake.Holding})");
        string lidPng = Path.Combine(pngDir, "tab-tools-lid-ok.png");
        w2.RenderCurrent(lidPng, expanded: true);
        sb.AppendLine($"     render {lidPng} ({new FileInfo(lidPng).Length} bytes)");
        Click(w2.AwakeTab); // Awake off
        Check(sb, w2.LidForTest?.Active == false && w2.LidBadge.Visibility == System.Windows.Visibility.Collapsed,
            "Awake clicked off: lid restored, badge hidden");
        Click(w2.AwakeTab); // back on
        Check(sb, w2.LidForTest?.Active == true, "Awake clicked back on while working: override re-applied");
        w2.SetClaudeForTest(busy: false, working: false);
        Check(sb, w2.LidForTest?.Active == false && w2.LidBadge.Visibility == System.Windows.Visibility.Collapsed, "work stopped: lid restored, badge hidden");
        w2.SetClaudeForTest(busy: true, working: false);
        Check(sb, w2.LidForTest?.Active == false, "needs-you only (not working): no lid override");
        KeepAwake.Set(false);

        sb.AppendLine($"{_fails} failed");
        File.Delete(NotchSettings.FilePath);
        return _fails == 0 ? 0 : 1;
    }

    /// <summary>LidGuard logic against an in-memory power backend.</summary>
    private static int TestLidDry(StringBuilder sb)
    {
        _fails = 0;
        File.Delete(NotchSettings.FilePath);
        var fake = new FakeLidPower();
        var settings = NotchSettings.Load();
        var g = new LidGuard(fake, settings);

        g.Update(true);
        var disk = NotchSettings.Load().LidOverride;
        Check(sb, g.Active && fake.Ac == 0 && fake.Dc == 0, $"working: lid AC/DC = {fake.Ac}/{fake.Dc} (want 0/0)");
        Check(sb, disk is { Ac: 1, Dc: 1 }, $"originals persisted before change: {(disk == null ? "none" : $"{disk.Ac}/{disk.Dc} scheme {disk.Scheme}")}");
        g.Update(true);
        Check(sb, fake.Writes == 1, $"second Update(true) is a no-op (writes={fake.Writes})");
        g.Update(false);
        Check(sb, !g.Active && fake.Ac == 1 && fake.Dc == 1 && NotchSettings.Load().LidOverride == null,
            $"work stopped: restored {fake.Ac}/{fake.Dc}, record cleared");

        fake.OnBattery = true; fake.Percent = 15;
        g.Update(true);
        Check(sb, !g.Active && g.BatteryBlocked && fake.Ac == 1, $"battery 15%: no override (blocked={g.BatteryBlocked}, AC/DC {fake.Ac}/{fake.Dc})");
        fake.Percent = 60;
        g.Update(true);
        Check(sb, g.Active, "battery 60%: override applies");
        fake.Percent = 19;
        g.Update(true);
        Check(sb, !g.Active && fake.Ac == 1 && fake.Dc == 1, $"battery drops to 19% while overridden: restored {fake.Ac}/{fake.Dc}");
        fake.OnBattery = false; fake.Percent = 10;
        g.Update(true);
        Check(sb, g.Active, "plugged in at 10%: override applies (guard is battery-only)");
        g.Update(false);

        // Crash: override live, process dies without restoring. Next start reads settings.json and restores.
        g.Update(true);
        var afterCrash = NotchSettings.Load();
        var g2 = new LidGuard(fake, afterCrash);
        Check(sb, afterCrash.LidOverride != null && fake.Ac == 0, "crash leaves record + lid 0/0 behind");
        bool recovered = g2.RecoverStale();
        Check(sb, recovered && fake.Ac == 1 && fake.Dc == 1 && NotchSettings.Load().LidOverride == null,
            $"startup recovery: restored {fake.Ac}/{fake.Dc}, record cleared");
        Check(sb, !new LidGuard(fake, NotchSettings.Load()).RecoverStale(), "clean start: nothing to recover");

        // He changes the lid action himself mid-override: keep his choice.
        g = new LidGuard(fake, NotchSettings.Load());
        g.Update(true);
        fake.Ac = 3;
        g.Update(false);
        Check(sb, fake.Ac == 3 && fake.Dc == 1, $"manual change during override kept: AC/DC {fake.Ac}/{fake.Dc} (want 3/1)");
        fake.Ac = 1;

        // Write fails (e.g. access denied): nothing left changed, error surfaced.
        fake.FailWrites = true;
        g.Update(true);
        Check(sb, !g.Active && g.Error != null && fake.Ac == 1 && fake.Dc == 1,
            $"write failure: not active, lid untouched {fake.Ac}/{fake.Dc}, error '{g.Error}'");
        fake.FailWrites = false;
        g.Update(false);
        Check(sb, !g.Active && fake.Ac == 1 && fake.Dc == 1, $"after failure + retry restore: {fake.Ac}/{fake.Dc}, active={g.Active}");

        // Can't record the originals: don't touch them.
        string real = NotchSettings.FilePath;
        NotchSettings.FilePath = Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid(), "settings.json");
        var s3 = new NotchSettings();
        int before = fake.Writes;
        var g3 = new LidGuard(fake, s3);
        g3.Update(true);
        Check(sb, !g3.Active && fake.Writes == before && fake.Ac == 1, $"settings unsaveable: lid untouched, error '{g3.Error}'");
        NotchSettings.FilePath = real;

        sb.AppendLine($"{_fails} failed");
        File.Delete(NotchSettings.FilePath);
        return _fails == 0 ? 0 : 1;
    }

    /// <summary>One real apply + restore on the active power scheme.</summary>
    private static int TestLidReal(StringBuilder sb)
    {
        _fails = 0;
        File.Delete(NotchSettings.FilePath);
        var power = new RealLidPower();
        var scheme = power.ActiveScheme();
        var (ac0, dc0) = power.Read(scheme);
        var (onBattery, percent) = power.Battery();
        sb.AppendLine($"scheme {scheme}, original lid AC/DC = {ac0}/{dc0}, on battery {onBattery}, {percent}%");
        var g = new LidGuard(power, NotchSettings.Load());
        g.Update(true);
        var (ac1, dc1) = power.Read(scheme);
        Check(sb, g.Active && ac1 == 0 && dc1 == 0, $"applied: AC/DC = {ac1}/{dc1} (want 0/0), error '{g.Error}', battery blocked {g.BatteryBlocked}");
        g.Update(false);
        var (ac2, dc2) = power.Read(scheme);
        Check(sb, !g.Active && ac2 == ac0 && dc2 == dc0, $"restored: AC/DC = {ac2}/{dc2} (want {ac0}/{dc0}), error '{g.Error}'");
        if (ac2 != ac0 || dc2 != dc0)
        {
            power.Write(scheme, ac0, dc0); // Belt and braces.
            power.Apply(scheme);
        }
        sb.AppendLine($"{_fails} failed");
        File.Delete(NotchSettings.FilePath);
        return _fails == 0 ? 0 : 1;
    }

    public static uint SystemState()
    {
        CallNtPowerInformation(16 /* SystemExecutionState */, IntPtr.Zero, 0, out uint state, sizeof(uint));
        return state;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inLen, out uint output, uint outLen);
}
