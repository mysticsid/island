using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Island.Services;

namespace Island;

/// <summary>One place for every option. Changes apply straight away.</summary>
public partial class SettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    public sealed class TabRow : INotifyPropertyChanged
    {
        public string Name { get; init; } = "";
        bool _visible;
        public bool Visible { get => _visible; set { _visible = value; PropertyChanged?.Invoke(this, new(nameof(Visible))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public static readonly string[] AllTabs =
        { "Music", "Widgets", "Calendar", "Reminders", "Focus", "Apps", "Activity", "Chat", "Web", "Shelf", "Clipboard", "Controls" };

    static SettingsWindow? _open;
    readonly Settings _s;
    readonly Action<string> _apply;
    readonly ObservableCollection<TabRow> _tabs = new();
    bool _loading = true;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void ShowSingle(Settings s, Action<string> apply)
    {
        WebDrawer.CloseIfOpen(); // the drawer floats on top; get it out of the way
        if (_open != null) { _open.Activate(); return; }
        _open = new SettingsWindow(s, apply);
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
    }

    SettingsWindow(Settings s, Action<string> apply)
    {
        InitializeComponent();
        _s = s;
        _apply = apply;
        SourceInitialized += (_, _) =>
        {
            int dark = 1; // dark title bar
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        try
        {
            AppIcon.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Island.ico")));
        }
        catch { AppIcon.Visibility = Visibility.Collapsed; }

        ShapeBox.SelectedIndex = s.Shape == "notch" ? 1 : 0;
        ThemeBox.SelectedIndex = s.Theme switch { "glass" => 1, "frost" => 2, "album" => 3, _ => 0 };
        SizeBox.SelectedIndex = s.Scale < 0.95 ? 0 : s.Scale > 1.05 ? 2 : 1;
        OptNotif.IsChecked = s.NotificationsEnabled;
        OptAgents.IsChecked = s.AgentStatus;
        OptReserve.IsChecked = s.ReserveTop;
        OptTuck.IsChecked = s.AutoTuck;
        OptLyrics.IsChecked = s.LyricsInPill;
        OptGame.IsChecked = s.GameStrip;
        OptDock.IsChecked = s.DockEnabled;
        OptReplaceTaskbar.IsChecked = s.ReplaceTaskbar;
        OptDockAutoHide.IsChecked = s.DockAutoHide;
        DockOptions.Visibility = s.DockEnabled ? Visibility.Visible : Visibility.Collapsed;
        OptStartup.IsChecked = AutoStart.IsEnabled;
        foreach (var name in OrderedTabs(s)) _tabs.Add(new TabRow { Name = name, Visible = !s.HiddenTabs.Contains(name) });
        TabList.ItemsSource = _tabs;
        UpdateOffset();
        UpdateVideo();
        UpdateStartMenu();
        UpdateUpdates();
        Version.Text = $"Island {typeof(App).Assembly.GetName().Version?.ToString(3)} · {AppContext.BaseDirectory.TrimEnd('\\')}";
        _loading = false;
    }

    public static string[] OrderedTabs(Settings s) =>
        s.TabOrder.Where(AllTabs.Contains).Distinct().Concat(AllTabs.Where(t => !s.TabOrder.Contains(t))).ToArray();

    void Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        string what;
        if (sender == ShapeBox) { _s.Shape = ShapeBox.SelectedIndex == 1 ? "notch" : "island"; what = "shape"; }
        else if (sender == ThemeBox)
        {
            _s.Theme = ThemeBox.SelectedIndex switch { 1 => "glass", 2 => "frost", 3 => "album", _ => "black" };
            what = "theme";
        }
        else if (sender == SizeBox)
        {
            _s.Scale = SizeBox.SelectedIndex switch { 0 => 0.9, 2 => 1.15, _ => 1.0 };
            what = "scale";
        }
        else if (sender == OptStartup) { AutoStart.Set(OptStartup.IsChecked == true); return; }
        else if (sender == OptReserve) { _s.ReserveTop = OptReserve.IsChecked == true; what = "reserve"; }
        else if (sender == OptDockAutoHide) { _s.DockAutoHide = OptDockAutoHide.IsChecked == true; what = "features"; }
        else if (sender == OptReplaceTaskbar) { _s.ReplaceTaskbar = OptReplaceTaskbar.IsChecked == true; what = "dock"; }
        else if (sender == OptTuck) { _s.AutoTuck = OptTuck.IsChecked == true; what = "tuck"; }
        else
        {
            _s.NotificationsEnabled = OptNotif.IsChecked == true;
            _s.AgentStatus = OptAgents.IsChecked == true;
            _s.LyricsInPill = OptLyrics.IsChecked == true;
            _s.GameStrip = OptGame.IsChecked == true;
            _s.DockEnabled = OptDock.IsChecked == true;
            what = sender == OptDock ? "dock" : "features";
            DockOptions.Visibility = _s.DockEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
        _s.Save();
        _apply(what);
    }

    // ---- updates ----

    void UpdateUpdates()
    {
        var u = App.Updates;
        UpdateText.Text = u.Status.Length > 0 ? u.Status
            : $"Version {Services.UpdateService.Current.ToString(3)} · updates itself from github.com/{Services.UpdateService.Repo}";
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        UpdateBtn.IsEnabled = false;
        UpdateText.Text = "Checking…";
        await App.Updates.CheckAsync();
        UpdateUpdates();
        UpdateBtn.IsEnabled = true;
    }

    // ---- position ----

    void Nudge(double dx)
    {
        // Same limit the island itself uses, so the label never says it moved further than it can.
        double max = Math.Max(0, Math.Floor((SystemParameters.PrimaryScreenWidth - Math.Ceiling(700 * Math.Clamp(_s.Scale, 0.8, 1.3))) / 2));
        _s.OffsetX = Math.Clamp(_s.OffsetX + dx, -max, max);
        _s.Save();
        UpdateOffset();
        _apply("position");
    }

    void Left_Click(object sender, RoutedEventArgs e) => Nudge(-80);
    void Right_Click(object sender, RoutedEventArgs e) => Nudge(80);
    void Centre_Click(object sender, RoutedEventArgs e) { _s.OffsetX = 0; Nudge(0); }

    void UpdateOffset() => OffsetText.Text = _s.OffsetX == 0 ? "Centred" : $"{Math.Abs(_s.OffsetX):0} px {(_s.OffsetX < 0 ? "left" : "right")} of centre";

    // ---- tabs ----

    void SaveTabs()
    {
        _s.TabOrder = _tabs.Select(t => t.Name).ToList();
        _s.HiddenTabs = _tabs.Where(t => !t.Visible).Select(t => t.Name).ToList();
        if (_s.HiddenTabs.Count == _tabs.Count) { _tabs[0].Visible = true; _s.HiddenTabs.Remove(_tabs[0].Name); } // keep at least one
        _s.Save();
        _apply("tabs");
    }

    void TabVisible_Click(object sender, RoutedEventArgs e) => SaveTabs();

    void Move(object sender, int dir)
    {
        if (((FrameworkElement)sender).DataContext is not TabRow row) return;
        int i = _tabs.IndexOf(row), j = i + dir;
        if (j < 0 || j >= _tabs.Count) return;
        _tabs.Move(i, j);
        SaveTabs();
    }

    void Up_Click(object sender, RoutedEventArgs e) => Move(sender, -1);
    void Down_Click(object sender, RoutedEventArgs e) => Move(sender, 1);

    // ---- wallpaper ----

    void UpdateVideo()
    {
        VideoName.Text = _s.WallpaperVideo.Length > 0 ? Path.GetFileName(_s.WallpaperVideo) : "No video chosen";
        VideoToggle.Content = _s.WallpaperEnabled ? "Turn off" : "Turn on";
        VideoToggle.IsEnabled = _s.WallpaperVideo.Length > 0 && File.Exists(_s.WallpaperVideo);
    }

    void ChooseVideo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Videos|*.mp4;*.wmv;*.mov;*.m4v|All files|*.*", Title = "Pick a video for your wallpaper" };
        if (dlg.ShowDialog(this) != true) return;
        _s.WallpaperVideo = dlg.FileName;
        _s.WallpaperEnabled = true;
        _s.Save();
        UpdateVideo();
        _apply("wallpaper");
    }

    void VideoToggle_Click(object sender, RoutedEventArgs e)
    {
        _s.WallpaperEnabled = !_s.WallpaperEnabled;
        _s.Save();
        UpdateVideo();
        _apply("wallpaper");
    }

    // ---- app ----

    void UpdateStartMenu() => StartMenuBtn.Content = StartMenu.Exists ? "Remove shortcut" : "Add shortcut";

    void StartMenu_Click(object sender, RoutedEventArgs e)
    {
        if (StartMenu.Exists) StartMenu.Remove();
        else StartMenu.Add();
        UpdateStartMenu();
    }

    void Data_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ClipboardService.DataDir);
            Process.Start("explorer.exe", ClipboardService.DataDir);
        }
        catch (Exception ex) { App.Log(ex); }
    }
}

/// <summary>Start menu shortcut, only made when you ask for it.</summary>
public static class StartMenu
{
    static string LinkPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Island.lnk");

    public static bool Exists => File.Exists(LinkPath);

    public static void Add()
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell")!;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic link = shell.CreateShortcut(LinkPath);
            link.TargetPath = Environment.ProcessPath;
            link.WorkingDirectory = AppContext.BaseDirectory;
            link.Description = "Island: dynamic island for Windows";
            link.IconLocation = Environment.ProcessPath + ",0";
            link.Save();
            Marshal.FinalReleaseComObject(link);
            Marshal.FinalReleaseComObject(shell);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public static void Remove()
    {
        try { File.Delete(LinkPath); } catch (Exception ex) { App.Log(ex); }
    }
}
