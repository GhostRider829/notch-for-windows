using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Notch;

/// <summary>Tools tab row: push-to-talk dictation, keep-awake, file shelf + converter, per-app volume.</summary>
public partial class MainWindow
{
    private readonly NotchSettings _settings = NotchSettings.Load();

    // ---------- Panels ----------

    private enum ToolPanel { None, Mixer, Shelf }
    private ToolPanel _panel = ToolPanel.None;

    private static readonly System.Windows.Media.Brush TabOnBrush = Frozen("#F4F6FA");
    private static readonly System.Windows.Media.Brush TabOffBrush = Frozen("#AEB3BC");
    private static readonly System.Windows.Media.Brush ListeningBrush = Frozen("#FF453A");
    private static readonly System.Windows.Media.Brush ErrorBrush = Frozen("#FF453A");
    private static readonly System.Windows.Media.Brush OkBrush = Frozen("#4CD964");
    private static readonly System.Windows.Media.Brush MutedBrush = Frozen("#8E8E93");

    private void InitTools()
    {
        // Lid guard first: if the last run died with the lid on "Do nothing", put his setting back before anything else.
        _lid = new LidGuard(SelfTest.Active ? new FakeLidPower() : new RealLidPower(), _settings);
        if (!SelfTest.Active) LidGuard.Current = _lid;
        if (_lid.RecoverStale()) _lidRecovered = true;
        SelectTab(SavedTab, remember: false);

        _mixerPoll.Tick += (_, _) => RefreshMixer();
        _redrawDebounce.Tick += (_, _) => { _redrawDebounce.Stop(); Redraw(); };
        ShelfList.ItemsSource = _shelfRows;
        MixerList.ItemsSource = _mixerRows;
        foreach (var f in _shelf.Files) _shelfRows.Add(new ShelfRow(f));
        UpdateShelfUi();
        UpdateAwakeUi();

        // No speech model = no keyboard hook at all.
        if (_settings.Dictation && !SelfTest.Active && Whisper.IsInstalled(out _))
        {
            try
            {
                _dictation = new Dictation();
                _dictation.Changed += (phase, text) => Dispatcher.BeginInvoke(() => OnDictation(phase, text));
                if (_dictation.HookError is { } err) DictationHint.Text = err;
            }
            catch (Exception ex)
            {
                DictationHint.Text = $"Dictation off: {ex.Message}";
            }
        }
        else DictationHint.Text = "Dictation off";
        if (!Whisper.IsInstalled(out _)) DictationHint.Text = "Dictation: see README";
    }

    private void DisposeTools()
    {
        _dictation?.Dispose();
        KeepAwake.Set(false);
        _lid?.Restore();
    }

    // ---------- Top tab bar: one panel at a time ----------

    internal enum MainTab { Now, Claude, Tools }
    private MainTab _tab = MainTab.Now;

    private static readonly System.Windows.Media.Brush NavOnBackground = Frozen("#26FFFFFF");
    private static readonly System.Windows.Media.Brush NavOffBrush = Frozen("#8E8E93");

    private MainTab SavedTab => Enum.TryParse<MainTab>(_settings.Tab, out var t) ? t : MainTab.Now;
    internal MainTab CurrentTab => _tab;

