using System.IO;
using System.Media;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Notch;

public partial class MainWindow : Window
{
    // Widths include room for the hide arrow on the right.
    private const double CompactWidth = 214, CompactFocusWidth = 344, CompactHeight = 32;
    private const double ExpandedWidth = 440;
    private static readonly Duration AnimDuration = TimeSpan.FromMilliseconds(260);

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Notch";

    private readonly MediaService _media = new();
    private readonly Pomodoro _pomodoro = new();
    private readonly FocusSessionFile _sessionFile = new();
    private readonly DispatcherTimer _sessionDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private FocusSession? _session;
    private readonly ClaudeStatusFile _claudeFile = new();
    private readonly DispatcherTimer _claudeDebounce = new() { Interval = TimeSpan.FromMilliseconds(120) };
    // Re-checks staleness when no hook has written for a while.
    private readonly DispatcherTimer _claudeTick = new() { Interval = TimeSpan.FromSeconds(30) };
    // Last state seen per session, so toasts fire on transitions only. Null until the first load.
    private Dictionary<string, ClaudeState>? _claudeSeen;
    private ClaudeState _claudeShown = ClaudeState.Idle;
    private MediaInfo _lastMedia = MediaInfo.Empty;
    // WPF's MouseLeave misfires on layered windows after a button releases mouse capture,
    // so hover is decided by polling the real cursor position instead.
    private readonly DispatcherTimer _hoverPoll = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private static readonly TimeSpan CollapseDelay = TimeSpan.FromMilliseconds(350);
    private DateTime _lastHover = DateTime.MinValue;
    private DateTime _peekUntil = DateTime.MinValue;
    private bool _expanded;

