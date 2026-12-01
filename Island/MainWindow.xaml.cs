using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.Controls;
using Island.Services;
using Microsoft.Win32;

namespace Island;

public partial class MainWindow : Window
{
    enum Kind { Idle, Music, Focus, Event, Call, Game, Toast, AgentWork, AgentWait }

    AgentSession? _agent; // headline agent session for the pill
    readonly DispatcherTimer _alertAuto = new();

    readonly DispatcherTimer _lyricTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    int _pillLyric = int.MinValue;
    bool _lyricPill, _gaming;
    double _gameCpu, _gameGpu;

    /// <summary>Something that pops out of the island and waits for you (a reminder, a finished timer).</summary>
    sealed record Alert(string Kicker, string Title, string Glyph, Brush Color, (string label, Action act, bool primary)[] Actions)
    {
        public double AutoClose { get; init; }      // seconds; 0 = waits for you
        public ImageSource? Icon { get; init; }     // app icon instead of the glyph
        public bool Chime { get; init; } = true;
        public string Body { get; init; } = "";
        public Action? OnClick { get; init; }       // clicking the card itself
        public string Meta { get; init; } = "";     // faint text after the app name ("now", "6:30 PM")
        public Badge Badge { get; init; }           // status mark on the right
    }

    enum Badge { None, Done, Attention }

    readonly Hub _hub;
    readonly System.Collections.Generic.Queue<Alert> _alerts = new();
    Alert? _alert;
    bool _ready;
    CalEvent? _soonEvent;
    int _ticks;

    readonly MediaService _media;
    readonly AudioService _audio;
    readonly Settings _settings;

    bool _expanded;
    Kind _kind = Kind.Idle;

