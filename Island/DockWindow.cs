using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.Services;
using Path = System.IO.Path;

namespace Island;

/// <summary>
/// Island's bottom bar, in place of the Windows taskbar: a slim notch hanging from the bottom edge with Start and just
/// your apps — the ones you pinned, then the ones you use most (learned on this PC). No clock or tray: the island at the
/// top already shows those. A dot marks apps that are open; click to switch, click again to minimise.
/// </summary>
public sealed class DockWindow : Window
{
    const double BarH = 46, Bleed = 3, R = 14, Shoulder = 12, Cell = 38, IconPx = 26, SidePad = 8;
    const int MaxApps = 10;

    readonly Hub _hub;
    readonly UsageTracker _usage = new();
    readonly System.Windows.Shapes.Path _shape = new() { Fill = Brushes.Black, IsHitTestVisible = true };
    readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AppEntry?> _exeApp = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _desc = new(StringComparer.OrdinalIgnoreCase);
    bool _enabled;
    string _signature = "";
    IntPtr _hwnd;

    sealed record Win(IntPtr Hwnd, string Exe);
    sealed record Item(string Key, string Name, AppEntry? App, string? Exe, List<Win> Wins, bool Pinned);

    public DockWindow(Hub hub)
    {
        _hub = hub;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        Title = "Island bar";
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var root = new Grid { Height = BarH + Bleed };
        root.Children.Add(_shape);
        _row.Margin = new Thickness(Shoulder + SidePad, 0, Shoulder + SidePad, Bleed);
        root.Children.Add(_row);
        Content = root;
        _row.SizeChanged += (_, _) => Reshape();
        SizeChanged += (_, _) => Place();
        Loaded += (_, _) => Place();
        ContentRendered += (_, _) => Place();
        _poll.Tick += (_, _) => Poll();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.InvokeAsync(() => { if (_enabled) { Place(); Hider(); } });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
    }

    public void Enable(bool on)
    {
        _enabled = on;
        if (on)
        {
            Hider();
            _signature = "";
            Poll();
            if (!IsVisible) Show();
            _poll.Start();
        }
        else
        {
            _poll.Stop();
            Hide();
            TaskbarHider.Restore(_hub.Settings);
            _usage.Save();
        }
    }

    public void SaveUsage() => _usage.Save();

    void Hider()
    {
        if (_hub.Settings.ReplaceTaskbar) TaskbarHider.Hide(_hub.Settings);
        else TaskbarHider.Restore(_hub.Settings);
    }

    // ---------------- shape + place ----------------