    public MainWindow()
    {
        InitializeComponent();

        _hoverPoll.Tick += (_, _) => PollHover();
        _hoverPoll.Start();

        _pomodoro.Changed += UpdateTimerUi;
        _pomodoro.PhaseEnded += OnPhaseEnded;
        _media.Changed += info => Dispatcher.BeginInvoke(() => ShowMedia(info));
        _sessionDebounce.Tick += (_, _) => { _sessionDebounce.Stop(); LoadSession(); };
        // The watcher fires several times per save, off the UI thread; collapse them into one reload.
        _sessionFile.Changed += () => Dispatcher.BeginInvoke(() => { _sessionDebounce.Stop(); _sessionDebounce.Start(); });
        _claudeDebounce.Tick += (_, _) => { _claudeDebounce.Stop(); LoadClaude(); };
        _claudeFile.Changed += () => Dispatcher.BeginInvoke(() => { _claudeDebounce.Stop(); _claudeDebounce.Start(); });
        _claudeTick.Tick += (_, _) => LoadClaude();
        _requestDebounce.Tick += (_, _) => { _requestDebounce.Stop(); LoadRequests(); };
        _requests.Changed += () => Dispatcher.BeginInvoke(() => { _requestDebounce.Stop(); _requestDebounce.Start(); });
        _heartbeat.Tick += (_, _) =>
        {
            ClaudeRequestQueue.Beat();
            if (_pendingRequests.Count > 0) LoadRequests(); // Drop requests whose hook died or timed out.
        };
        AnswerBox.TextChanged += (_, _) =>
            AnswerPlaceholder.Visibility = AnswerBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApprovalView.Opacity = 0;
        InitTools();
        InitFeeds();
        Closed += (_, _) =>
        {
            ClaudeRequestQueue.Retire();
            _hotkeys?.Dispose();
            DisposeTools();
        };

        Loaded += OnLoaded;
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(Redraw);
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
                Dispatcher.BeginInvoke(() => Redraw);
        };
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(() => Redraw);
            // Plugged in / unplugged / battery level: the lid guard's under-20% rule.
            else if (e.Mode == PowerModes.StatusChange) Dispatcher.BeginInvoke(OnPowerStatusChanged);
        };
        // Shutdown / sign-out: put the lid action back before Windows kills us.
        SystemEvents.SessionEnding += (_, _) => LidGuard.RestoreCurrent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Hardware-rendered layered windows can go blank for good after a GPU reset (sleep, lock,
        // driver update). The notch is tiny, so software rendering costs nothing and can't lose its device.
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
            _hotkeys = new Hotkeys(source);
            _hotkeys.Pressed += OnHotkey;
            UpdateHotkeys();
            HookRedrawMessages(source);
        }
    }

    /// <summary>Backstop for the blank-window bug: re-place and force a full repaint.</summary>
    private void Redraw()
    {
        PositionAtTopCenter();
        Hide();
        Show();
        Topmost = false;
        Topmost = true;
        InvalidateVisual();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionAtTopCenter();
        HideFromAltTab();
        StartupItem.IsChecked = IsStartupEnabled();
        LidItem.IsChecked = _settings.LidAwake;
        UpdateTimerUi();
        LoadSession();
        ClaudeRequestQueue.Beat();
        _heartbeat.Start();
        LoadRequests(); // Also runs LoadClaude.
        _claudeTick.Start();

        try
        {
            await _media.StartAsync();
        }
        catch (Exception ex)
        {
            CompactTitle.Text = "Media unavailable";
            TrackTitle.Text = "Media unavailable";
            Artist.Text = ex.Message;
        }
    }

    private void PositionAtTopCenter()
    {
        var area = SystemParameters.WorkArea;
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;
        // If the taskbar sits at the top, tuck under it instead of behind it.
        if (area.Top > 0) Top = area.Top;
    }

    // ---------- Expand / collapse ----------

    // Instant open on hover; the poll handles closing.
    private void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!WantsExpand()) return;
        _lastHover = DateTime.UtcNow;
        SetExpanded(true);
    }

    /// <summary>Hover opens the pill, except when hidden or when the cursor is on the hide arrow.</summary>
    private bool WantsExpand() =>
        !_minimized && IsCursorOver(Pill) && (_expanded || !IsCursorOver(HideButton));

    private void PollHover()
    {
        var now = DateTime.UtcNow;
        if (WantsExpand())
        {
            _lastHover = now;
            _peekUntil = DateTime.MinValue;
            SetExpanded(true);
            return;
        }

        if (!_expanded || Pill.ContextMenu?.IsOpen == true || _draggingOut) return;
        if (HasPending || AnswerBox.IsKeyboardFocusWithin) return; // Waiting on you: stay open until answered.
        if (now - _lastHover > CollapseDelay && now > _peekUntil) SetExpanded(false);
    }

    private static bool IsCursorOver(FrameworkElement el)
    {
        if (!GetCursorPos(out var p) || !el.IsLoaded || !el.IsVisible) return false;
        // PointToScreen returns physical pixels, same space as GetCursorPos.
        var topLeft = el.PointToScreen(new Point(0, 0));
        var bottomRight = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
        return p.X >= topLeft.X && p.X < bottomRight.X && p.Y >= topLeft.Y && p.Y < bottomRight.Y;
    }

    // ---------- Hide / show ----------

    private const double HiddenWidth = 44, HiddenHeight = 18;
    private bool _minimized;

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        SetExpanded(false); // No-op from the collapsed pill; closes the panel when hidden from the open view.
        _minimized = true;
        Compact.Visibility = Visibility.Collapsed;
        ShowButton.Visibility = Visibility.Visible;
        Pill.CornerRadius = new CornerRadius(0, 0, 9, 9);
        AnimatePillSize(HiddenWidth, HiddenHeight);
    }

    private void Show_Click(object sender, RoutedEventArgs e)
    {
        _minimized = false;
        ShowButton.Visibility = Visibility.Collapsed;
        Compact.Visibility = Visibility.Visible;
        Pill.CornerRadius = new CornerRadius(0, 0, 16, 16);
        AnimatePillSize(CurrentCompactWidth, CompactHeight);
    }

    private void AnimatePillSize(double width, double height)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Pill.BeginAnimation(WidthProperty, new DoubleAnimation(width, AnimDuration) { EasingFunction = ease });
        Pill.BeginAnimation(HeightProperty, new DoubleAnimation(height, AnimDuration) { EasingFunction = ease });
    }

    private void SetExpanded(bool expand)
    {
        if (expand == _expanded) return;
        _expanded = expand;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Pill.BeginAnimation(WidthProperty, new DoubleAnimation(expand ? ExpandedWidth : CurrentCompactWidth, AnimDuration) { EasingFunction = ease });
        Pill.BeginAnimation(HeightProperty, new DoubleAnimation(expand ? MeasureExpandedHeight() : CompactHeight, AnimDuration) { EasingFunction = ease });
        Pill.CornerRadius = expand ? new CornerRadius(0, 0, 26, 26) : new CornerRadius(0, 0, 16, 16);

        Expanded.BeginAnimation(OpacityProperty, new DoubleAnimation(expand ? 1 : 0, TimeSpan.FromMilliseconds(expand ? 220 : 90)));
        ApprovalView.BeginAnimation(OpacityProperty, new DoubleAnimation(expand ? 1 : 0, TimeSpan.FromMilliseconds(expand ? 220 : 90)));
        ApprovalView.IsHitTestVisible = expand;
        if (!expand) AllowActivation(false);
        Compact.BeginAnimation(OpacityProperty, new DoubleAnimation(expand ? 0 : 1, TimeSpan.FromMilliseconds(expand ? 90 : 220)));
        Expanded.IsHitTestVisible = expand;
        // The invisible compact row would otherwise still catch clicks under the expanded view.
        Compact.IsHitTestVisible = !expand;
        // A peek or a file drag may have switched tabs without saving; closing goes back to the saved one.
        if (!expand) SelectTab(SavedTab, remember: false);
        OnToolsExpanded(expand);

    }

    /// <summary>Expanded height follows content, since the todo list changes length.</summary>
    private double MeasureExpandedHeight()
    {
        FrameworkElement content = HasPending ? ApprovalView : Expanded;
        content.Measure(new Size(ExpandedWidth, double.PositiveInfinity));
        return Math.Ceiling(content.DesiredSize.Height);
    }

    /// <summary>Re-fit the open pill after its content changed.</summary>
    private void ResizeIfExpanded()
    {
        if (!_expanded) return;
        Pill.BeginAnimation(HeightProperty, new DoubleAnimation(MeasureExpandedHeight(), AnimDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    // ---------- Focus session (steps from Claude) ----------

    private sealed record StepRow(int Index, string Text, string MinutesLabel,
        System.Windows.Media.Brush TextBrush, FontWeight Weight);

    private const int MaxSteps = 6;

    private bool HasActiveStep => _session?.Current != null;
    private double CurrentCompactWidth => HasActiveStep || HasPending ? CompactFocusWidth : CompactWidth;

    private void LoadSession()
    {
        var (session, error) = _sessionFile.Load();
        // A finished session from an earlier day is noise; don't leave it parked in the notch.
        if (session is { Current: null } && FocusSessionFile.LastWritten?.Date < DateTime.Today) session = null;
        _session = session;

        bool show = session is { Tasks.Count: > 0 } || error != null;
        NowSection.Visibility = NowDivider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (error != null)
        {
            NowHeader.Text = "NOW";
            NowProgress.Text = "";
            NowList.ItemsSource = null;
            NowStatus.Text = error;
            NowStatus.Visibility = Visibility.Visible;
        }
        else if (session != null)
        {
            var open = session.Tasks.Select((t, i) => (t, i)).Where(x => !x.t.Done).ToList();
            NowHeader.Text = string.IsNullOrWhiteSpace(session.Title) ? "NOW" : $"NOW · {session.Title.ToUpperInvariant()}";
            NowProgress.Text = $"{session.DoneCount}/{session.Tasks.Count}";
            NowList.ItemsSource = open.Take(MaxSteps).Select((x, n) => new StepRow(
                x.i,
                x.t.Text,
                x.t.Minutes is int m ? $"{m}m" : "",
                n == 0 ? CurrentStepBrush : LaterStepBrush,
                n == 0 ? FontWeights.SemiBold : FontWeights.Normal)).ToList();

            int hidden = open.Count - MaxSteps;
            NowStatus.Text = open.Count == 0
                ? "Session done. Tell Claude what's next."
                : hidden > 0 ? $"+{hidden} more" : "";
            NowStatus.Visibility = NowStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateCompact();
        ResizeIfExpanded();
    }

    private void StepDone_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not int index || _session == null) return;
        if (index < 0 || index >= _session.Tasks.Count) return;

        var step = _session.Tasks[index];
        step.Done = true;
        if (!TrySave(_session)) return;
        LoadSession();
    }

    private bool TrySave(FocusSession session)
    {
        try
        {
            _sessionFile.Save(session);
            return true;
        }
        catch (IOException ex)
        {
            NowStatus.Text = $"Couldn't save: {ex.Message}";
            NowStatus.Visibility = Visibility.Visible;
            return false;
        }
    }

    /// <summary>Collapsed pill: current step while a session is active, otherwise the song.</summary>
    private void UpdateCompact()
    {
        var step = _session?.Current;
        string? dictating = DictationCompactText;
        if (dictating != null)
        {
            CompactTitle.Text = dictating;
            CompactTitle.Foreground = _dictationPhase == Dictation.Phase.Idle ? NeedsYouBrush : CurrentStepBrush;
        }
        else if (_currentRequest is { } req)
        {
            CompactStep.Text = _pendingRequests.Count > 1 ? $"{_pendingRequests.Count}?" : "?";
            CompactTitle.Text = req.IsQuestion ? $"Question · {req.Name}" : $"Approve? {req.Title}";
            CompactTitle.Foreground = NeedsYouBrush;
        }
        else if (step != null)
        {
            CompactStep.Text = $"{_session!.DoneCount + 1}/{_session.Tasks.Count}";
            CompactTitle.Text = step.Text;
            CompactTitle.Foreground = CurrentStepBrush;
        }
        else
        {
            var info = _lastMedia;
            CompactTitle.Text = string.IsNullOrEmpty(info.Artist) ? info.Title : $"{info.Title} · {info.Artist}";
            CompactTitle.Foreground = LaterStepBrush;
        }
        bool mic = dictating != null && _dictationPhase != Dictation.Phase.Idle;
        bool badge = !mic && dictating == null && (step != null || _currentRequest != null);
        DictationBadge.Visibility = mic ? Visibility.Visible : Visibility.Collapsed;
        CompactStep.Visibility = badge ? Visibility.Visible : Visibility.Collapsed;
        CompactArtBox.Visibility = badge || mic ? Visibility.Collapsed : Visibility.Visible;

        if (!_expanded && !_minimized && Math.Abs(Pill.Width - CurrentCompactWidth) > 0.5)
        {
            Pill.BeginAnimation(WidthProperty, new DoubleAnimation(CurrentCompactWidth, AnimDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }
    }

    // ---------- Claude Code status (hooks -> ~/.notch/claude-state.json) ----------

    private static readonly System.Windows.Media.Brush WorkingBrush = Frozen("#0A84FF");
    private static readonly System.Windows.Media.Brush NeedsYouBrush = Frozen("#FF9F43");
    private static readonly System.Windows.Media.Brush DoneBrush = Frozen("#4CD964");
    private static readonly System.Windows.Media.Brush HiddenTabBrush = Frozen("#8E8E93");
    private static readonly System.Windows.Media.Brush StepLatestBrush = Frozen("#F4F6FA");
    private static readonly System.Windows.Media.Brush StepOlderBrush = Frozen("#8E8E93");

    private sealed record FeedRow(string Text, System.Windows.Media.Brush Brush);

    private const int FeedSteps = 5;
    // Every session from the last load (stale included), so jump-to-window works for a request's session too.
    private List<ClaudeSession> _claudeAll = [];
    // Picked with the "1/3" button; null = follow the most urgent session.
    private string? _claudeSelectedId;
    private ClaudeSession? _claudeRowSession;

    private void LoadClaude()
    {
        var now = DateTime.Now;
        var sessions = _claudeFile.Load();
        _claudeAll = sessions;
        var live = sessions.Where(s => s.Kind != ClaudeState.Idle && !s.IsStale(now))
                           .OrderByDescending(s => s.Kind).ThenByDescending(s => s.Ts).ToList();
        var urgent = live.FirstOrDefault();
        UpdateKeepAwake(_currentRequest != null || live.Any(s => s.Kind is ClaudeState.Working or ClaudeState.NeedsYou),
                        live.Any(s => s.Kind == ClaudeState.Working));

        // Toast on transitions into needs_you / done. The first load only seeds, so launching the notch is quiet.
        var seen = live.ToDictionary(s => s.Id, s => s.Kind);
        if (_claudeSeen != null)
        {
            foreach (var s in live)
            {
                if (_claudeSeen.TryGetValue(s.Id, out var before) && before == s.Kind) continue;
                if (s.Kind == ClaudeState.NeedsYou) Toasts.Show($"{s.Name} needs you", s.Message);
                else if (s.Kind == ClaudeState.Done) Toasts.Show($"{s.Name} is done", $"{s.Summary}. {s.Message}");
            }
        }
        bool newNeedsYou = _claudeSeen != null && live.Any(s => s.Kind == ClaudeState.NeedsYou
            && (!_claudeSeen.TryGetValue(s.Id, out var b) || b != ClaudeState.NeedsYou));
        _claudeSeen = seen;

        // A pending approval outranks everything: that's the one thing Claude is blocked on.
        var kind = _currentRequest != null ? ClaudeState.NeedsYou : urgent?.Kind ?? ClaudeState.Idle;
        var brush = kind switch
        {
            ClaudeState.NeedsYou => NeedsYouBrush,
            ClaudeState.Working => WorkingBrush,
            ClaudeState.Done => DoneBrush,
            _ => null,
        };
        ClaudeDot.Visibility = brush != null ? Visibility.Visible : Visibility.Collapsed;
        if (brush != null)
        {
            ClaudeDot.Fill = brush;
            ClaudeGlow.Color = ((System.Windows.Media.SolidColorBrush)brush).Color;
        }
        // Hidden notch: tint the little tab so the state still reads at a glance.
        ShowButton.Foreground = brush ?? HiddenTabBrush;

        // The expanded row shows one session: the one you picked, else the most urgent.
        var shown = live.FirstOrDefault(s => s.Id == _claudeSelectedId) ?? urgent;
        if (shown == null) _claudeSelectedId = null;
        _claudeRowSession = shown;
        ClaudeRow.Visibility = shown != null ? Visibility.Visible : Visibility.Collapsed;
        ClaudeEmpty.Visibility = shown != null ? Visibility.Collapsed : Visibility.Visible;
        if (shown != null) RenderClaudeRow(shown, live, now);
        // The Claude tab carries the same dot as the collapsed pill, so the state reads from any tab.
        ClaudeTabDot.Visibility = brush != null ? Visibility.Visible : Visibility.Collapsed;
        if (brush != null) ClaudeTabDot.Fill = brush;

        if (kind != _claudeShown)
        {
            _claudeShown = kind;
            // Breathe while working; hold steady when it needs you or is done.
            if (kind == ClaudeState.Working)
            {
                var pulse = new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(900))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                Timeline.SetDesiredFrameRate(pulse, 20); // Software rendering: keep the CPU cost tiny.
                ClaudeDot.BeginAnimation(OpacityProperty, pulse);
            }
            else
            {
                ClaudeDot.BeginAnimation(OpacityProperty, null);
                ClaudeDot.Opacity = 1;
            }
        }

        // Claude is blocked on you (a question or idle prompt, not an approval, which stays open): peek for a moment.
        if (newNeedsYou && !_minimized && _currentRequest == null)
        {
            _peekUntil = DateTime.UtcNow.AddSeconds(4);
            if (!_expanded) SelectTab(MainTab.Claude, remember: false); // Peek shows who needs you; the saved tab comes back on close.
            SetExpanded(true);
        }

        ResizeIfExpanded();
    }

    private void RenderClaudeRow(ClaudeSession s, List<ClaudeSession> live, DateTime now)
    {
        var brush = s.Kind switch
        {
            ClaudeState.NeedsYou => NeedsYouBrush,
            ClaudeState.Done => DoneBrush,
            _ => WorkingBrush,
        };
        ClaudeRowDot.Fill = brush;
        bool twin = live.Count(x => x.Name == s.Name) > 1;
        ClaudeName.Text = twin && s.Id.Length >= 4 ? $"{s.Name} · {s.Id[..4]}" : s.Name;
        ClaudeJump.ToolTip = $"Jump to this session's window ({Hotkeys.Keys[Hotkeys.Jump].Label})\n{s.Cwd}";

        string ago = Ago(now - s.When);
        ClaudeStateText.Text = s.Kind switch
        {
            ClaudeState.NeedsYou => "needs you",
            ClaudeState.Done => $"done {ago}",
            _ => $"working · {ago}",
        };
        ClaudeStateText.Foreground = brush;

        int index = live.FindIndex(x => x.Id == s.Id);
        ClaudeMore.Visibility = live.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ClaudeMore.Content = $"{index + 1}/{live.Count}  ›";

        var steps = s.Steps.TakeLast(FeedSteps).ToList();
        bool done = s.Kind == ClaudeState.Done;
        ClaudeSteps.ItemsSource = done ? null : steps.Select((x, i) =>
            new FeedRow((i == steps.Count - 1 ? "› " : "  ") + x.Text, i == steps.Count - 1 ? StepLatestBrush : StepOlderBrush)).ToList();
        ClaudeSteps.Visibility = !done && steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ClaudeSummary.Text = done ? $"✓ {s.Summary}" : "";
        ClaudeSummary.Visibility = done ? Visibility.Visible : Visibility.Collapsed;

        // Working: the steps say it all, unless there are none yet (then show the prompt).
        ClaudeMessage.Text = s.Message;
        ClaudeMessage.Visibility = (done || s.Kind == ClaudeState.NeedsYou || steps.Count == 0) && s.Message.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;

        var taken = _hotkeys?.Failed.Select(id => Hotkeys.Keys[id].Label).ToList() ?? [];
        ClaudeHint.Text = taken.Count > 0 ? $"Hotkeys taken by another app: {string.Join(", ", taken)}" : "";
        ClaudeHint.Visibility = taken.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string Ago(TimeSpan t) =>
        t.TotalSeconds < 45 ? "now" : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes}m ago" : $"{(int)t.TotalHours}h ago";

    private void ClaudeMore_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.Now;
        var live = _claudeAll.Where(s => s.Kind != ClaudeState.Idle && !s.IsStale(now))
                             .OrderByDescending(s => s.Kind).ThenByDescending(s => s.Ts).ToList();
        if (live.Count < 2) return;
        int i = live.FindIndex(s => s.Id == _claudeRowSession?.Id);
        _claudeSelectedId = live[(i + 1) % live.Count].Id;
        LoadClaude();
    }

    private void ClaudeJump_Click(object sender, RoutedEventArgs e) => JumpTo(_claudeRowSession?.Id);

    /// <summary>Focus the editor / terminal window running a session. Best effort; says so when it can't.</summary>
    private bool JumpTo(string? sessionId)
    {
        var s = _claudeAll.FirstOrDefault(x => x.Id == sessionId) ?? _claudeRowSession;
        var target = s == null ? null : WindowJumper.Find(s);
        if (target == null)
        {
            ShowApprovalStatus("Couldn't find the window for that session.");
            return false;
        }
        return WindowJumper.Focus(target);
    }

    // ---------- Software macropad: approve / reject / answer (hooks -> ~/.notch/pending) ----------

    private readonly ClaudeRequestQueue _requests = new();
    private readonly DispatcherTimer _requestDebounce = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(2) };
    private Hotkeys? _hotkeys;
    private List<PendingRequest> _pendingRequests = [];
    private PendingRequest? _currentRequest;
    // Answered here but the hook hasn't deleted its file yet; never show those again.
    private readonly HashSet<string> _answeredIds = [];
    private int _questionIndex;
    private Dictionary<string, string> _answers = [];
    private readonly HashSet<int> _picked = [];

    private bool HasPending => _currentRequest != null;

    private sealed record OptionRow(int Index, string Label, string Description, Visibility DescriptionVisibility,
        string Key, System.Windows.Media.Brush Background);

    private static readonly System.Windows.Media.Brush OptionBrush = Frozen("#1FFFFFFF");
    private static readonly System.Windows.Media.Brush OptionPickedBrush = Frozen("#0A84FF");

    private void LoadRequests()
    {
        var all = _requests.Load();
        _answeredIds.IntersectWith(all.Select(r => r.Id)); // Forget ids whose hook already cleaned up.
        var list = all.Where(r => !_answeredIds.Contains(r.Id)).ToList();
        var before = _currentRequest?.Id;
        _pendingRequests = list;
        _currentRequest = list.FirstOrDefault(r => r.Id == before) ?? list.FirstOrDefault();
        bool isNew = _currentRequest != null && _currentRequest.Id != before;
        if (_currentRequest?.Id != before) ResetQuestion();
        RenderApproval();

        // A new request opens the notch and keeps it open until it's answered. Hidden means hidden (the tab turns orange).
        if (isNew && !_minimized) SetExpanded(true);
        LoadClaude();
    }

    private void ResetQuestion()
    {
        _questionIndex = 0;
        _answers = [];
        _picked.Clear();
        AnswerBox.Text = "";
    }

    private void RenderApproval()
    {
        var req = _currentRequest;
        Expanded.Visibility = req == null ? Visibility.Visible : Visibility.Collapsed;
        ApprovalView.Visibility = req == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateHotkeys();
        UpdateCompact();
        if (req == null)
        {
            AllowActivation(false);
            ResizeIfExpanded();
            return;
        }

        ApprovalSession.Text = $"{req.Name.ToUpperInvariant()} · {(req.IsQuestion ? "QUESTION" : req.Kind == "plan" ? "PLAN" : "NEEDS APPROVAL")}";
        ApprovalQueue.Text = _pendingRequests.Count > 1 ? $"1 of {_pendingRequests.Count}" : "";
        ApprovalTitle.Text = req.Title;
        ApprovalDetail.Text = req.Detail;
        ApprovalButtons.Visibility = req.IsQuestion ? Visibility.Collapsed : Visibility.Visible;
        QuestionPanel.Visibility = req.IsQuestion ? Visibility.Visible : Visibility.Collapsed;
        ApprovalDetailBox.Visibility = !req.IsQuestion && req.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApproveKey.Text = KeyLabel(Hotkeys.Approve);
        RejectKey.Text = KeyLabel(Hotkeys.Reject);
        PassKey.Text = KeyLabel(Hotkeys.Terminal);
        ApprovalStatus.Visibility = Visibility.Collapsed;

        if (req.IsQuestion)
        {
            var q = req.Questions[Math.Min(_questionIndex, req.Questions.Count - 1)];
            string head = string.IsNullOrWhiteSpace(q.Header) ? "" : $"{q.Header}: ";
            string count = req.Questions.Count > 1 ? $"  ({_questionIndex + 1}/{req.Questions.Count})" : "";
            ApprovalTitle.Text = head + q.Question + count;
            QuestionText.Text = q.MultiSelect ? "Pick any, then Send." : "";
            QuestionText.Visibility = q.MultiSelect ? Visibility.Visible : Visibility.Collapsed;
            QuestionOptions.ItemsSource = q.Options.Select((o, i) => new OptionRow(i, o.Label, o.Description,
                string.IsNullOrWhiteSpace(o.Description) ? Visibility.Collapsed : Visibility.Visible,
                i < 4 ? KeyLabel(Hotkeys.Option1 + i) : "",
                _picked.Contains(i) ? OptionPickedBrush : OptionBrush)).ToList();
            AnswerPlaceholder.Visibility = AnswerBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        ResizeIfExpanded();
    }

    private string KeyLabel(int id) =>
        _hotkeys?.Failed.Contains(id) == true ? $"{Hotkeys.Keys[id].Label} (taken)" : Hotkeys.Keys[id].Label;

    /// <summary>Approve / reject / option keys only exist while something is waiting, so they never steal keys otherwise.</summary>
    private void UpdateHotkeys()
    {
        if (_hotkeys == null) return;
        var ids = new List<int> { Hotkeys.Jump };
        if (_currentRequest is { } req)
        {
            ids.AddRange([Hotkeys.Reject, Hotkeys.Terminal]);
            if (!req.IsQuestion) ids.Add(Hotkeys.Approve);
            else
            {
                var q = req.Questions[Math.Min(_questionIndex, req.Questions.Count - 1)];
                ids.AddRange(Enumerable.Range(0, Math.Min(4, q.Options.Count)).Select(i => Hotkeys.Option1 + i));
            }
        }
        _hotkeys.Set(ids);
    }

    private void OnHotkey(int id)
    {
        var req = _currentRequest;
        switch (id)
        {
            case Hotkeys.Jump:
                JumpTo(req?.SessionId ?? _claudeRowSession?.Id);
                break;
            case Hotkeys.Approve when req is { IsQuestion: false }:
                Resolve("allow");
                break;
            case Hotkeys.Reject when req != null:
                Resolve("deny");
                break;
            case Hotkeys.Terminal when req != null:
                PassToEditor();
                break;
            case >= Hotkeys.Option1 and < Hotkeys.Option1 + 4 when req is { IsQuestion: true }:
                PickOption(id - Hotkeys.Option1);
                break;
        }
    }

    private void Approve_Click(object sender, RoutedEventArgs e) => Resolve("allow");
    private void Reject_Click(object sender, RoutedEventArgs e) => Resolve("deny");
    private void Pass_Click(object sender, RoutedEventArgs e) => PassToEditor();

    /// <summary>Hand the request back to the Cursor / terminal dialog and bring that window up.</summary>
    private void PassToEditor()
    {
        var sid = _currentRequest?.SessionId;
        if (Resolve("pass")) JumpTo(sid);
    }

    /// <summary>The one path every button and hotkey goes through: write the response the hook is polling for.</summary>
    private bool Resolve(string decision, Dictionary<string, string>? answers = null)
    {
        var req = _currentRequest;
        if (req == null) return false;
        if (!ClaudeRequestQueue.Respond(req.Id, decision, answers))
        {
            ShowApprovalStatus("Couldn't write the answer. Use the dialog in Cursor / the terminal.");
            return false;
        }
        _answeredIds.Add(req.Id);
        _pendingRequests.RemoveAll(r => r.Id == req.Id);
        _currentRequest = _pendingRequests.FirstOrDefault();
        ResetQuestion();
        RenderApproval();
        LoadClaude();
        return true;
    }

    private void ShowApprovalStatus(string text)
    {
        ApprovalStatus.Text = text;
        ApprovalStatus.Visibility = Visibility.Visible;
        ClaudeHint.Text = text;
        ClaudeHint.Visibility = Visibility.Visible;
        ResizeIfExpanded();
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is int i) PickOption(i);
    }

    private ClaudeQuestion? CurrentQuestion =>
        _currentRequest is { IsQuestion: true } r ? r.Questions[Math.Min(_questionIndex, r.Questions.Count - 1)] : null;

    private void PickOption(int i)
    {
        var q = CurrentQuestion;
        if (q == null || i < 0 || i >= q.Options.Count) return;
        if (q.MultiSelect)
        {
            if (!_picked.Remove(i)) _picked.Add(i);
            RenderApproval();
            return;
        }
        AnswerCurrent(q.Options[i].Label);
    }

    private void SendAnswer_Click(object sender, RoutedEventArgs e) => SendTypedAnswer();

    private void SendTypedAnswer()
    {
        var q = CurrentQuestion;
        if (q == null) return;
        var parts = _picked.OrderBy(x => x).Where(x => x < q.Options.Count).Select(x => q.Options[x].Label).ToList();
        if (AnswerBox.Text.Trim() is { Length: > 0 } typed) parts.Add(typed);
        if (parts.Count == 0) return;
        AnswerCurrent(string.Join(", ", parts));
    }

    /// <summary>Record this question's answer; after the last one, send them all (AskUserQuestion "answers").</summary>
    private void AnswerCurrent(string answer)
    {
        var req = _currentRequest;
        var q = CurrentQuestion;
        if (req == null || q == null) return;
        _answers[q.Question] = answer;
        if (_questionIndex + 1 < req.Questions.Count)
        {
            _questionIndex++;
            _picked.Clear();
            AnswerBox.Text = "";
            RenderApproval();
            return;
        }
        var answers = _answers;
        Resolve("allow", answers);
    }

    private void AnswerBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // The notch never takes focus (WS_EX_NOACTIVATE), so typing needs it to, just for this box.
        AllowActivation(true);
        Activate();
        AnswerBox.Focus();
    }

    private void AnswerBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SendTypedAnswer();
            e.Handled = true;
        }
    }

    // ---------- Music ----------

    private void ShowMedia(MediaInfo info)
    {
        TrackTitle.Text = info.Title;
        Artist.Text = info.Artist;
        _lastMedia = info;
        UpdateCompact();
        PlayButton.Content = info.IsPlaying ? "" : "";

        var art = LoadArt(info.Art);
        Art.Source = art;
        CompactArt.Source = art;
    }

    private static BitmapImage? LoadArt(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 112;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch (Exception)
        {
            return null; // Some apps hand over thumbnails WPF can't decode.
        }
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e) => await _media.TogglePlayPauseAsync();
    private async void Next_Click(object sender, RoutedEventArgs e) => await _media.NextAsync();
    private async void Prev_Click(object sender, RoutedEventArgs e) => await _media.PreviousAsync();

    // ---------- Pomodoro ----------

    private void Start_Click(object sender, RoutedEventArgs e) => _pomodoro.StartOrPause();
    private void Skip_Click(object sender, RoutedEventArgs e) => _pomodoro.Skip();
    private void Reset_Click(object sender, RoutedEventArgs e) => _pomodoro.Reset();

    private void UpdateTimerUi()
    {
        var r = _pomodoro.Remaining < TimeSpan.Zero ? TimeSpan.Zero : _pomodoro.Remaining;
        // Round up so the display hits 0:00 exactly when the phase ends, not a second early.
        int totalSeconds = (int)Math.Ceiling(r.TotalSeconds);
        string time = $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";

        TimerText.Text = time;
        ModeText.Text = !_pomodoro.IsBreak ? "FOCUS" : _pomodoro.IsLongBreak ? "LONG BREAK" : "BREAK";
        ModeText.Foreground = _pomodoro.IsBreak ? BreakBrush : FocusBrush;
        RoundText.Text = $"Round {_pomodoro.Round} of {Pomodoro.RoundsPerSet}";
        StartButton.Content = _pomodoro.IsRunning ? "Pause" : _pomodoro.IsMidPhase ? "Resume" : "Start";

        CompactTimer.Text = time;
        CompactTimer.Foreground = _pomodoro.IsBreak ? BreakBrush : FocusBrush;
        CompactTimer.Visibility = _pomodoro.IsMidPhase ? Visibility.Visible : Visibility.Collapsed;
    }

    private static readonly System.Windows.Media.Brush FocusBrush = Frozen("#FFD60A"); // house accent (DESIGN.md): focus is yellow, orange only means "needs you"
    private static readonly System.Windows.Media.Brush BreakBrush = Frozen("#4CD964");
    private static readonly System.Windows.Media.Brush CurrentStepBrush = Frozen("#F4F6FA");
    private static readonly System.Windows.Media.Brush LaterStepBrush = Frozen("#D7DBE2");

    private static System.Windows.Media.Brush Frozen(string hex)
    {
        var b = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    private void OnPhaseEnded(bool wasBreak)
    {
        SystemSounds.Exclamation.Play();
        // Pop the notch open so the switch is visible, then tuck it away.
        if (_minimized) return; // Hidden means hidden; the sound still plays.
        _peekUntil = DateTime.UtcNow.AddSeconds(4);
        if (!_expanded) SelectTab(MainTab.Now, remember: false);
        SetExpanded(true);
    }

    // ---------- Menu ----------

    private void StartupItem_Click(object sender, RoutedEventArgs e)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (StartupItem.IsChecked)
            key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
        else
            key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string path
            && string.Equals(path.Trim('"'), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        ClaudeRequestQueue.Retire(); // Waiting hooks fall back to the dialog right away.
        Application.Current.Shutdown();
    }

    // ---------- Win32: keep it out of Alt+Tab and don't steal focus on click ----------

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    /// <summary>Let the notch take keyboard focus (only while typing an answer), or go back to never activating.</summary>
    private void AllowActivation(bool allow)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        long next = allow ? style & ~(long)WS_EX_NOACTIVATE : style | WS_EX_NOACTIVATE;
        if (next != style) SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(next));
    }

    private void HideFromAltTab()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }
}