    /// <summary>remember = a click: saved to settings.json. Peeks and file drags switch without saving.</summary>
    internal void SelectTab(MainTab tab, bool remember)
    {
        _tab = tab;
        NowPanel.Visibility = tab == MainTab.Now ? Visibility.Visible : Visibility.Collapsed;
        ClaudePanel.Visibility = tab == MainTab.Claude ? Visibility.Visible : Visibility.Collapsed;
        ToolsPanel.Visibility = tab == MainTab.Tools ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (button, t) in new[] { (NowTab, MainTab.Now), (ClaudeTab, MainTab.Claude), (ToolsTab, MainTab.Tools) })
        {
            button.Background = t == tab ? NavOnBackground : System.Windows.Media.Brushes.Transparent;
            button.Foreground = t == tab ? TabOnBrush : NavOffBrush;
        }
        if (remember && _settings.Tab != tab.ToString())
        {
            _settings.Tab = tab.ToString();
            _settings.Save();
        }
        OnToolsExpanded(_expanded);
        ResizeIfExpanded();
    }

    private void NowTab_Click(object sender, RoutedEventArgs e) => SelectTab(MainTab.Now, remember: true);
    private void ClaudeTab_Click(object sender, RoutedEventArgs e) => SelectTab(MainTab.Claude, remember: true);
    private void ToolsTab_Click(object sender, RoutedEventArgs e) => SelectTab(MainTab.Tools, remember: true);

    private void ShowPanel(ToolPanel panel)
    {
        _panel = _panel == panel ? ToolPanel.None : panel;
        MixerPanel.Visibility = _panel == ToolPanel.Mixer ? Visibility.Visible : Visibility.Collapsed;
        ShelfPanel.Visibility = _panel == ToolPanel.Shelf ? Visibility.Visible : Visibility.Collapsed;
        MixerTab.Foreground = _panel == ToolPanel.Mixer ? TabOnBrush : TabOffBrush;
        ShelfTab.Foreground = _panel == ToolPanel.Shelf ? TabOnBrush : TabOffBrush;
        if (_panel == ToolPanel.Mixer)
        {
            RefreshMixer();
            _mixerPoll.Start();
        }
        else _mixerPoll.Stop();
        ResizeIfExpanded();
    }

    private void MixerTab_Click(object sender, RoutedEventArgs e) => ShowPanel(ToolPanel.Mixer);
    private void ShelfTab_Click(object sender, RoutedEventArgs e) => ShowPanel(ToolPanel.Shelf);

    /// <summary>Closing the notch (or leaving the Tools tab) stops the mixer poll; the panel choice itself is kept.</summary>
    private void OnToolsExpanded(bool expanded)
    {
        if (expanded && _tab == MainTab.Tools && _panel == ToolPanel.Mixer)
        {
            RefreshMixer();
            _mixerPoll.Start();
        }
        else _mixerPoll.Stop();
    }

    // ---------- Keep awake while Claude works ----------

    /// <summary>busy = working / needs you / request pending (idle-sleep block). working = a session is actually working (lid).</summary>
    private void UpdateKeepAwake(bool claudeBusy, bool claudeWorking)
    {
        _claudeBusy = claudeBusy;
        _claudeWorking = claudeWorking;
        KeepAwake.Set(_settings.KeepAwake && claudeBusy);
        _lid?.Update(_settings.KeepAwake && KeepAwake.Holding && _settings.LidAwake && claudeWorking);
        UpdateAwakeUi();
    }

    private bool _claudeBusy, _claudeWorking;
    private LidGuard? _lid;
    private bool _lidRecovered;

    private void UpdateAwakeUi()
    {
        AwakeText.Text = !_settings.KeepAwake ? "Awake off" : KeepAwake.Holding ? "Awake on" : "Awake auto";
        var brush = !_settings.KeepAwake ? MutedBrush : KeepAwake.Holding ? WorkingBrush : TabOffBrush;
        AwakeText.Foreground = AwakeIcon.Foreground = brush;
        bool lidLive = _lid?.Active == true;
        LidBadge.Visibility = ToolsTabDot.Visibility = lidLive ? Visibility.Visible : Visibility.Collapsed;
        string lid = _lid?.Error is { } err ? "\n" + err
            : lidLive ? "\nLid close is set to Do nothing until the work stops, so you can close the lid."
            : _lid?.BatteryBlocked == true ? $"\nLid close still sleeps: on battery under {LidGuard.MinBatteryPercent}%."
            : !_settings.LidAwake ? "\nLid option is off (right-click the notch to turn it on)."
            : _lidRecovered ? "\nRestored your lid setting from a run that didn't exit cleanly."
            : "";
        AwakeTab.ToolTip = (!_settings.KeepAwake
            ? "Keep-awake is off: the PC can sleep while Claude works. Click to turn it on."
            : KeepAwake.Holding
                ? "Holding the PC awake: a Claude session is working or waiting on you. Click to turn off."
                : "Keeps the PC awake whenever a Claude session is working or waiting on you. Click to turn off.") + lid;
    }

    private void AwakeTab_Click(object sender, RoutedEventArgs e)
    {
        _settings.KeepAwake = !_settings.KeepAwake;
        _settings.Save();
        UpdateKeepAwake(_claudeBusy, _claudeWorking);
    }

    private void LidItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.LidAwake = LidItem.IsChecked;
        _settings.Save();
        UpdateKeepAwake(_claudeBusy, _claudeWorking);
    }

    /// <summary>Battery level changes don't come through the Claude hooks; re-check on power status changes.</summary>
    private void OnPowerStatusChanged() => UpdateKeepAwake(_claudeBusy, _claudeWorking);

    /// <summary>QA: the lid guard and Awake state, for --test-tabs and the live UIA checks.</summary>
    internal LidGuard? LidForTest => _lid;

    // ---------- Push-to-talk dictation ----------

    private Dictation? _dictation;
    private Dictation.Phase _dictationPhase = Dictation.Phase.Idle;
    private string _dictationNote = "";
    private DateTime _dictationNoteUntil = DateTime.MinValue;

    private void OnDictation(Dictation.Phase phase, string text)
    {
        _dictationPhase = phase;
        _dictationNote = text;
        _dictationNoteUntil = phase == Dictation.Phase.Idle && text.Length > 0 ? DateTime.UtcNow.AddSeconds(3) : DateTime.MinValue;
        if (_dictationNoteUntil > DateTime.MinValue)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.1) };
            t.Tick += (_, _) => { t.Stop(); UpdateCompact(); };
            t.Start();
        }

        bool on = phase != Dictation.Phase.Idle;
        DictationBadge.Foreground = phase == Dictation.Phase.Listening ? ListeningBrush : NeedsYouBrush;
        DictationIcon.Foreground = on ? DictationBadge.Foreground : MutedBrush;
        // Hidden notch: the little tab shows it instead (back to the Claude tint afterwards).
        ShowButton.Foreground = on ? DictationBadge.Foreground
            : ClaudeDot.Visibility == Visibility.Visible ? ClaudeDot.Fill : HiddenTabBrush;
        if (phase == Dictation.Phase.Listening)
        {
            var pulse = new DoubleAnimation(1, 0.3, TimeSpan.FromMilliseconds(600))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Timeline.SetDesiredFrameRate(pulse, 20);
            DictationBadge.BeginAnimation(OpacityProperty, pulse);
        }
        else
        {
            DictationBadge.BeginAnimation(OpacityProperty, null);
            DictationBadge.Opacity = 1;
        }
        UpdateCompact();
    }

    /// <summary>The collapsed pill text while dictating (or for 3 s after an error), else null.</summary>
    private string? DictationCompactText =>
        _dictationPhase != Dictation.Phase.Idle ? _dictationNote
        : DateTime.UtcNow < _dictationNoteUntil ? _dictationNote : null;

    // ---------- Shelf + converter ----------

    private readonly Shelf _shelf = Shelf.Load();
    private readonly ObservableCollection<ShelfRow> _shelfRows = [];
    private Point _dragStart;
    private bool _draggingOut;

    public sealed record TargetButton(ShelfRow Row, string Format)
    {
        public string Label => Format.ToUpperInvariant();
        public string Tip => $"Convert to .{Format} (saved next to the original)";
    }

    public sealed class ShelfRow : INotifyPropertyChanged
    {
        public string Path { get; }
        public string Name => System.IO.Path.GetFileName(Path);
        public List<TargetButton> Targets { get; }
        public string Glyph { get; }
        private string _status = "";
        private System.Windows.Media.Brush _statusBrush = Frozen("#8E8E93");

        public ShelfRow(string path)
        {
            Path = path;
            Targets = Directory.Exists(path) ? [] : Converter.Targets(path).Select(f => new TargetButton(this, f)).ToList();
            string ext = System.IO.Path.GetExtension(path);
            Glyph = Directory.Exists(path) ? ""
                : Converter.Images.Contains(ext) || Converter.Heic.Contains(ext) ? ""
                : Converter.Videos.Contains(ext) ? ""
                : "";
        }

        public string Status { get => _status; set { _status = value; Raise(nameof(Status)); Raise(nameof(StatusVisibility)); } }
        public System.Windows.Media.Brush StatusBrush { get => _statusBrush; set { _statusBrush = value; Raise(nameof(StatusBrush)); } }
        public Visibility StatusVisibility => _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }

    private static string[]? DroppedFiles(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;

    private void Pill_DragEnter(object sender, DragEventArgs e)
    {
        Pill_DragOver(sender, e);
        if (DroppedFiles(e) == null || _draggingOut || _minimized) return;
        _lastHover = DateTime.UtcNow;
        SetExpanded(true);
        if (!HasPending) OpenShelfForDrop();
    }

    /// <summary>A file dragged onto the notch jumps to Tools > Shelf (not saved as the last tab).</summary>
    private void OpenShelfForDrop()
    {
        if (_tab != MainTab.Tools) SelectTab(MainTab.Tools, remember: false);
        if (_panel != ToolPanel.Shelf) ShowPanel(ToolPanel.Shelf);
    }

    private void Pill_DragOver(object sender, DragEventArgs e)
    {
        // Dropping our own shelf item back on the notch is a no-op.
        e.Effects = DroppedFiles(e) != null && !_draggingOut ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        _lastHover = DateTime.UtcNow;
    }

    private void Pill_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggingOut || DroppedFiles(e) is not { Length: > 0 } files) return;
        AddToShelf(files);
        if (!HasPending) OpenShelfForDrop();
    }

    private void AddToShelf(IEnumerable<string> files)
    {
        var list = files.ToList();
        _shelf.Add(list);
        foreach (var f in list)
        {
            var old = _shelfRows.FirstOrDefault(r => string.Equals(r.Path, f, StringComparison.OrdinalIgnoreCase));
            if (old != null) _shelfRows.Remove(old);
            if (File.Exists(f) || Directory.Exists(f)) _shelfRows.Insert(0, new ShelfRow(f));
        }
        UpdateShelfUi();
    }

    private void UpdateShelfUi()
    {
        ShelfTabText.Text = _shelfRows.Count > 0 ? $"Shelf · {_shelfRows.Count}" : "Shelf";
        ShelfClearButton.Visibility = _shelfRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShelfHint.Text = _shelfRows.Count > 0
            ? "Drag a file out into any app."
            : Converter.Soffice != null
                ? "Drop files on the notch: images, videos and Office docs convert here."
                : "Drop files on the notch: images and videos convert here.";
        ResizeIfExpanded();
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TargetButton t) return;
        var row = t.Row;
        row.Status = $"Converting to {t.Label}…";
        row.StatusBrush = MutedBrush;
        try
        {
            var output = await Converter.ConvertAsync(row.Path, t.Format);
            row.Status = $"Saved {System.IO.Path.GetFileName(output)}";
            row.StatusBrush = OkBrush;
            AddToShelf([output]); // The new file goes on top, ready to drag out.
        }
        catch (Exception ex)
        {
            row.Status = ex.Message;
            row.StatusBrush = ErrorBrush;
        }
        ResizeIfExpanded();
    }

    private void ShelfRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        _shelf.Remove(path);
        var row = _shelfRows.FirstOrDefault(r => r.Path == path);
        if (row != null) _shelfRows.Remove(row);
        UpdateShelfUi();
    }

    private void ShelfClear_Click(object sender, RoutedEventArgs e)
    {
        _shelf.Clear();
        _shelfRows.Clear();
        UpdateShelfUi();
    }

    private void ShelfItem_MouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(this);

    private void ShelfItem_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggingOut) return;
        if (e.OriginalSource is DependencyObject d && FindParent<System.Windows.Controls.Button>(d) != null) return;
        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5) return;
        if ((sender as FrameworkElement)?.Tag is not string path || !(File.Exists(path) || Directory.Exists(path))) return;

        _draggingOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, new[] { path });
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        finally
        {
            _draggingOut = false;
            _lastHover = DateTime.UtcNow;
        }
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (var cur = d; cur != null; cur = System.Windows.Media.VisualTreeHelper.GetParent(cur))
            if (cur is T hit) return hit;
        return null;
    }

    // ---------- Volume mixer ----------

    private readonly ObservableCollection<MixerRow> _mixerRows = [];
    private readonly DispatcherTimer _mixerPoll = new() { Interval = TimeSpan.FromSeconds(1.5) };

    public sealed class MixerRow : INotifyPropertyChanged
    {
        public string Key { get; }
        public string Name { get; }
        private double _percent;
        private DateTime _touched = DateTime.MinValue;

        public MixerRow(string key, string name, double percent)
        {
            Key = key;
            Name = name;
            _percent = percent;
        }

        /// <summary>Set by the slider: pushes the volume to Windows.</summary>
        public double Percent
        {
            get => _percent;
            set
            {
                _percent = Math.Round(value);
                _touched = DateTime.UtcNow;
                try { VolumeMixer.SetVolume(Key, (float)(_percent / 100)); } catch (Exception) { }
                Raise(nameof(Percent));
                Raise(nameof(Label));
            }
        }

        public string Label => $"{_percent:0}%";

        /// <summary>From the poll: follow changes made elsewhere, unless you're dragging this one.</summary>
        public void Sync(double percent)
        {
            if (DateTime.UtcNow - _touched < TimeSpan.FromSeconds(1.5) || Math.Abs(percent - _percent) < 0.5) return;
            _percent = percent;
            Raise(nameof(Percent));
            Raise(nameof(Label));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }

    private void RefreshMixer()
    {
        List<VolumeMixer.App> apps;
        try
        {
            apps = VolumeMixer.List();
        }
        catch (Exception ex)
        {
            _mixerRows.Clear();
            MixerEmpty.Text = $"Can't read audio sessions: {ex.Message}";
            MixerEmpty.Visibility = Visibility.Visible;
            return;
        }

        // Update in place so a slider being dragged isn't rebuilt under the cursor.
        foreach (var gone in _mixerRows.Where(r => apps.All(a => a.Key != r.Key)).ToList()) _mixerRows.Remove(gone);
        foreach (var a in apps)
        {
            var row = _mixerRows.FirstOrDefault(r => r.Key == a.Key);
            if (row == null) _mixerRows.Add(new MixerRow(a.Key, a.Name, Math.Round(a.Volume * 100)));
            else row.Sync(Math.Round(a.Volume * 100));
        }
        MixerEmpty.Text = "Nothing is playing audio.";
        MixerEmpty.Visibility = _mixerRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResizeIfExpanded();
    }

    // ---------- QA: offscreen renders of each state (no hover, no window shown) ----------

    /// <summary>Renders the pill in the given state to a PNG. Only used by Notch.exe --test-render.</summary>
    internal void RenderForTest(string state, string pngPath, IEnumerable<string> shelfFiles)
    {
        _shelfRows.Clear();
        foreach (var f in shelfFiles) _shelfRows.Add(new ShelfRow(f));
        if (_shelfRows.Count > 1)
        {
            _shelfRows[0].Status = $"Saved {_shelfRows[0].Name}";
            _shelfRows[0].StatusBrush = OkBrush;
        }
        UpdateShelfUi();

        bool isNow = state == "now" || state.StartsWith("now-"), isClaude = state == "claude" || state.StartsWith("claude-");
        bool expanded = state is "mixer" or "shelf" or "tools" or "approval" or "lid" || isNow || isClaude;
        if (state is "mixer" or "shelf" or "tools" or "lid") SelectTab(MainTab.Tools, remember: false);
        if (isNow)
        {
            LoadSession(); // Read-only: shows the real checklist from ~/.notch/session.json.
            SelectTab(MainTab.Now, remember: false);
        }
        if (isClaude)
        {
            LoadClaude(); // Real ~/.notch/claude-state.json (first load only seeds toasts, so it's silent).
            SelectTab(MainTab.Claude, remember: false);
        }
        ApplyFeedStateForTest(state); // Calendar line + usage row from fixtures (MainWindow.Feeds.cs).
        if (state == "mixer") ShowPanel(ToolPanel.Mixer);
        if (state == "shelf") ShowPanel(ToolPanel.Shelf);
        if (state == "lid") LidBadge.Visibility = ToolsTabDot.Visibility = Visibility.Visible;
        if (state == "approval") ShowFakeRequestForTest();
        if (state == "listening") OnDictation(Dictation.Phase.Listening, "Listening…");
        if (state == "transcribing") OnDictation(Dictation.Phase.Transcribing, "Transcribing…");
        _mixerPoll.Stop();
        RenderCurrent(pngPath, expanded);
    }

    /// <summary>Lays the pill out at its final size (no animation) and renders it to a PNG.</summary>
    internal void RenderCurrent(string pngPath, bool expanded)
    {
        ApprovalView.Opacity = expanded ? 1 : 0;
        Pill.BeginAnimation(WidthProperty, null);
        Pill.BeginAnimation(HeightProperty, null);
        Expanded.Opacity = expanded ? 1 : 0;
        Compact.Opacity = expanded ? 0 : 1;
        DictationBadge.BeginAnimation(OpacityProperty, null);
        Pill.Width = expanded ? ExpandedWidth : CurrentCompactWidth;
        Pill.CornerRadius = expanded ? new CornerRadius(0, 0, 26, 26) : new CornerRadius(0, 0, 16, 16);
        Pill.Height = expanded ? MeasureExpandedHeight() : CompactHeight;
        Pill.Measure(new Size(Pill.Width, Pill.Height));
        Pill.Arrange(new Rect(0, 0, Pill.Width, Pill.Height));
        Pill.UpdateLayout();

        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(Pill.Width * 1.5), (int)Math.Ceiling(Pill.Height * 1.5), 144, 144, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(Pill);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(pngPath);
        enc.Save(fs);
    }

    /// <summary>QA: a pending tool approval exactly as notch-permission.py writes it, minus the file and the hook.</summary>
    internal void ShowFakeRequestForTest()
    {
        var req = new PendingRequest
        {
            Id = "selftest", Name = "notch", Tool = "Bash", Kind = "tool",
            Title = "Bash: dotnet build -c Release", Detail = "dotnet build -c Release",
        };
        _pendingRequests = [req];
        _currentRequest = req;
        RenderApproval();
    }

    internal void SetClaudeForTest(bool busy, bool working) => UpdateKeepAwake(busy, working);

    internal void CollapseForTest()
    {
        _expanded = true;
        SetExpanded(false);
    }

    internal void ClearFakeRequestForTest()
    {
        _pendingRequests = [];
        _currentRequest = null;
        RenderApproval();
    }

    /// <summary>QA: which top-level views are visible right now.</summary>
    internal string VisibilityReport() =>
        $"tab={_tab} Expanded={Expanded.Visibility} Approval={ApprovalView.Visibility} " +
        $"Now={NowPanel.Visibility} Claude={ClaudePanel.Visibility} Tools={ToolsPanel.Visibility} " +
        $"NowTabBg={(NowTab.Background as System.Windows.Media.SolidColorBrush)?.Color} " +
        $"ClaudeTabBg={(ClaudeTab.Background as System.Windows.Media.SolidColorBrush)?.Color} " +
        $"ToolsTabBg={(ToolsTab.Background as System.Windows.Media.SolidColorBrush)?.Color}";

    // ---------- Blank-window backstop: repaint after wake / settings broadcasts ----------

    private readonly DispatcherTimer _redrawDebounce = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private IntPtr _displayNotify;

    private const int WM_SETTINGCHANGE = 0x1A, WM_DISPLAYCHANGE = 0x7E, WM_POWERBROADCAST = 0x218,
        WM_THEMECHANGED = 0x31A, WM_DWMCOMPOSITIONCHANGED = 0x31E, WM_DPICHANGED = 0x2E0;
    private const int PBT_APMRESUMEAUTOMATIC = 0x12, PBT_POWERSETTINGCHANGE = 0x8013;
    private static Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING { public Guid PowerSetting; public uint DataLength; public uint Data; }

    /// <summary>
    /// Modern Standby (S0) wakes don't always raise PowerModeChanged, and a WM_SETTINGCHANGE broadcast can leave the
    /// layered window's last frame dropped by DWM. Nothing in a collapsed pill invalidates, so WPF never re-pushes it
    /// and the notch stays blank until unlock. Catch those messages here and run the same Redraw.
    /// </summary>
    private void HookRedrawMessages(HwndSource source)
    {
        source.AddHook(RedrawWndProc);
        _displayNotify = RegisterPowerSettingNotification(source.Handle, ref GUID_CONSOLE_DISPLAY_STATE, 0);
    }

    private IntPtr RedrawWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_SETTINGCHANGE or WM_DISPLAYCHANGE or WM_THEMECHANGED or WM_DWMCOMPOSITIONCHANGED or WM_DPICHANGED:
                ScheduleRedraw();
                break;
            case WM_POWERBROADCAST when wParam.ToInt32() == PBT_APMRESUMEAUTOMATIC:
                ScheduleRedraw();
                break;
            case WM_POWERBROADCAST when wParam.ToInt32() == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero:
                var s = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                if (s.PowerSetting == GUID_CONSOLE_DISPLAY_STATE && s.Data == 1) ScheduleRedraw(); // 1 = display on
                break;
        }
        return IntPtr.Zero;
    }

    private void ScheduleRedraw()
    {
        if (_draggingOut) return;
        _redrawDebounce.Stop();
        _redrawDebounce.Start();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);
}