    /// <summary>One outline for the whole bar (rounded top corners, curves melting into the bottom edge): no seams.</summary>
    void Reshape()
    {
        // h = the screen's bottom edge; the shape carries on straight down past it by Bleed, so the curves meet the
        // edge smoothly and no pixel row of wallpaper can show underneath.
        double w = _row.ActualWidth + SidePad * 2, h = BarH, s = Shoulder, r = R;
        var f = new PathFigure { StartPoint = new Point(0, h + Bleed), IsClosed = true, IsFilled = true };
        f.Segments.Add(new LineSegment(new Point(0, h), true));
        f.Segments.Add(new ArcSegment(new Point(s, h - s), new Size(s, s), 0, false, SweepDirection.Counterclockwise, true));
        f.Segments.Add(new LineSegment(new Point(s, r), true));
        f.Segments.Add(new ArcSegment(new Point(s + r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        f.Segments.Add(new LineSegment(new Point(s + w - r, 0), true));
        f.Segments.Add(new ArcSegment(new Point(s + w, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        f.Segments.Add(new LineSegment(new Point(s + w, h - s), true));
        f.Segments.Add(new ArcSegment(new Point(s + w + s, h), new Size(s, s), 0, false, SweepDirection.Counterclockwise, true));
        f.Segments.Add(new LineSegment(new Point(s + w + s, h + Bleed), true));
        var g = new PathGeometry(new[] { f });
        g.Freeze();
        _shape.Data = g;
    }

    void Place()
    {
        if (!IsVisible || ActualWidth <= 0) return;
        Left = Math.Round((SystemParameters.PrimaryScreenWidth - ActualWidth) / 2);
        Top = SystemParameters.PrimaryScreenHeight - BarH; // the extra Bleed hangs off-screen, so no pixel gap at the bottom
    }

    // ---------------- live state ----------------

    void Poll()
    {
        _usage.Tick(_poll.Interval.TotalSeconds);
        if (_hub.Settings.ReplaceTaskbar && _ticks++ % 4 == 0) TaskbarHider.KeepHidden();

        // Out of the way of full-screen games and videos.
        bool full = Native.QueryState(out int st) && st is 2 or 3 or 4;
        var want = full ? Visibility.Hidden : Visibility.Visible;
        if (Visibility != want) Visibility = want;
        if (full) return;

        var items = Items(out var fg);
        string sig = string.Join("|", items.Select(i => i.Key + ":" + i.Wins.Count + (i.Wins.Any(w => w.Hwnd == fg) ? "*" : ""))) + _hub.Apps.IsLoaded;
        if (sig == _signature) return;
        _signature = sig;
        Build(items, fg);
    }
    int _ticks;

    List<Item> Items(out IntPtr fg)
    {
        var s = _hub.Settings;
        var wins = OpenWindows();
        fg = GetForegroundWindow();
        var hidden = new HashSet<string>(s.HiddenDockApps, StringComparer.OrdinalIgnoreCase);
        var list = new List<Item>();
        var taken = new HashSet<Win>();

        // 1. Apps you chose to keep (right-click > Keep in the bar), in your order.
        foreach (var name in s.DockPins)
        {
            var app = _hub.Apps.All.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (app == null || hidden.Contains(app.Name)) continue;
            var mine = wins.Where(w => !taken.Contains(w) && SameApp(app, w.Exe)).ToList();
            taken.UnionWith(mine);
            list.Add(new Item(app.Name, app.Name, app, mine.FirstOrDefault()?.Exe, mine, true));
        }

        // 2. Then what you use most.
        foreach (var exe in _usage.Top())
        {
            if (list.Count >= MaxApps) break;
            if (hidden.Contains(exe) || list.Any(i => i.Exe != null && i.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase))) continue;
            var app = AppFor(exe);
            if (app != null && (hidden.Contains(app.Name) || list.Any(i => i.App == app))) continue;
            var mine = wins.Where(w => !taken.Contains(w) && w.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)).ToList();
            taken.UnionWith(mine);
            list.Add(new Item(exe, app?.Name ?? Describe(exe), app, exe, mine, false));
        }

        // 3. Brand new install: until it has learned your habits, show what's open.
        if (list.Count < 6)
            foreach (var g in wins.Where(w => !taken.Contains(w)).GroupBy(w => w.Exe, StringComparer.OrdinalIgnoreCase))
            {
                if (list.Count >= 7) break;
                if (hidden.Contains(g.Key)) continue;
                var app = AppFor(g.Key);
                list.Add(new Item(g.Key, app?.Name ?? Describe(g.Key), app, g.Key, g.ToList(), false));
            }
        return list;
    }

    // ---------------- drawing ----------------

    void Build(List<Item> items, IntPtr fg)
    {
        _row.Children.Clear();
        _row.Children.Add(StartButton());
        _row.Children.Add(new Border { Width = 1, Height = 20, Margin = new Thickness(5, 0, 5, 0), Background = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)) });
        foreach (var it in items) _row.Children.Add(Tile(it, it.Wins.Any(w => w.Hwnd == fg)));
    }

    static readonly Brush HoverBrush = Frozen(Color.FromArgb(0x1F, 255, 255, 255));
    static readonly Brush ActiveBrush = Frozen(Color.FromArgb(0x14, 255, 255, 255));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    Border Cellf(UIElement child, string tip, Brush rest)
    {
        var cell = new Border
        {
            Width = Cell, Height = Cell, CornerRadius = new CornerRadius(10), Background = rest, Child = child,
            Margin = new Thickness(1, 0, 1, 0), Cursor = Cursors.Hand, ToolTip = tip,
        };
        ToolTipService.SetInitialShowDelay(cell, 500);
        ToolTipService.SetPlacement(cell, PlacementMode.Top);
        cell.MouseEnter += (_, _) => cell.Background = HoverBrush;
        cell.MouseLeave += (_, _) => cell.Background = rest;
        return cell;
    }

    FrameworkElement StartButton()
    {
        // The four-pane Windows logo, drawn so it's sharp at any size.
        var grid = new UniformGrid { Rows = 2, Columns = 2, Width = 17, Height = 17, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var logo = Frozen(Color.FromRgb(0x4C, 0xC2, 0xFF));
        for (int i = 0; i < 4; i++) grid.Children.Add(new Rectangle { Fill = logo, Margin = new Thickness(0.75), RadiusX = 1, RadiusY = 1 });
        var cell = Cellf(grid, "Start", Brushes.Transparent);
        cell.MouseLeftButtonUp += (_, _) => { keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event(0x5B, 0, 2, UIntPtr.Zero); };
        return cell;
    }

    FrameworkElement Tile(Item it, bool active)
    {
        var img = IconOf(it);
        var inner = new Grid();
        if (img != null)
        {
            var image = new Image { Source = img, Width = IconPx, Height = IconPx, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            inner.Children.Add(image);
        }
        else
            inner.Children.Add(new TextBlock { Text = it.Name.Length > 0 ? it.Name[..1].ToUpperInvariant() : "?", Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });

        if (it.Wins.Count > 0)
            inner.Children.Add(new Border
            {
                Width = active ? 14 : 5, Height = 3, CornerRadius = new CornerRadius(1.5), VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1),
                Background = active ? Frozen(Color.FromRgb(0x4C, 0xC2, 0xFF)) : Frozen(Color.FromArgb(0xB0, 255, 255, 255)),
            });

        string tip = it.Wins.Count > 1 ? $"{it.Name} ({it.Wins.Count} windows)" : it.Name;
        var cell = Cellf(inner, tip, active ? ActiveBrush : Brushes.Transparent);
        cell.MouseLeftButtonUp += (_, _) => { try { Click(it); } catch (Exception ex) { App.Log(ex); } };
        cell.ContextMenu = Menu(it);
        return cell;
    }

    ImageSource? IconOf(Item it)
    {
        if (_icons.TryGetValue(it.Key, out var hit)) return hit;
        double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int px = (int)Math.Ceiling(IconPx * k * 2);
        ImageSource? img = it.App != null ? ShellIcons.GetCrisp(@"shell:AppsFolder\" + it.App.Path, px) : null;
        if (img == null && it.Exe != null) img = ShellIcons.GetCrisp(it.Exe, px);
        _icons[it.Key] = img;
        return img;
    }

    ContextMenu Menu(Item it)
    {
        var m = new ContextMenu();
        var s = _hub.Settings;
        if (it.App != null)
        {
            var pin = new MenuItem { Header = it.Pinned ? "Unpin" : "Keep in the bar" };
            pin.Click += (_, _) =>
            {
                if (it.Pinned) s.DockPins.RemoveAll(n => n.Equals(it.App.Name, StringComparison.OrdinalIgnoreCase));
                else if (!s.DockPins.Contains(it.App.Name)) s.DockPins.Add(it.App.Name);
                s.Save();
                Refresh();
            };
            m.Items.Add(pin);
        }
        var hide = new MenuItem { Header = "Remove from the bar" };
        hide.Click += (_, _) =>
        {
            if (it.App != null) s.DockPins.RemoveAll(n => n.Equals(it.App.Name, StringComparison.OrdinalIgnoreCase));
            s.HiddenDockApps.Add(it.Exe ?? it.Key);
            if (it.App != null) s.HiddenDockApps.Add(it.App.Name);
            s.Save();
            Refresh();
        };
        m.Items.Add(hide);
        if (it.Wins.Count > 0)
        {
            m.Items.Add(new Separator());
            var close = new MenuItem { Header = it.Wins.Count > 1 ? "Close all windows" : "Close window" };
            close.Click += (_, _) => { foreach (var w in it.Wins) PostMessage(w.Hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); };
            m.Items.Add(close);
        }
        return m;
    }

    void Refresh() { _signature = ""; Poll(); }

    // ---------------- clicking ----------------

    void Click(Item it)
    {
        if (it.Wins.Count == 0)
        {
            if (it.App != null) AppCatalog.Launch(it.App);
            else if (it.Exe != null) Process.Start(new ProcessStartInfo(it.Exe) { UseShellExecute = true });
            return;
        }
        var fg = GetForegroundWindow();
        int i = it.Wins.FindIndex(w => w.Hwnd == fg);
        if (i >= 0 && it.Wins.Count == 1) { ShowWindow(fg, 6 /* SW_MINIMIZE */); return; } // like the taskbar
        Focus(it.Wins[(i + 1) % it.Wins.Count].Hwnd);                                       // several: next one
        Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Background);
    }

    static void Focus(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, 9 /* SW_RESTORE */);
        keybd_event(0x12, 0, 0, UIntPtr.Zero);   // a quick Alt tap lets Windows hand over focus
        keybd_event(0x12, 0, 2, UIntPtr.Zero);
        Native.SetForegroundWindow(h);
    }

    // ---------------- matching apps ----------------

    AppEntry? AppFor(string exe)
    {
        if (_exeApp.TryGetValue(exe, out var hit)) return hit;
        if (!_hub.Apps.IsLoaded) return null;
        var app = _hub.Apps.All.FirstOrDefault(a => a.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                                                     Path.GetFileName(a.Path).Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase))
               ?? _hub.Apps.All.FirstOrDefault(a => SameApp(a, exe));
        _exeApp[exe] = app;
        return app;
    }

    string Describe(string exe)
    {
        if (_desc.TryGetValue(exe, out var d)) return d;
        try { d = FileVersionInfo.GetVersionInfo(exe).FileDescription ?? ""; } catch { d = ""; }
        if (d.Length == 0) d = Path.GetFileNameWithoutExtension(exe);
        return _desc[exe] = d;
    }

    /// <summary>Start-menu entry and running program are the same app? Compares exe names and the exe's own description.</summary>
    bool SameApp(AppEntry app, string exe)
    {
        string stem = Path.GetFileNameWithoutExtension(exe);
        if (app.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileName(app.Path).Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase);
        if (stem.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return app.Name.Equals("File Explorer", StringComparison.OrdinalIgnoreCase);
        string desc = Describe(exe);
        return app.Name.Equals(desc, StringComparison.OrdinalIgnoreCase) || app.Name.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
               (desc.Length > 3 && app.Name.Contains(desc, StringComparison.OrdinalIgnoreCase)) ||
               (stem.Length > 3 && app.Path.Contains(stem, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------- open windows ----------------

    List<Win> OpenWindows()
    {
        var found = new List<Win>();
        EnumWindows((h, _) =>
        {
            if (h == _hwnd || !IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
            if (GetWindowTextLength(h) == 0) return true;
            string exe = UsageTracker.ProcessPath(h);
            if (exe.Length > 0) found.Add(new Win(h, exe));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
