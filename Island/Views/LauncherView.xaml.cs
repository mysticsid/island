using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Island.Services;

namespace Island.Views;

public partial class LauncherView : UserControl
{
    AppCatalog? _apps;
    Settings? _s;
    List<AppEntry> _shown = new();

    const int MaxShown = 120;

    static readonly string[] DefaultPins =
    {
        "File Explorer", "Settings", "Google Chrome", "Brave", "Microsoft Edge", "Firefox", "Spotify",
        "Visual Studio Code", "Terminal", "Notepad", "Calculator", "Snipping Tool", "Paint", "WhatsApp",
    };

    public LauncherView()
    {
        InitializeComponent();
        Host.MakeTypable(Search);
    }

    public void Bind(AppCatalog apps, Settings s)
    {
        _apps = apps;
        _s = s;
        apps.Loaded += OnLoaded;
        if (apps.IsLoaded) OnLoaded();
    }

    void OnLoaded()
    {
        if (_apps == null || _s == null) return;
        if (!_s.PinsInitialized)
        {
            _s.PinnedApps = DefaultPins.Where(n => _apps.All.Any(a => a.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
                                       .Take(10).ToList();
            _s.PinsInitialized = true;
            _s.Save();
        }
        var pins = new HashSet<string>(_s.PinnedApps, StringComparer.OrdinalIgnoreCase);
        foreach (var a in _apps.All) a.Pinned = pins.Contains(a.Name);
        Refresh();
    }

    public void OnShown()
    {
        Search.Text = "";
        Scroller.ScrollToHorizontalOffset(0);
    }

    void Refresh()
    {
        if (_apps == null || _s == null) return;
        if (!_apps.IsLoaded) { Status.Text = "Loading apps…"; Status.Visibility = Visibility.Visible; return; }

        string q = Search.Text.Trim();
        if (q.Length == 0)
        {
            // Pinned first (in pin order), then everything else A–Z.
            var pinned = _s.PinnedApps.Select(n => _apps.All.FirstOrDefault(a => a.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
                                      .Where(a => a != null).Cast<AppEntry>();
            _shown = pinned.Concat(_apps.All.Where(a => !a.Pinned)).Take(MaxShown).ToList();
        }
        else _shown = _apps.Search(q).Take(MaxShown).ToList();

        Tiles.ItemsSource = _shown;
        Scroller.ScrollToHorizontalOffset(0);
        Status.Text = q.Length > 0 ? $"No app called “{q}”" : "No apps found";
        Status.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Hint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Search_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _shown.Count > 0 && Search.Text.Trim().Length > 0)
        {
            Launch(_shown[0]);
            e.Handled = true;
        }
    }

    void Launch(AppEntry a)
    {
        AppCatalog.Launch(a);
        Search.Text = "";
        Host.CloseIsland?.Invoke();
    }

    void Tile_Click(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is AppEntry a) Launch(a);
    }

    void Tile_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_s == null || ((FrameworkElement)sender).DataContext is not AppEntry a) return;
        a.Pinned = !a.Pinned;
        if (a.Pinned) _s.PinnedApps.Add(a.Name);
        else _s.PinnedApps.RemoveAll(n => n.Equals(a.Name, StringComparison.OrdinalIgnoreCase));
        _s.Save();
        if (Search.Text.Trim().Length == 0) Refresh();
        e.Handled = true;
    }

    void Scroller_Wheel(object sender, MouseWheelEventArgs e)
    {
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }
}