    readonly DispatcherTimer _hoverIn = new() { Interval = TimeSpan.FromMilliseconds(90) };
    readonly DispatcherTimer _hoverOut = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(1800) };
    readonly DispatcherTimer _shrink = new() { Interval = TimeSpan.FromMilliseconds(650) };

    // A transparent WPF window repaints all of its pixels every animation frame,
    // so while closed the window is only a thin strip around the pill.
    double Scale => Math.Clamp(_settings.Scale, 0.8, 1.3);
    double CompactWindowHeight => Math.Ceiling(58 * Scale);
    double ExpandedWindowHeight => Math.Ceiling(340 * Scale);
    object? _lastArt;

    string? _toastText;
    Brush _toastBrush = Brushes.White;
    bool _micInUse;
    string _micApp = "";
    DateTime _callStart;
    readonly MicMonitor _mic = new();
    Brush? _eqBrush;
    Color _eqColor;

    readonly Rectangle[] _bars = new Rectangle[5];
    readonly double[] _barLevel = new double[5], _barJitter = { 1, 1, 1, 1, 1 };
    static readonly double[] BarShape = { 0.55, 0.82, 1.0, 0.78, 0.58 };
    readonly DispatcherTimer _eqTimer = new() { Interval = TimeSpan.FromMilliseconds(50) }; // 20 fps
    double _loud, _gainRef = 0.12;
    int _eqFrame;
    const double BarW = 3.5, BarMax = 18;
    bool _eqRunning;

    double _fromW, _fromH, _fromR, _toW, _toH, _toR, _curR;

    static readonly Brush Red = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)));
    static readonly Brush Green = Frozen(new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58)));

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public static readonly DependencyProperty MorphProperty = DependencyProperty.Register(
        nameof(Morph), typeof(double), typeof(MainWindow),
        new PropertyMetadata(0.0, (d, _) => ((MainWindow)d).OnMorph()));

    public double Morph
    {
        get => (double)GetValue(MorphProperty);
        set => SetValue(MorphProperty, value);
    }

    readonly ClipboardService _clip;
    readonly ShelfService _shelf;
    IntPtr _hwnd, _prevForeground;
    bool _keyboard; // island currently accepts typing (search box)

    public MainWindow(Hub hub)
    {
        InitializeComponent();
        _hub = hub;
        _media = hub.Media;
        _audio = hub.Audio;
        _settings = hub.Settings;
        _clip = hub.Clipboard;
        _shelf = hub.Shelf;
        var brightness = hub.Brightness;
        var radios = hub.Radios;

        BuildEqualizer();
        var c = CompactTarget();
        ApplyShape(c.w, c.h, c.r);

        _hoverIn.Tick += (_, _) => { _hoverIn.Stop(); if (IslandBox.IsMouseOver) Expand(); };
        _hoverOut.Tick += (_, _) =>
        {
            _hoverOut.Stop();
            // Typing: stays open while there's unsent text (so nothing is lost); an empty box closes like normal.
            if (_keyboard && TypingSomething()) return;
            if (Mouse.Captured != null) { _hoverOut.Start(); return; } // still dragging a slider
            if (!CursorOverIsland()) Collapse();
        };
        _tick.Tick += (_, _) => OnTick();
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _toastText = null; UpdateCompact(); };
        _shrink.Tick += (_, _) => { _shrink.Stop(); if (!_expanded && _alert == null) Height = CompactWindowHeight; };
        Height = CompactWindowHeight;

        _media.Changed += () => Dispatcher.InvokeAsync(OnMediaChanged);
        _mic.Changed += () => Dispatcher.InvokeAsync(OnMicActivity);
        Closed += (_, _) => { _mic.Dispose(); _reserve.Dispose(); };
        _audio.OutputChanged += () => Dispatcher.InvokeAsync(ControlsPage.RefreshAudio);

        MusicPage.Bind(_media, hub.Lyrics, _settings, OnLyricsSwitched);
        ControlsPage.Bind(_audio, brightness, radios, ToggleMic);
        ShelfPage.Bind(_shelf, hub.Phone);
        hub.Lyrics.Changed += () => Dispatcher.InvokeAsync(() => { _pillLyric = int.MinValue; UpdateCompact(); });
        _lyricTimer.Tick += (_, _) => UpdatePillLyric();
        hub.Phone.FileReceived += path => Dispatcher.InvokeAsync(() =>
        {
            _shelf.Add(new[] { path });
            ShowToast("Got " + System.IO.Path.GetFileName(path), Blue);
        });
        hub.Phone.TextReceived += text => Dispatcher.InvokeAsync(() =>
        {
            for (int i = 0; i < 5; i++)
            {
                try { Clipboard.SetText(text); ShowToast("Phone text copied", Blue); return; }
                catch { System.Threading.Thread.Sleep(60); } // clipboard busy in another app
            }
            ShowToast("Couldn't copy phone text", Red);
        });
        ClipPage.Bind(_clip, RequestKeyboard, PasteIntoPreviousApp);
        WidgetsPage.Bind(hub);
        CalendarPage.Bind(hub.Calendar, hub.Reminders);
        RemindersPage.Bind(hub.Reminders);
        FocusPage.Bind(hub.Focus);
        AppsPage.Bind(hub.Apps, hub.Settings);
        ActivityPage.Bind(hub);
        ChatPage.Bind(hub.Chat);
        WebPage.Build();
        Deactivated += (_, _) => { if (_keyboard) Collapse(); };

        _alertAuto.Tick += (_, _) =>
        {
            _alertAuto.Stop();
            if (_alert is { AutoClose: > 0 }) { if (CursorOverIsland()) _alertAuto.Start(); else DismissAlert(); }
        };
        hub.Agents.Finished += s =>
        {
            if (!_settings.AgentStatus) return;
            QueueAlert(new Alert(s.Tool, $"Finished in {s.Project}", "", Green, Array.Empty<(string, Action, bool)>())
            { AutoClose = 6, Icon = AgentLogo(hub, s.Tool), Meta = "now", Badge = Badge.Done, Chime = false, OnClick = () => AppOpener.OpenAgent(s.Tool, hub) });
        };
        hub.Agents.NeedsYou += s =>
        {
            if (!_settings.AgentStatus) return;
            QueueAlert(new Alert(s.Tool, $"{s.Project} may need you", "", Orange, Array.Empty<(string, Action, bool)>())
            { AutoClose = 8, Icon = AgentLogo(hub, s.Tool), Meta = "now", Badge = Badge.Attention, Body = "It may be waiting for your permission.",
              OnClick = () => AppOpener.OpenAgent(s.Tool, hub) });
        };
        hub.Notifications.Arrived += n => Dispatcher.InvokeAsync(() => OnNotification(n));
        hub.Audio.MicsChanged += () => { UpdateCompact(); ControlsPage.RefreshMic(); ControlsPage.RefreshDevices(); };
        if (Environment.GetEnvironmentVariable("ISLAND_DEMO_ALERTS") == "1") DemoAlerts(hub);

        Host.Apps = hub.Apps;
        Host.RequestKeyboard = RequestKeyboard;
        Host.CloseIsland = Collapse;
        ArrangeTabs();
        ApplyTheme();
        hub.Focus.Finished += () => Dispatcher.InvokeAsync(OnFocusFinished);
        hub.Calendar.Changed += () => Dispatcher.InvokeAsync(UpdateCompact);
        _ready = true;

        Loaded += (_, _) => { Position(); OnTick(); _tick.Start(); _tuckTimer.Start(); };
        _tuckTimer.Tick += (_, _) => CheckTuck();
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.InvokeAsync(Position);
    }

    bool Notch => _settings.Shape == "notch";

    // ---------------- window setup ----------------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = _hwnd = new WindowInteropHelper(this).Handle;
        // Never steal focus, never show in Alt+Tab.
        long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        ex |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        if (!Native.AddClipboardFormatListener(hwnd)) App.Log("Could not start clipboard history listener");
        // Mic mute key: Ctrl+Alt+M, or Ctrl+Alt+Shift+M if another app already owns it.
        string label;
        if (Native.RegisterHotKey(hwnd, 1, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x4D))
            label = "Ctrl+Alt+M";
        else if (Native.RegisterHotKey(hwnd, 1, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_SHIFT | Native.MOD_NOREPEAT, 0x4D))
            label = "Ctrl+Alt+Shift+M";
        else
            label = "";
        App.Log(label.Length > 0 ? $"Mic mute key: {label}" : "No mic mute key available (both combos taken)");
        ControlsPage.SetHotkeyLabel(label);
        ApplyTheme(); // the blur needs the window handle
        MicBadge.ToolTip = label.Length > 0 ? $"Microphone muted ({label})" : "Microphone muted";
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == 1)
        {
            ToggleMic();
            handled = true;
        }
        else if (msg == Native.WM_CLIPBOARDUPDATE)
        {
            _clip.OnClipboardUpdate();
        }
        return IntPtr.Zero;
    }

    // ---------------- keyboard + paste ----------------

    void SetNoActivate(bool on)
    {
        long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        ex = on ? ex | Native.WS_EX_NOACTIVATE : ex & ~Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    /// <summary>Lets the island take keyboard focus (for the search box). Remembers the app you were in.</summary>
    void RequestKeyboard()
    {
        if (_keyboard) return;
        _keyboard = true;
        _hoverOut.Stop();
        var fg = Native.GetForegroundWindow();
        if (fg != _hwnd) _prevForeground = fg;
        SetNoActivate(false);
        Activate();
    }

    /// <summary>Gives focus back to the app you were in.</summary>
    void ReleaseKeyboard()
    {
        if (!_keyboard) return;
        _keyboard = false;
        Keyboard.ClearFocus();
        SetNoActivate(true);
        if (Native.GetForegroundWindow() == _hwnd && _prevForeground != IntPtr.Zero)
            Native.SetForegroundWindow(_prevForeground);
        ClipPage.ResetSearch();
    }

    /// <summary>Closes the island and presses Ctrl+V in the app you were using.</summary>
    async void PasteIntoPreviousApp()
    {
        Collapse(); // also hands focus back if the search box had it
        await System.Threading.Tasks.Task.Delay(120);
        Native.SendCtrlV();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _expanded)
        {
            Collapse();
            e.Handled = true;
        }
    }

    // ---------------- drop files on the island ----------------

    static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop) && !Views.ShelfView.IsDraggingOut;

    // Apps (programs, shortcuts, Start-menu apps) and web links go to the Web tab's quick launch; other files to the Shelf.
    // If you've opened the Shelf yourself, everything goes there.
    bool _dragToWeb;

    bool WantsWeb(DragEventArgs e) =>
        !Views.ShelfView.IsDraggingOut && !_settings.HiddenTabs.Contains("Web") &&
        !(_expanded && TabShelf.IsChecked == true) && Views.WebTabView.CanAdd(e.Data);

    void Island_DragEnter(object sender, DragEventArgs e)
    {
        e.Handled = true;
        _dragToWeb = WantsWeb(e);
        if (!_dragToWeb && !HasFiles(e)) { e.Effects = DragDropEffects.None; return; }
        e.Effects = _dragToWeb ? DragDropEffects.Link : DragDropEffects.Copy;
        _hoverIn.Stop();
        _hoverOut.Stop();
        if (!_expanded) Expand();
        if (_dragToWeb) { TabWeb.IsChecked = true; WebPage.SetDragHighlight(true); }
        else { TabShelf.IsChecked = true; ShelfPage.SetDragHighlight(true); }
    }

    void Island_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _dragToWeb ? DragDropEffects.Link : HasFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Island_DragLeave(object sender, DragEventArgs e)
    {
        ShelfPage.SetDragHighlight(false);
        WebPage.SetDragHighlight(false);
        if (_expanded) _hoverOut.Start(); // closes unless the cursor comes back
    }

    void Island_Drop(object sender, DragEventArgs e)
    {
        ShelfPage.SetDragHighlight(false);
        WebPage.SetDragHighlight(false);
        if (_dragToWeb) WebPage.Add(e.Data);
        else if (HasFiles(e) && e.Data.GetData(DataFormats.FileDrop) is string[] paths) _shelf.Add(paths);
        e.Handled = true;
    }

    void Position()
    {
        double s = Scale;
        // A scale transform makes WPF re-lay-out the whole island on every change, so it's only there when needed.
        Scaler.LayoutTransform = Math.Abs(s - 1) < 0.001 ? null : new ScaleTransform(s, s);
        Width = Math.Ceiling(700 * s);
        if (!_expanded && _alert == null) Height = CompactWindowHeight; else Height = ExpandedWindowHeight;
        double maxOff = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2 + Math.Clamp(_settings.OffsetX, -maxOff, maxOff);
        Top = 0;
        var m = new Thickness(0, Notch || _tucked ? 0 : 6, 0, 0);
        IslandBox.Margin = m;
        ShadowBox.Margin = m;
        ShoulderL.Visibility = ShoulderR.Visibility = ShoulderVis();
        // The notch is a little taller, so the artwork can be bigger.
        double art = Notch ? 28 : 22;
        CompactArt.Width = CompactArt.Height = art;
        CompactArt.CornerRadius = new CornerRadius(Notch ? 8 : 6);
        SyncGlass();
        UpdateReserve();
    }

    readonly TopReserve _reserve = new();

    /// <summary>Mac style: keep the strip under the closed island empty so maximized windows start below it.</summary>
    void UpdateReserve()
    {
        if (!_settings.ReserveTop) { _reserve.Set(0); return; }
        double dip = (Notch ? 38 : 6 + 34) * Scale;          // closed island's bottom edge
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
        _reserve.Set((int)Math.Ceiling(dip * dpi));
    }

    // ---------------- tuck away over full-size windows ----------------
    // When the app in front reaches up under the closed island (a maximized Chrome: its tabs), the island tucks into
    // a thin line at the top edge. Pointing right at the line brings it back; it tucks again once you move away.

    readonly DispatcherTimer _tuckTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    bool _tucked;
    DateTime _peekUntil;

    void CheckTuck()
    {
        bool want = _settings.AutoTuck && !_expanded && _alert == null && Visibility == Visibility.Visible
                    && !_keyboard && Mouse.Captured == null && AppUnderIsland();
        if (want && CursorOverIsland()) _peekUntil = DateTime.Now.AddMilliseconds(_tucked ? 900 : 700);
        if (DateTime.Now < _peekUntil) want = false;
        if (want != _tucked) SetTucked(want);
    }

    void SetTucked(bool on)
    {
        _tucked = on;
        if (on) { _hoverIn.Stop(); SetEq(false); }
        var m = new Thickness(0, Notch || on ? 0 : 6, 0, 0);
        IslandBox.Margin = ShadowBox.Margin = m;
        ShoulderL.Visibility = ShoulderR.Visibility = ShoulderVis();
        Fade(Compact, on ? 0 : 1, on ? 90 : 200, on ? 0 : 120);
        MorphTo(CompactTarget(), new SpringEase(10, 8), on ? 420 : 520);
        if (!on) UpdateCompact();
    }

    /// <summary>Opening or an alert takes over from the tucked line (their own animations do the reshaping).</summary>
    void Untuck()
    {
        if (!_tucked) return;
        _tucked = false;
        IslandBox.Margin = ShadowBox.Margin = new Thickness(0, Notch ? 0 : 6, 0, 0);
        ShoulderL.Visibility = ShoulderR.Visibility = ShoulderVis();
    }

    Visibility ShoulderVis() => Notch && !IsGlass && !_tucked ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Is the app in front sitting under where the closed island is drawn?</summary>
    bool AppUnderIsland()
    {
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _hwnd || Native.IsIconic(fg) || !Native.GetWindowRect(fg, out var r)) return false;
        var cls = new System.Text.StringBuilder(32);
        Native.GetClassName(fg, cls, cls.Capacity);
        if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // The closed island's box in screen pixels (untucked size, so the answer doesn't flip as it tucks).
        double w = (Notch ? 250 : 226) * Scale * k, h = ((Notch ? 38 : 40) + 4) * Scale * k;
        double cx = (Left + Width / 2) * k;
        return r.top < h && r.bottom > h && r.left < cx + w / 2 && r.right > cx - w / 2;
    }

    public void ApplyShapeSetting()
    {
        Position();
        ApplyTheme();
        MorphTo(_expanded ? ExpandedTarget() : CompactTarget(), new SpringEase(9, 9), 550);
    }

    /// <summary>Called by the settings window after something changed.</summary>
    public void ApplySetting(string what)
    {
        switch (what)
        {
            case "shape": case "scale": case "position": ApplyShapeSetting(); break;
            case "reserve": UpdateReserve(); break;
            case "theme": ApplyTheme(); break;
            case "tabs": ArrangeTabs(); break;
            default: UpdateCompact(); break;
        }
    }

    void Gear_Click(object sender, RoutedEventArgs e)
    {
        Collapse();
        Host.OpenSettings?.Invoke();
    }

    /// <summary>Design check only (ISLAND_DEMO_ALERTS=1): one of each alert kind, a few seconds apart.</summary>
    void DemoAlerts(Hub hub)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            var none = Array.Empty<(string, Action, bool)>();
            QueueAlert(new Alert("Codex", "Finished in island-app", "", Green, none)
                { AutoClose = 7, Icon = AgentLogo(hub, "Codex"), Meta = "now", Badge = Badge.Done, Chime = false, OnClick = () => AppOpener.OpenAgent("Codex", hub) });
            QueueAlert(new Alert("Claude Code", "island-app may need you", "", Orange, none)
                { AutoClose = 7, Icon = AgentLogo(hub, "Claude Code"), Meta = "now", Badge = Badge.Attention, Chime = false, Body = "It may be waiting for your permission." });
            QueueAlert(new Alert("Reminder", "Call mom", "", Orange, new (string, Action, bool)[]
                { ("+10 min", () => { }, false), ("+1 hour", () => { }, false), ("Done", () => { }, true) })
                { Meta = "6:30 PM", Chime = false });
        };
        t.Start();
    }

    readonly System.Collections.Generic.Dictionary<string, System.Windows.Media.Imaging.BitmapSource?> _agentLogos = new();

    /// <summary>The real app logo for an agent alert, taken from the installed Claude / Codex (ChatGPT) app's Start-menu icon.</summary>
    System.Windows.Media.Imaging.BitmapSource? AgentLogo(Hub hub, string tool)
    {
        if (_agentLogos.TryGetValue(tool, out var cached)) return cached;
        string[] names = tool == "Codex" ? new[] { "Codex", "ChatGPT" } : new[] { "Claude", "Claude Code" };
        System.Windows.Media.Imaging.BitmapSource? logo = null;
        if (hub.Apps.IsLoaded)
        {
            var app = names.Select(n => hub.Apps.All.FirstOrDefault(a => string.Equals(a.Name, n, StringComparison.OrdinalIgnoreCase)))
                           .FirstOrDefault(a => a != null);
            if (app != null) logo = Services.ShellIcons.Get(@"shell:AppsFolder\" + app.Path, 96);
            _agentLogos[tool] = logo; // only remember once the catalog has been read
        }
        return logo;
    }

    void ExpandSoon(System.Windows.Controls.RadioButton tab)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        t.Tick += (_, _) => { t.Stop(); tab.IsChecked = true; Expand(); };
        t.Start();
    }

    System.Collections.Generic.Dictionary<string, System.Windows.Controls.RadioButton> TabsByName() => new()
    {
        ["Music"] = TabMusic, ["Widgets"] = TabWidgets, ["Calendar"] = TabCalendar, ["Reminders"] = TabReminders,
        ["Focus"] = TabFocus, ["Apps"] = TabApps, ["Activity"] = TabActivity, ["Chat"] = TabChat, ["Web"] = TabWeb,
        ["Shelf"] = TabShelf, ["Clipboard"] = TabClip, ["Controls"] = TabControls,
    };

    /// <summary>Puts the tab buttons in your chosen order and hides the ones you switched off.</summary>
    void ArrangeTabs()
    {
        var map = TabsByName();
        TabStrip.Children.Clear();
        // A hand-edited settings file could hide every tab: always keep the first one.
        var order = SettingsWindow.OrderedTabs(_settings);
        if (order.All(_settings.HiddenTabs.Contains)) _settings.HiddenTabs.Remove(order[0]);
        System.Windows.Controls.RadioButton? first = null;
        foreach (var name in SettingsWindow.OrderedTabs(_settings))
        {
            var tab = map[name];
            tab.Margin = new Thickness(TabStrip.Children.Count == 0 ? 0 : 2, 0, 0, 0);
            tab.Visibility = _settings.HiddenTabs.Contains(name) ? Visibility.Collapsed : Visibility.Visible;
            TabStrip.Children.Add(tab);
            if (tab.Visibility == Visibility.Visible) first ??= tab;
        }
        var current = map.Values.FirstOrDefault(t => t.IsChecked == true);
        if ((current == null || current.Visibility != Visibility.Visible) && first != null) first.IsChecked = true;
        else if (_ready) ShowPage();
    }

    /// <summary>"glass" (liquid) or "frost": the Apple-style glass styles, on the notch or the floating island alike.</summary>
    bool IsGlass => _settings.Theme is "glass" or "frost";

    /// <summary>Black, liquid glass, frosted glass, or tinted with the album colour. Any style works on either shape.</summary>
    void ApplyTheme()
    {
        Brush bg;
        switch (_settings.Theme)
        {
            case "glass":
            case "frost":
                // The shader paints the glass; this dark fill only shows for the instant before the first capture.
                bg = new SolidColorBrush(Color.FromArgb(0xD8, 0x14, 0x14, 0x18));
                break;
            case "album":
                var c = _media.HasSession ? _media.Accent : Color.FromRgb(0x30, 0x30, 0x36);
                // Dark, so white text always reads.
                bg = new SolidColorBrush(Color.FromRgb((byte)(c.R * 0.22), (byte)(c.G * 0.22), (byte)(c.B * 0.22)));
                break;
            default:
                bg = Brushes.Black;
                break;
        }
        if (bg.CanFreeze) bg.Freeze();
        IslandBox.Background = bg;
        IslandBox.BorderBrush = null;
        IslandBox.BorderThickness = new Thickness(0);
        ShoulderL.Fill = ShoulderR.Fill = bg;
        Sheen.Visibility = Visibility.Collapsed;
        // Glass can't bend light around the notch's little shoulder curves, so a glass notch is a clean rounded tab.
        ShoulderL.Visibility = ShoulderR.Visibility = ShoulderVis();
        SetGlass();
    }

    // ---------------- liquid / frosted glass ----------------

    LiquidGlassLayer? _liquid;

    void SetGlass()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (!IsGlass) { _liquid?.Enable(false); return; }
        try
        {
            _liquid ??= new LiquidGlassLayer(this, Root, GlassImage)
            {
                Busy = () => _expanded || _alert != null || (Morph > 0 && Morph < 1),
            };
            _liquid.SetLook(_settings.Theme == "frost" ? LiquidGlassLayer.Look.Frost : LiquidGlassLayer.Look.Liquid);
            SyncGlass();
            _liquid.Enable(true);
        }
        catch (Exception ex)
        {
            // No GPU shader support (e.g. remote desktop): fall back to the dark fill.
            App.Log(ex);
            _liquid = null;
        }
    }

    /// <summary>Tells the glass the current shape, then re-captures once layout has caught up.</summary>
    void SyncGlass()
    {
        if (_liquid == null) return;
        _liquid.Radius = _curR;
        _liquid.Notch = Notch;
        _liquid.Scale = Scale;
        Dispatcher.InvokeAsync(() => _liquid?.Invalidate(), DispatcherPriority.Loaded);
    }

    // ---------------- shape + morph ----------------

    (double w, double h, double r) CompactTarget()
    {
        if (_tucked) return (Notch ? 130 : 120, 5, 2.5); // thin line at the top edge
        double h = Notch ? 38 : 34;
        double w = _kind switch
        {
            Kind.Music => _lyricPill ? 380 : 290,
            Kind.Event => 290,
            Kind.Focus => 230,
            Kind.Call => 236,
            Kind.Game => 340,
            Kind.Toast => 260,
            Kind.AgentWork or Kind.AgentWait => 280,
            _ => Notch ? 292 : 268, // idle status bar: weather/date · time · battery (room for "100%" + battery clear of the round ends)
        };
        return (w, h, h / 2);
    }

    (double w, double h, double r) ExpandedTarget() => (602, 224, Notch ? 26 : 32);

    void MorphTo((double w, double h, double r) t, IEasingFunction ease, int ms)
    {
        _fromW = IslandBox.Width;
        _fromH = IslandBox.Height;
        _fromR = _curR;
        (_toW, _toH, _toR) = t;
        if (FrameLog) { _frames.Clear(); _fsw.Restart(); }
        BeginAnimation(MorphProperty, null); // drops back to 0 = current shape, no jump
        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
        if (FrameLog) anim.Completed += (_, _) => LogMorphDone();
        BeginAnimation(MorphProperty, anim);
    }

    // Design check only (ISLAND_FRAME_LOG=1): frame gaps of every shape change go to frames.log next to the exe.
    static readonly bool FrameLog = Environment.GetEnvironmentVariable("ISLAND_FRAME_LOG") == "1";
    readonly System.Diagnostics.Stopwatch _fsw = new();
    readonly System.Collections.Generic.List<double> _frames = new();

    void LogFrame(double t) => _frames.Add(_fsw.Elapsed.TotalMilliseconds);

    void LogMorphDone()
    {
        if (_frames.Count < 3) return;
        var gaps = _frames.Zip(_frames.Skip(1), (a, b) => b - a).ToList();
        string line = $"{DateTime.Now:HH:mm:ss.fff} {_fromW:0}x{_fromH:0} -> {_toW:0}x{_toH:0}  frames={gaps.Count} avg={gaps.Average():0.0}ms max={gaps.Max():0.0}ms over25ms={gaps.Count(g => g > 25)}";
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "frames.log"), line + Environment.NewLine); } catch { }
        _frames.Clear();
    }

    void OnMorph()
    {
        double t = Morph;
        if (FrameLog) LogFrame(t);
        ApplyShape(_fromW + (_toW - _fromW) * t, _fromH + (_toH - _fromH) * t, _fromR + (_toR - _fromR) * t);
    }

    void ApplyShape(double w, double h, double r)
    {
        w = Math.Max(w, 24);
        h = Math.Max(h, 4);
        r = Math.Clamp(r, 0, h / 2);
        _curR = r;
        var cr = Notch ? new CornerRadius(0, 0, r, r) : new CornerRadius(r);
        IslandBox.Width = ShadowBox.Width = w;
        IslandBox.Height = ShadowBox.Height = h;
        IslandBox.CornerRadius = ShadowBox.CornerRadius = cr;
        // Notch: square top (the clip starts above the window edge), rounded bottom.
        Root.Clip = Notch ? new RectangleGeometry(new Rect(0, -r, w, h + r), r, r)
                          : new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        if (Notch)
        {
            // Path is 20 wide (14 curve + 6 tucked under the body); line the curve's inner edge up with the body edge.
            const double inset = 0.5;
            ShoulderLX.X = -(w / 2 + 4) + inset;
            ShoulderRX.X = w / 2 + 4 - inset;
        }
        SyncGlass();
    }

    // ---------------- open / close ----------------

    void Expand()
    {
        if (_expanded || _alert != null) return;
        Untuck();
        _expanded = true;
        _shrink.Stop();
        Height = ExpandedWindowHeight; // grows downward only, so nothing visibly moves
        SetEq(false);
        Fade(Compact, 0, 90, 0);
        Expanded.Visibility = Visibility.Visible;
        Fade(Expanded, 1, 240, 110);
        Fade(Glow, 1, 400, 120);
        Fade(ShadowBox, 1, 300, 0);
        var s = new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(380))
        {
            BeginTime = TimeSpan.FromMilliseconds(90),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        ExpandedScale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
        ExpandedScale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
        MorphTo(ExpandedTarget(), new SpringEase(8, 10), 650);

        ShowPage();
    }

    void Collapse()
    {
        if (!_expanded) return;
        _expanded = false;
        ReleaseKeyboard();
        ShelfPage.SetDragHighlight(false);
        ControlsPage.CloseList(); // stops any Bluetooth scan
        Fade(Expanded, 0, 110, 0, () => { if (!_expanded) Expanded.Visibility = Visibility.Collapsed; });
        Fade(Glow, 0, 150, 0);
        Fade(ShadowBox, 0, 200, 0);
        Fade(Compact, 1, 200, 170);
        MorphTo(CompactTarget(), new SpringEase(10, 8), 560);
        MusicPage.SetActive(false);
        UpdateCompact();
        _shrink.Stop();
        _shrink.Start(); // shrink once the close animation has settled
    }

    static void Fade(UIElement el, double to, int ms, int delay, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        // A see-through window redraws everything visible each frame, so a faded-out shadow (a big blur) is taken out entirely.
        bool shadow = el is FrameworkElement { Name: "ShadowBox" };
        if (shadow && to > 0) el.Visibility = Visibility.Visible;
        a.Completed += (_, _) =>
        {
            if (shadow && to == 0 && el.Opacity == 0) el.Visibility = Visibility.Hidden;
            done?.Invoke();
        };
        el.BeginAnimation(OpacityProperty, a);
    }

    void Island_MouseEnter(object sender, MouseEventArgs e)
    {
        _hoverOut.Stop();
        if (_tucked) { _peekUntil = DateTime.Now.AddMilliseconds(900); SetTucked(false); return; } // peek, don't open
        if (!_expanded) _hoverIn.Start();
    }

    void Island_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverIn.Stop();
        if (_expanded) _hoverOut.Start();
    }

    void Island_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // While an alert is up, a click anywhere on the island means "take me to it" (its buttons handle their own clicks).
        if (_alert != null)
        {
            if (_alert.OnClick is { } click) { try { click(); } catch (Exception ex) { App.Log(ex); } DismissAlert(); }
            return;
        }
        if (!_expanded) Expand();
    }

    static bool TypingSomething() => Keyboard.FocusedElement switch
    {
        System.Windows.Controls.TextBox tb => tb.Text.Trim().Length > 0,
        System.Windows.Controls.PasswordBox pb => pb.Password.Length > 0,
        _ => false,
    };

    bool CursorOverIsland()
    {
        if (!Native.GetCursorPos(out var p) || !IslandBox.IsLoaded) return false;
        var tl = IslandBox.PointToScreen(new Point(0, 0));
        var br = IslandBox.PointToScreen(new Point(IslandBox.ActualWidth, IslandBox.ActualHeight));
        return p.X >= tl.X && p.X <= br.X && p.Y >= tl.Y - 2 && p.Y <= br.Y;
    }

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        // Fires during InitializeComponent, before the pages exist.
        if (!_ready) return;
        ShowPage();
    }

    void ShowPage()
    {
        var pages = new (System.Windows.Controls.RadioButton tab, FrameworkElement page)[]
        {
            (TabMusic, MusicPage), (TabWidgets, WidgetsPage), (TabCalendar, CalendarPage), (TabReminders, RemindersPage),
            (TabFocus, FocusPage), (TabApps, AppsPage), (TabShelf, ShelfPage), (TabClip, ClipPage), (TabControls, ControlsPage),
            (TabActivity, ActivityPage), (TabChat, ChatPage), (TabWeb, WebPage),
        };
        // (A page inside the closed card counts as hidden, so the Widgets timers stop on their own.)
        foreach (var (tab, page) in pages)
            page.Visibility = tab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        bool music = TabMusic.IsChecked == true;
        UpdateGlow();
        MusicPage.SetActive(music && _expanded);
        if (!_expanded) return;
        if (TabControls.IsChecked == true) ControlsPage.Refresh();
        if (TabClip.IsChecked == true) ClipPage.OnShown();
        if (TabApps.IsChecked == true) AppsPage.OnShown();
        if (TabCalendar.IsChecked == true) CalendarPage.OnShown();
    }

    // ---------------- live state ----------------

    void OnTick()
    {
        // Get out of the way of full-screen games and videos.
        // Alerts still show, so a reminder isn't missed mid-game.
        // In a game the island becomes a small stats strip (if switched on); for videos it hides.
        bool fullScreen = Native.QueryState(out int st) && st is 2 or 3 or 4;
        if (fullScreen)
        {
            if (_settings.GameStrip && _ticks % 2 == 0)
            {
                Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint pid);
                var (gpu, gameGpu) = _hub.Gpu.Sample((int)pid);
                _gameGpu = gpu;
                _gameCpu = _hub.Stats.Cpu();
                _gaming = st == 3 || gameGpu > 15;
            }
            else if (!_settings.GameStrip) _gaming = false;
        }
        else if (_gaming || _gameGpu > 0)
        {
            _gaming = false;
            _gameGpu = 0;
            _hub.Gpu.Reset();
        }
        var want = fullScreen && !_gaming && _alert == null ? Visibility.Hidden : Visibility.Visible;
        if (Visibility != want) Visibility = want;

        var now = DateTime.Now;
        HeaderClock.Text = now.ToString("h:mm tt");

        foreach (var r in _hub.Reminders.TakeDue(now)) QueueReminder(r);
        _hub.Focus.Tick();
        if (_settings.AgentStatus) { _hub.Agents.Tick(now); _agent = _hub.Agents.Headline(now); }
        else _agent = null;
        if (_ticks % 60 == 0) _ = _hub.Calendar.RefreshAsync(); // fetches at most every 15 min
        _soonEvent = _hub.Calendar.NextSoon(now, TimeSpan.FromMinutes(10));
        _ticks++;

        UpdateCompact();

        // Safety net in case a MouseLeave was missed.
        if (_expanded && Mouse.Captured == null && !_hoverOut.IsEnabled && !CursorOverIsland()) _hoverOut.Start();
    }

    void OnMicActivity()
    {
        bool inUse = _mic.InUse;
        if (inUse && !_micInUse) _callStart = DateTime.Now;
        _micInUse = inUse;
        _micApp = _mic.App;
        UpdateCompact();
    }

    void OnMediaChanged()
    {
        MusicPage.Update();
        RefreshLyrics();
        var c = _media.Accent;
        GlowStop.Color = Color.FromArgb(0x48, c.R, c.G, c.B);
        if (_settings.Theme == "album") ApplyTheme();
        UpdateGlow();
        UpdateCompact();
    }

    /// <summary>Album-colour glow only on the Music tab, and only when something is playing.</summary>
    void UpdateGlow() =>
        Glow.Visibility = TabMusic.IsChecked == true && _media.HasSession ? Visibility.Visible : Visibility.Hidden;

    void ToggleMic()
    {
        if (!_audio.HasMic)
        {
            ShowToast("No microphone", Brushes.White);
            return;
        }
        bool muted = !_audio.MicMuted;
        _audio.SetMicMuted(muted);
        ShowToast(muted ? "Mic muted" : "Mic on", muted ? Red : Green);
        ControlsPage.RefreshMic();
    }

    /// <summary>Update downloaded: offer a restart (or it's used next time Island starts anyway).</summary>
    public void ShowUpdateReady(string version, Action restart) =>
        QueueAlert(new Alert("Island", $"Update {version} is ready", "", Blue,
            new (string, Action, bool)[] { ("Restart now", restart, true), ("Later", () => { }, false) })
        { Meta = "now", Body = "Your settings and data stay as they are.", OnClick = restart });

    public void ShowUpdated(string version) => ShowToast($"Island updated to {version}", Green);

    void ShowToast(string text, Brush brush)
    {
        _toastText = text;
        _toastBrush = brush;
        _toastTimer.Stop();
        _toastTimer.Start();
        UpdateCompact();
    }

    void UpdateCompact()
    {
        bool micMuted = _audio.MicMuted;
        MicBadge.Visibility = micMuted ? Visibility.Visible : Visibility.Collapsed;

        var focus = _hub.Focus;
        bool lyricPill = LyricPillWanted();
        bool lyricChanged = lyricPill != _lyricPill;
        _lyricPill = lyricPill;
        Kind k = _toastText != null ? Kind.Toast
               : _gaming ? Kind.Game
               : _micInUse ? Kind.Call
               : _soonEvent != null ? Kind.Event
               : _agent is { State: AgentState.Waiting } ? Kind.AgentWait
               : focus.Running ? Kind.Focus
               : _media.IsPlaying && _media.HasSession ? Kind.Music
               : _agent is { State: AgentState.Working } ? Kind.AgentWork
               : Kind.Idle;

        // Work out the new look first and apply it at the end: changing a property back and forth
        // within one tick still makes WPF redraw the island.
        Visibility art = Visibility.Collapsed, ring = Visibility.Collapsed, icon = Visibility.Collapsed,
                   timer = Visibility.Collapsed, eq = Visibility.Collapsed;
        Brush textFg = Brushes.White, timerFg = Brushes.White;
        string text = CompactText.Text, timerText = CompactTimer.Text;
        _iconOn = false;

        switch (k)
        {
            case Kind.Toast:
                ShowIcon("", _toastBrush);
                text = _toastText ?? "";
                break;
            case Kind.Call:
                ShowIcon("", micMuted ? Red : Green);
                text = micMuted ? "Muted" : _micApp.Length > 0 ? _micApp : "Mic live";
                var t = DateTime.Now - _callStart;
                timerText = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
                timer = Visibility.Visible;
                break;
            case Kind.Game:
                ShowIcon("", Green);
                var (ramPct, _, _) = _hub.Stats.Memory();
                text = $"CPU {_gameCpu:0}%   GPU {_gameGpu:0}%   RAM {ramPct:0}%";
                timerText = DateTime.Now.ToString("h:mm");
                timer = Visibility.Visible;
                break;
            case Kind.Event:
                ShowIcon("", Blue);
                text = _soonEvent!.Title;
                var until = _soonEvent.Start - DateTime.Now;
                timerText = until.TotalSeconds <= 30 ? "now" : $"in {Math.Ceiling(until.TotalMinutes):0}m";
                timerFg = Blue;
                timer = Visibility.Visible;
                break;
            case Kind.Focus:
                CompactRing.Fill = focus.IsBreak ? Green : Orange;
                CompactRing.Progress = 1 - focus.Progress;
                ring = Visibility.Visible;
                text = focus.Paused ? $"{focus.Label} paused" : focus.Label;
                timerText = FocusService.Fmt(focus.Remaining);
                timerFg = focus.IsBreak ? Green : Orange;
                timer = Visibility.Visible;
                break;
            case Kind.Music:
                if (_media.Art != null)
                {
                    if (!ReferenceEquals(_lastArt, _media.Art))
                    {
                        _lastArt = _media.Art;
                        CompactArt.Background = new ImageBrush(_media.Art) { Stretch = Stretch.UniformToFill };
                    }
                    art = Visibility.Visible;
                }
                else ShowIcon("", new SolidColorBrush(_media.Accent));
                text = _lyricPill ? PillLyric() : _media.Title;
                eq = Visibility.Visible;
                break;
            case Kind.AgentWait:
            case Kind.AgentWork:
                bool wait = k == Kind.AgentWait;
                ShowIcon(wait ? "" : "", wait ? Orange : Purple);
                text = $"{(_agent!.Tool == "Codex" ? "Codex" : "Claude")} · {(wait ? "may need you" : _agent.Project)}";
                // Whole minutes only: a ticking seconds counter would redraw the island every second.
                var since = DateTime.Now - _agent.Since;
                timerText = since.TotalMinutes < 1 ? "now" : since.TotalHours < 1 ? $"{(int)since.TotalMinutes}m" : $"{(int)since.TotalHours}h{since.Minutes:00}";
                timerFg = wait ? Orange : Purple;
                timer = Visibility.Visible;
                break;
            default:
                text = "";
                UpdateIdle();
                break;
        }

        Set(IdleBar, k == Kind.Idle ? Visibility.Visible : Visibility.Collapsed);
        if (_iconOn) icon = Visibility.Visible;
        Set(CompactArt, art); Set(CompactRing, ring); Set(CompactIcon, icon); Set(CompactTimer, timer); Set(EqBars, eq);
        if (!ReferenceEquals(CompactText.Foreground, textFg)) CompactText.Foreground = textFg;
        if (!ReferenceEquals(CompactTimer.Foreground, timerFg)) CompactTimer.Foreground = timerFg;
        if (CompactText.Text != text) CompactText.Text = text;
        if (CompactTimer.Text != timerText) CompactTimer.Text = timerText;

        SetEq(k == Kind.Music && !_expanded);

        // The closed pill follows the lyrics only while music shows there.
        bool lyricTicking = k == Kind.Music && _lyricPill && !_expanded && _alert == null;
        if (lyricTicking && !_lyricTimer.IsEnabled) _lyricTimer.Start();
        else if (!lyricTicking && _lyricTimer.IsEnabled) _lyricTimer.Stop();

        if (k != _kind || lyricChanged)
        {
            _kind = k;
            if (!_expanded && _alert == null) MorphTo(CompactTarget(), new SpringEase(9, 9), 600);
        }
    }

    // ---------------- idle status bar ----------------

    (int percent, bool charging, TimeSpan? left)? _battery;
    DateTime _batteryRead, _weatherTry;
    bool _weatherBusy;

    /// <summary>
    /// Nothing going on: weather (or the date) on the left, the time in the middle, battery on the right.
    /// Only text that actually changed is touched, so a still minute costs no redraw.
    /// </summary>
    void UpdateIdle()
    {
        var now = DateTime.Now;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        SetText(IdleTime, now.ToString("h:mm", inv));
        SetText(IdleAmPm, now.ToString("tt", inv));

        // Weather: kept fresh here too (the Widgets tab only refreshes while it's open).
        var weather = _settings.WeatherCity.Length > 0 ? _hub.Weather.Current : null;
        if (_settings.WeatherCity.Length > 0) RefreshWeatherQuietly(now);
        string date = now.ToString("ddd d", inv);
        if (weather != null)
        {
            var (_, glyph) = WeatherService.Describe(weather.Code, weather.IsDay);
            SetText(IdleGlyph, glyph);
            var wb = WeatherBrush(weather.Code, weather.IsDay);
            if (!ReferenceEquals(IdleGlyph.Foreground, wb)) IdleGlyph.Foreground = wb;
            Set(IdleGlyph, Visibility.Visible);
            SetText(IdleLeft, $"{Math.Round(weather.Temp):0}°");
        }
        else
        {
            Set(IdleGlyph, Visibility.Collapsed);
            SetText(IdleLeft, date);
        }

        // Battery (read every 15 s; it changes slowly).
        if (now - _batteryRead > TimeSpan.FromSeconds(15)) { _battery = _hub.Stats.Battery(); _batteryRead = now; }
        if (_battery is { } b)
        {
            Set(IdleBattery, Visibility.Visible);
            Set(IdleBolt, b.charging ? Visibility.Visible : Visibility.Collapsed);
            SetText(IdleRightText, $"{b.percent}%");
            double w = Math.Max(1.5, (22 - 2.2 - 2.8) * Math.Clamp(b.percent, 0, 100) / 100.0);
            if (Math.Abs(IdleBatFill.Width - w) > 0.1 || double.IsNaN(IdleBatFill.Width)) IdleBatFill.Width = w;
            var fill = b.charging ? Green : b.percent <= 20 ? Red : Brushes.White;
            if (!ReferenceEquals(IdleBatFill.Background, fill)) IdleBatFill.Background = fill;
        }
        else
        {
            // A desktop has no battery: show the date there if the left side already has the weather.
            Set(IdleBattery, Visibility.Collapsed);
            Set(IdleBolt, Visibility.Collapsed);
            SetText(IdleRightText, weather != null ? date : "");
        }
    }

    static void SetText(System.Windows.Controls.TextBlock tb, string s) { if (tb.Text != s) tb.Text = s; }

    async void RefreshWeatherQuietly(DateTime now)
    {
        // WeatherService itself refetches at most every 30 min; this also stops retrying every second when offline.
        if (_weatherBusy || now - _weatherTry < TimeSpan.FromMinutes(10)) return;
        _weatherBusy = true;
        _weatherTry = now;
        try { await _hub.Weather.RefreshAsync(_settings); }
        finally { _weatherBusy = false; }
    }

    static readonly Brush SunBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)));
    static readonly Brush MoonBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xDC, 0xE3, 0xFF)));
    static readonly Brush CloudBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xB4, 0xBE, 0xCC)));
    static readonly Brush RainBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x64, 0xB5, 0xFF)));
    static readonly Brush StormBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x40)));

    static Brush WeatherBrush(int code, bool isDay) => code switch
    {
        0 or 1 => isDay ? SunBrush : MoonBrush,
        >= 51 and <= 67 or >= 80 and <= 82 => RainBrush,
        >= 95 => StormBrush,
        >= 71 and <= 77 => Brushes.White,
        _ => CloudBrush,
    };

    // ---------------- lyrics on the pill ----------------

    bool LyricPillWanted() =>
        _settings.LyricsEnabled && _settings.LyricsInPill && _hub.Lyrics.HasSynced && _media.IsPlaying && _media.HasSession;

    string PillLyric()
    {
        int i = _hub.Lyrics.IndexAt(_media.Position);
        _pillLyric = i;
        var lines = _hub.Lyrics.Lines;
        if (lines == null || i < 0) return _media.Title;
        return lines[i].Text.Length > 0 ? lines[i].Text : "♪";
    }

    void UpdatePillLyric()
    {
        if (_kind != Kind.Music || !_lyricPill) return;
        if (_hub.Lyrics.IndexAt(_media.Position) == _pillLyric) return; // only repaint when the line changes
        CompactText.Text = PillLyric();
    }

    void OnLyricsSwitched()
    {
        RefreshLyrics();
        UpdateCompact();
    }

    void RefreshLyrics()
    {
        if (_settings.LyricsEnabled && _media.HasSession)
            _ = _hub.Lyrics.EnsureAsync(_media.Title, _media.Artist, _media.Duration);
        else if (!_settings.LyricsEnabled)
            _hub.Lyrics.Clear();
    }

    public void SetLyricsInPill(bool on)
    {
        _settings.LyricsInPill = on;
        _settings.Save();
        UpdateCompact();
    }

    // ---------------- alerts (reminders, timers) ----------------

    static readonly Brush Orange = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));
    static readonly Brush Blue = Frozen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    static readonly Brush Purple = Frozen(new SolidColorBrush(Color.FromRgb(0xBF, 0x8B, 0xFF)));

    /// <summary>A Windows notification arrived: keep it in history and peek it on the island.</summary>
    void OnNotification(Notif n)
    {
        _hub.NotifHistory.Insert(0, n);
        while (_hub.NotifHistory.Count > 30) _hub.NotifHistory.RemoveAt(_hub.NotifHistory.Count - 1);
        if (!_settings.NotificationsEnabled) return;
        // Don't stack a pile of peeks: if many arrive at once, only the newest few show.
        if (_alerts.Count >= 3) return;
        QueueAlert(new Alert(n.App, n.Title.Length > 0 ? n.Title : n.App,
            "\uE8BD", Blue, Array.Empty<(string, Action, bool)>())
        {
            AutoClose = 6, Icon = n.Icon, Chime = false, Body = n.Body, Meta = n.TimeText,
            OnClick = () => AppOpener.OpenNotification(n, _hub),
        });
    }

    void QueueReminder(Reminder r)
    {
        var rem = _hub.Reminders;
        string meta = r.Due.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        // Fired late (PC was asleep or Island was closed): say so, and say which day if it wasn't today.
        if (DateTime.Now - r.Due > TimeSpan.FromMinutes(2))
            meta = "Missed · " + (r.Due.Date == DateTime.Today ? meta : r.Due.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture) + " " + meta);
        if (r.Repeats) meta += " · " + r.RepeatText;
        QueueAlert(new Alert("Reminder", r.Text, "\uEA8F", Orange, new (string, Action, bool)[]
        {
            ("+10 min", () => rem.Snooze(r, TimeSpan.FromMinutes(10)), false),
            ("+1 hour", () => rem.Snooze(r, TimeSpan.FromHours(1)), false),
            ("Done", () => rem.Done(r), true),
        }) { Meta = meta });
    }

    void OnFocusFinished()
    {
        var f = _hub.Focus;
        var s = _settings;
        if (f.IsBreak)
            QueueAlert(new Alert("Break over", "Ready to focus again?", "\uE916", Green, new (string, Action, bool)[]
            {
                ("Later", () => f.Stop(s.FocusMinutes), false),
                ($"Focus {s.FocusMinutes} min", () => f.Start(s.FocusMinutes, false), true),
            }) { Meta = "now" });
        else
            QueueAlert(new Alert("Focus", "Nice work. Take a break?", "\uE916", Orange,
                new (string, Action, bool)[]
                {
                    ("Skip", () => f.Stop(s.FocusMinutes), false),
                    ($"{s.BreakMinutes}-min break", () => f.Start(s.BreakMinutes, true), true),
                }) { Meta = $"{(int)f.Total.TotalMinutes} min done", Badge = Badge.Done });
    }

    void QueueAlert(Alert a)
    {
        _alerts.Enqueue(a);
        ShowNextAlert();
    }

    void ShowNextAlert()
    {
        if (_alert != null || _alerts.Count == 0) return;
        _alert = _alerts.Dequeue();
        Untuck();
        _hoverIn.Stop();
        _hoverOut.Stop();
        _shrink.Stop();
        Visibility = Visibility.Visible; // even over full-screen apps

        if (_expanded)
        {
            _expanded = false;
            ReleaseKeyboard();
            Fade(Expanded, 0, 110, 0, () => { if (!_expanded) Expanded.Visibility = Visibility.Collapsed; });
            Fade(Glow, 0, 150, 0);
            MusicPage.SetActive(false);
        }
        SetEq(false);
        Height = ExpandedWindowHeight;

        AlertKicker.Text = _alert.Kicker;
        AlertMeta.Text = _alert.Meta;
        AlertMeta.Visibility = _alert.Meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertTitle.Text = _alert.Title;
        AlertGlyph.Text = _alert.Glyph.Length > 0 ? _alert.Glyph : "";
        // No app icon: a tinted tile with the glyph in the accent colour (softer than a solid disc).
        var accent = (_alert.Color as SolidColorBrush)?.Color ?? Colors.Orange;
        AlertGlyph.Foreground = new SolidColorBrush(accent);
        AlertTile.Background = new SolidColorBrush(Color.FromArgb(0x38, accent.R, accent.G, accent.B));
        bool hasIcon = _alert.Icon != null;
        AlertImage.ImageSource = _alert.Icon;
        AlertIconBox.Visibility = hasIcon ? Visibility.Visible : Visibility.Collapsed;
        AlertTile.Visibility = AlertGlyph.Visibility = hasIcon ? Visibility.Collapsed : Visibility.Visible;
        AlertBadge.Visibility = _alert.Badge == Badge.None ? Visibility.Collapsed : Visibility.Visible;
        if (_alert.Badge == Badge.Done) { AlertBadgeDisc.Fill = Green; AlertBadgeGlyph.Text = ""; }
        else if (_alert.Badge == Badge.Attention) { AlertBadgeDisc.Fill = Orange; AlertBadgeGlyph.Text = ""; }
        AlertBody.Text = _alert.Body;
        AlertBody.Visibility = _alert.Body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertCard.Cursor = _alert.OnClick != null ? Cursors.Hand : null;
        _alertAuto.Stop();
        if (_alert.AutoClose > 0) { _alertAuto.Interval = TimeSpan.FromSeconds(_alert.AutoClose); _alertAuto.Start(); }
        AlertActions.Children.Clear();
        foreach (var (label, act, primary) in _alert.Actions)
        {
            var b = new System.Windows.Controls.Button
            {
                Content = label,
                Style = (Style)FindResource(primary ? "PrimaryButton" : "TextButton"),
                Margin = new Thickness(6, 0, 0, 0),
            };
            b.Click += (_, _) =>
            {
                try { act(); } catch (Exception ex) { App.Log(ex); }
                DismissAlert();
            };
            AlertActions.Children.Add(b);
        }

        AlertActions.Visibility = _alert.Actions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertCard.Visibility = Visibility.Visible;
        // Size the card to what it says: a short "done" is a compact pill, a long message gets room.
        AlertCard.Width = double.NaN;
        AlertCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double cardW = Math.Clamp(Math.Ceiling(AlertCard.DesiredSize.Width), 300, 440);
        AlertCard.Width = cardW;
        AlertCard.Measure(new Size(cardW, double.PositiveInfinity));
        // DesiredSize includes the card's own top margin; take it out so the gap isn't counted twice (it was: 16 on top, 32 below).
        double cardH = Math.Ceiling(AlertCard.DesiredSize.Height - AlertCard.Margin.Top - AlertCard.Margin.Bottom);
        // Same gap on every side, and corners concentric with the icon's (icon radius 12 + gap).
        const double pad = AlertPad;
        double islandH = cardH + pad * 2;
        double radius = Math.Min(12 + pad, islandH / 2);
        AlertCard.Margin = new Thickness(0, pad, 0, 0);

        // Hold the content at its starting pose, then start everything on the next idle frame: the layout and
        // window resize above have been drawn by then, so the first frames of the motion aren't skipped (no jump).
        AlertCard.Opacity = 0;
        AlertScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        AlertScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        AlertShift.BeginAnimation(TranslateTransform.YProperty, null);
        AlertScale.ScaleX = AlertScale.ScaleY = 0.9;
        AlertShift.Y = -6;
        var shown = _alert;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_alert != shown) return;
            // One spring for the shape and the content, so they move as a single piece.
            var spring = new SpringEase(9, 8.5);
            var dur = TimeSpan.FromMilliseconds(620);
            Fade(Compact, 0, 110, 0);
            Fade(AlertCard, 1, 220, 70);
            AlertScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.9, 1, dur) { EasingFunction = spring });
            AlertScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.9, 1, dur) { EasingFunction = spring });
            AlertShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, dur) { EasingFunction = spring });
            MorphTo((cardW + pad * 2, islandH, radius), spring, 620);
            Fade(ShadowBox, 1, 260, 380); // shadow arrives once the shape has (almost) settled
        });
        if (_alert.Chime) PlayChime();
    }

    const double AlertPad = 16;

    void DismissAlert()
    {
        if (_alert == null) return;
        _alert = null;
        _alertAuto.Stop();
        // Content leaves first (quick fade and slight shrink), then the shape settles back without bouncing.
        Fade(AlertCard, 0, 130, 0, () => { if (_alert == null) AlertCard.Visibility = Visibility.Collapsed; });
        var shrink = new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        AlertScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        AlertScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        Fade(ShadowBox, 0, 120, 0);
        if (_alerts.Count > 0)
        {
            // Next one pops after a short breath.
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            t.Tick += (_, _) => { t.Stop(); ShowNextAlert(); };
            t.Start();
            return;
        }
        Fade(Compact, 1, 220, 200);
        UpdateCompact();
        MorphTo(CompactTarget(), new SpringEase(11, 7.5), 560);
        _shrink.Stop();
        _shrink.Start();
    }

    static void PlayChime()
    {
        try
        {
            var wav = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "Windows Notify Calendar.wav");
            if (System.IO.File.Exists(wav)) new System.Media.SoundPlayer(wav).Play();
            else System.Media.SystemSounds.Asterisk.Play();
        }
        catch { }
    }

    bool _iconOn;

    void ShowIcon(string glyph, Brush brush)
    {
        if (CompactIcon.Text != glyph) CompactIcon.Text = glyph;
        if (!Equals(CompactIcon.Foreground, brush)) CompactIcon.Foreground = brush;
        _iconOn = true;
    }

    static void Set(UIElement el, Visibility v)
    {
        if (el.Visibility != v) el.Visibility = v;
    }

    // ---------------- equalizer bars ----------------

    // Live visualizer: five capsules that follow what the speakers are actually playing.
    // Silent = a row of dots; loud = tall capsules. Left bars lean on the left channel, right bars on the right.

    void BuildEqualizer()
    {
        for (int i = 0; i < _bars.Length; i++)
        {
            var r = new Rectangle
            {
                Width = BarW,
                Height = BarW,
                RadiusX = BarW / 2,
                RadiusY = BarW / 2,
                Margin = new Thickness(1.25, 0, 1.25, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = Brushes.White,
            };
            _bars[i] = r;
            EqBars.Children.Add(r);
        }
        _eqTimer.Tick += (_, _) => EqFrame();
    }

    void SetEq(bool on)
    {
        if (_eqBrush == null || _eqColor != _media.Accent)
        {
            _eqColor = _media.Accent;
            // Brighter tips, album colour in the middle.
            var c = _eqColor;
            var tip = Color.FromRgb((byte)(c.R + (255 - c.R) * 0.45), (byte)(c.G + (255 - c.G) * 0.45), (byte)(c.B + (255 - c.B) * 0.45));
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            g.GradientStops.Add(new GradientStop(tip, 0));
            g.GradientStops.Add(new GradientStop(c, 0.5));
            g.GradientStops.Add(new GradientStop(tip, 1));
            g.Freeze();
            _eqBrush = g;
            foreach (var b in _bars) b.Fill = _eqBrush;
        }
        if (on == _eqRunning) return;
        _eqRunning = on;
        if (on) _eqTimer.Start();
        else
        {
            _eqTimer.Stop();
            _loud = 0;
            for (int i = 0; i < _bars.Length; i++) { _barLevel[i] = 0; _bars[i].Height = BarW; }
        }
    }

    void EqFrame()
    {
        var (l, r) = _audio.Peaks;
        double peak = Math.Max(l, r);
        double target = Math.Sqrt(Math.Clamp(peak, 0, 1)); // closer to how loud it sounds
        // Auto-gain: compare to the recent loudest moment, so quiet and loud songs both use the full height.
        _gainRef = Math.Max(Math.Max(_gainRef * 0.992, target), 0.12);
        double norm = Math.Clamp(target / _gainRef, 0, 1);
        norm = norm * norm * (3 - 2 * norm); // push towards the ends: punchier hits, deeper dips
        _loud += (norm - _loud) * (norm > _loud ? 0.7 : 0.25); // quick rise, gentle fall
        _eqFrame++;

        for (int i = 0; i < _bars.Length; i++)
        {
            // Each bar wanders on its own so it feels like a spectrum, not one meter.
            if (_eqFrame % 2 == i % 2) _barJitter[i] = 0.35 + Random.Shared.NextDouble() * 0.65;
            double side = i < 2 ? l : i > 2 ? r : peak;
            double stereo = peak > 0.001 ? 0.75 + 0.25 * side / peak : 1;
            double want = Math.Clamp(_loud * BarShape[i] * _barJitter[i] * stereo * 1.35, 0, 1);
            _barLevel[i] += (want - _barLevel[i]) * 0.5;
            double h = Math.Round(BarW + (BarMax - BarW) * _barLevel[i], 1);
            if (Math.Abs(_bars[i].Height - h) >= 0.2) _bars[i].Height = h; // no repaint while silent
        }
    }
}
