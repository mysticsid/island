using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Island.Controls;
using Island.Services;

namespace Island;

/// <summary>
/// Island's own dock. Rest the mouse at the bottom centre of the screen and it slides up:
/// pinned apps on the left, open windows on the right. The Windows taskbar is left alone.
/// </summary>
public sealed class DockWindow : Window
{
    readonly Hub _hub;
    readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
    readonly Border _plate;
    readonly TranslateTransform _slide = new();
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(120) };
    bool _enabled, _shown;
    int _dwell, _away, _hotPhysicalTop;
    IntPtr _hwnd;
    readonly Dictionary<string, BitmapCacheEntry> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    sealed record BitmapCacheEntry(ImageSource? Image);
    sealed record RunningApp(IntPtr Hwnd, string Exe, string Title, int Count);

    const double IconSize = 44, Pad = 8;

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
        Title = "Island dock";

        _plate = new Border
        {
            CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x16, 0x16, 0x1A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(Pad, Pad, Pad, Pad + 2),
            Margin = new Thickness(24, 30, 24, 14), // room for the magnified icons and the shadow
            Child = _row,
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.45 },
            RenderTransform = _slide,
        };
        Content = _plate;
        _poll.Tick += (_, _) => Poll();
        MouseLeave += (_, _) => _away = 0;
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
        if (on) _poll.Start();
        else { _poll.Stop(); HideDock(true); }
    }

    // ---------------- reveal / hide ----------------

    void Poll()
    {
        if (!Native.GetCursorPos(out var p)) return;
        if (!_shown && p.Y < _hotPhysicalTop) { _dwell = 0; return; } // cursor nowhere near the bottom: nothing to do
        var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow ?? this);
        _hotPhysicalTop = (int)((SystemParameters.WorkArea.Bottom - 4) * dpi.DpiScaleY);
        double x = p.X / dpi.DpiScaleX, y = p.Y / dpi.DpiScaleY;
        var wa = SystemParameters.WorkArea;
        double cx = wa.Left + wa.Width / 2;

        if (!_shown)
        {
            bool inHot = Math.Abs(x - cx) < 220 && y >= wa.Bottom - 3 && y <= wa.Bottom + 3;
            // Not while a game or video is full-screen (only asked when the cursor is there: the check isn't free).
            if (inHot && Native.QueryState(out int st) && st is 2 or 3 or 4) inHot = false;
            _dwell = inHot ? _dwell + 1 : 0;
            if (_dwell >= 3) { _dwell = 0; ShowDock(); } // ~0.35 s of resting there
            return;
        }

        // Stay open while the cursor is on the dock or travelling between it and the screen edge.
        bool over = x >= Left - 10 && x <= Left + ActualWidth + 10 && y >= Top + 20 && y <= wa.Bottom + 6
                 || Math.Abs(x - cx) < 220 && y >= Top + ActualHeight - 4;
        _away = over || Mouse.Captured != null ? 0 : _away + 1;
        if (_away >= 4) HideDock(false);
    }

    void ShowDock()
    {
        Build();
        if (!IsVisible) Show();
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = DockBottom() - ActualHeight;
        _shown = true;
        _away = 0;
        Opacity = 1;
        _slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(ActualHeight, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = new SpringEase(9, 10) });
        _plate.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }

    void HideDock(bool now)
    {
        if (!_shown) { if (now && IsVisible) Hide(); return; }
        _shown = false;
        if (now) { Hide(); return; }
        var a = new DoubleAnimation(0, ActualHeight, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        a.Completed += (_, _) => { if (!_shown) { Hide(); _row.Children.Clear(); } };
        _slide.BeginAnimation(TranslateTransform.YProperty, a);
        _plate.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)));
    }

    // ---------------- content ----------------

    void Build()
    {
        _row.Children.Clear();
        var running = RunningApps();
        var pins = _hub.Settings.PinnedApps
            .Select(n => _hub.Apps.All.FirstOrDefault(a => a.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
            .Where(a => a != null).Cast<AppEntry>().ToList();
        var claimed = new HashSet<RunningApp>();
        foreach (var app in pins)
        {
            // A pinned app that's open gets a dot and switches to its window instead of opening a new one.
            var win = running.FirstOrDefault(r => !claimed.Contains(r) && SameApp(app, r));
            if (win != null) claimed.Add(win);
            _row.Children.Add(Tile(app.Icon ?? ShellIcons.Get(@"shell:AppsFolder\" + app.Path, 48), app.Name, win != null,
                () => { if (win != null) Activate(win.Hwnd); else AppCatalog.Launch(app); }));
        }

        var others = running.Where(r => !claimed.Contains(r)).ToList();
        if (pins.Count > 0 && others.Count > 0)
            _row.Children.Add(new Border { Width = 1, Height = IconSize - 10, Margin = new Thickness(8, 0, 8, 5), VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)) });
        foreach (var r in others)
            _row.Children.Add(Tile(IconFor(r.Exe), r.Count > 1 ? $"{r.Title}  ({r.Count} windows)" : r.Title, true, () => Activate(r.Hwnd)));

        if (_row.Children.Count == 0)
            _row.Children.Add(new TextBlock { Text = "Pin apps from the island's Apps tab", Foreground = Brushes.White, Opacity = 0.7, Margin = new Thickness(12, 10, 12, 10), FontSize = 12.5 });
    }

    readonly Dictionary<string, string> _descCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Start-menu entry and open window are the same app? Compares exe names and the exe's own description.</summary>
    bool SameApp(AppEntry app, RunningApp r)
    {
        string stem = Path.GetFileNameWithoutExtension(r.Exe);
        if (app.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileName(app.Path).Equals(Path.GetFileName(r.Exe), StringComparison.OrdinalIgnoreCase);
        if (!_descCache.TryGetValue(r.Exe, out var desc))
        {
            try { desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(r.Exe).FileDescription ?? ""; } catch { desc = ""; }
            _descCache[r.Exe] = desc;
        }
        if (stem.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return app.Name.Equals("File Explorer", StringComparison.OrdinalIgnoreCase);
        return app.Name.Equals(desc, StringComparison.OrdinalIgnoreCase) || app.Name.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
               (desc.Length > 3 && app.Name.Contains(desc, StringComparison.OrdinalIgnoreCase)) ||
               app.Path.Contains(stem, StringComparison.OrdinalIgnoreCase) && stem.Length > 3;
    }

    /// <summary>Where the dock's bottom edge goes: above the taskbar, even an auto-hiding one.</summary>
    static double DockBottom()
    {
        var wa = SystemParameters.WorkArea;
        var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
        if (SHAppBarMessage(5 /* ABM_GETTASKBARPOS */, ref abd) != IntPtr.Zero && abd.uEdge == 3 /* bottom */)
        {
            var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow!);
            double top = abd.rc.Top / dpi.DpiScaleY;
            if (top < wa.Bottom) return top;
        }
        return wa.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public RECT rc; public IntPtr lParam; }
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);

    ImageSource? IconFor(string exe)
    {
        if (_iconCache.TryGetValue(exe, out var hit)) return hit.Image;
        var img = ShellIcons.Get(exe, 48);
        _iconCache[exe] = new BitmapCacheEntry(img);
        return img;
    }

    FrameworkElement Tile(ImageSource? img, string tip, bool running, Action click)
    {
        var scale = new ScaleTransform(1, 1);
        var image = new Image
        {
            Source = img, Width = IconSize, Height = IconSize, Stretch = Stretch.Uniform,
            RenderTransformOrigin = new Point(0.5, 1), RenderTransform = scale,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var dot = new Border
        {
            Width = 4, Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 3, 0, 0),
            Background = running ? Brushes.White : Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Center,
        };
        var stack = new StackPanel { Margin = new Thickness(4, 0, 4, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = tip };
        if (img == null)
            stack.Children.Add(new Border { Width = IconSize, Height = IconSize, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255)),
                Child = new TextBlock { Text = tip.Length > 0 ? tip[..1] : "?", Foreground = Brushes.White, FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                RenderTransformOrigin = new Point(0.5, 1), RenderTransform = scale });
        else stack.Children.Add(image);
        stack.Children.Add(dot);

        void Grow(double to)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(to > 1 ? 260 : 200)) { EasingFunction = to > 1 ? new SpringEase(10, 12) : new CubicEase { EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }
        stack.MouseEnter += (_, _) => Grow(1.28);
        stack.MouseLeave += (_, _) => Grow(1);
        stack.MouseLeftButtonUp += (_, _) => { try { click(); } catch (Exception ex) { App.Log(ex); } HideDock(false); };
        return stack;
    }

    static void Activate(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);
        Native.SetForegroundWindow(hwnd);
    }

    // ---------------- open windows ----------------

    List<RunningApp> RunningApps()
    {
        var found = new List<(IntPtr h, string exe, string title)>();
        EnumWindows((h, _) =>
        {
            if (h == _hwnd || !IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == Environment.ProcessId) return true;
            string exe = ExePath(pid);
            // Store apps live inside ApplicationFrameHost: look at the real app window inside it.
            if (exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                EnumChildWindows(h, (c, _) =>
                {
                    GetWindowThreadProcessId(c, out uint cp);
                    if (cp != pid) { exe = ExePath(cp); return false; }
                    return true;
                }, IntPtr.Zero);
            }
            if (exe.Length == 0) return true;
            found.Add((h, exe, sb.ToString()));
            return true;
        }, IntPtr.Zero);

        return found.GroupBy(f => f.exe, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new RunningApp(g.First().h, g.Key, g.First().title, g.Count()))
                    .Take(14).ToList();
    }

    static string ExePath(uint pid)
    {
        var h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
}
