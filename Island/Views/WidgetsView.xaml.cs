using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Island.Services;

namespace Island.Views;

public partial class WidgetsView : UserControl
{
    public sealed record WorldRow(string City, string Offset, string Time);

    Hub? _hub;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    List<string> _photos = new();
    int _photoIndex = -1, _ticks;

    static readonly string[] PhotoExt = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };

    public WidgetsView()
    {
        InitializeComponent();
        Host.MakeTypable(CityInput);
        Host.MakeTypable(TodoInput);
        _timer.Tick += (_, _) => Tick();
        // Only spend CPU while the tab is actually on screen.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _hub != null) { _ticks = 0; Tick(); _timer.Start(); }
            else _timer.Stop();
        };
    }

    public void Bind(Hub hub)
    {
        _hub = hub;
        TodoList.ItemsSource = hub.Todos.Items;
        hub.Todos.Items.CollectionChanged += (_, _) => UpdateClearDone();
        foreach (var t in hub.Todos.Items) t.PropertyChanged += (_, _) => UpdateClearDone();
        hub.Todos.Items.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null) foreach (TodoItem t in e.NewItems) t.PropertyChanged += (_, _) => UpdateClearDone();
        };
        UpdateClearDone();
        LoadPhotos();
        ShowWeather();
    }

    void Tick()
    {
        if (_hub == null) return;
        var now = DateTime.Now;
        var inv = CultureInfo.InvariantCulture;

        DayText.Text = now.ToString("dddd", inv).ToUpperInvariant();
        DateText.Text = now.ToString("d MMMM", inv);
        ClockText.Text = now.ToString("h:mm", inv);
        AmPmText.Text = now.ToString("tt", inv);
        WeekText.Text = $"Week {ISOWeek.GetWeekOfYear(now)} · day {now.DayOfYear}";

        if (_ticks % 5 == 0) WorldList.ItemsSource = WorldRows(now);
        if (_ticks % 2 == 0) UpdateStats();
        if (_ticks % 8 == 0 && _ticks > 0) NextPhoto();
        if (_ticks % 60 == 0) _ = RefreshWeather(false);
        _ticks++;
    }

    // ---------------- world clock ----------------

    List<WorldRow> WorldRows(DateTime now)
    {
        var rows = new List<WorldRow>();
        var utc = now.ToUniversalTime();
        foreach (var id in _hub!.Settings.WorldClocks.Take(3))
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(id);
                var t = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
                double diff = (t - now).TotalHours;
                string day = t.Date > now.Date ? "Tomorrow" : t.Date < now.Date ? "Yesterday" : "Today";
                string off = Math.Abs(diff) < 0.01 ? "Same time" : $"{day} {(diff > 0 ? "+" : "−")}{FmtHours(Math.Abs(diff))}";
                rows.Add(new WorldRow(CityFor(id), off, t.ToString("h:mm tt", CultureInfo.InvariantCulture)));
            }
            catch { }
        }
        return rows;
    }

    static string FmtHours(double h) => h % 1 == 0 ? $"{h:0}h" : $"{Math.Floor(h):0}:{(h % 1) * 60:00}";

    static string CityFor(string id) => id switch
    {
        "GMT Standard Time" => "London",
        "Eastern Standard Time" => "New York",
        "Pacific Standard Time" => "San Francisco",
        "Central Standard Time" => "Chicago",
        "Tokyo Standard Time" => "Tokyo",
        "India Standard Time" => "Delhi",
        "Arabian Standard Time" => "Dubai",
        "Singapore Standard Time" => "Singapore",
        "AUS Eastern Standard Time" => "Sydney",
        "W. Europe Standard Time" => "Berlin",
        "Romance Standard Time" => "Paris",
        "China Standard Time" => "Beijing",
        _ => id.Replace(" Standard Time", ""),
    };

    // ---------------- system stats ----------------

    void UpdateStats()
    {
        var st = _hub!.Stats;
        double cpu = st.Cpu();
        CpuBar.Value = cpu;
        CpuText.Text = $"{cpu:0}%";

        var (mp, used, total) = st.Memory();
        MemBar.Value = mp;
        MemText.Text = $"{used:0.0} / {total:0} GB";

        var bat = st.Battery();
        if (bat is { } b)
        {
            ThirdLabel.Text = b.charging ? "Battery · charging" : "Battery";
            ThirdBar.Value = b.percent;
            ThirdBar.Foreground = b.percent <= 20 && !b.charging ? Brushes.OrangeRed : new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
            ThirdText.Text = b.left is { } l && !b.charging ? $"{b.percent}% · {(int)l.TotalHours}h {l.Minutes}m" : $"{b.percent}%";
        }
        else if (_ticks % 30 == 0)
        {
            var (dp, free) = st.Disk("C");
            ThirdLabel.Text = "Disk C:";
            ThirdBar.Value = dp;
            ThirdText.Text = $"{free:0} GB free";
        }
    }

    // ---------------- weather ----------------

    void ShowWeather()
    {
        var s = _hub!.Settings;
        bool has = s.WeatherCity.Length > 0;
        WeatherSetup.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        WeatherNow.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has) return;
        CityName.Content = s.WeatherCity;
        var w = _hub.Weather.Current;
        if (w == null) { TempText.Text = "--°"; CondText.Text = "Loading…"; HiLoText.Text = ""; WeatherGlyph.Text = ""; return; }
        var (text, glyph) = WeatherService.Describe(w.Code, w.IsDay);
        TempText.Text = $"{Math.Round(w.Temp):0}°";
        CondText.Text = text;
        WeatherGlyph.Text = glyph;
        HiLoText.Text = $"H {Math.Round(w.High):0}°  L {Math.Round(w.Low):0}°  · feels {Math.Round(w.Feels):0}°";
    }

    async System.Threading.Tasks.Task RefreshWeather(bool force)
    {
        if (_hub == null || _hub.Settings.WeatherCity.Length == 0) return;
        await _hub.Weather.RefreshAsync(_hub.Settings, force);
        ShowWeather();
    }

    async void CityInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _hub == null) return;
        e.Handled = true;
        var city = CityInput.Text.Trim();
        if (city.Length == 0) return;
        CityInput.IsEnabled = false;
        var found = await WeatherService.GeocodeAsync(city);
        CityInput.IsEnabled = true;
        if (found == null)
        {
            // Keep what was typed so a typo can be fixed; say what went wrong where there's room.
            WeatherHint.Text = $"Couldn't find “{city}”. Check the spelling, or you may be offline.";
            WeatherHint.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x9F, 0x0A));
            CityInput.Focus();
            CityInput.SelectAll();
            return;
        }
        WeatherHint.Text = "Free Open-Meteo forecast. Only the city is sent.";
        WeatherHint.Foreground = (System.Windows.Media.Brush)FindResource("Sub");
        var s = _hub.Settings;
        (s.WeatherCity, s.WeatherLat, s.WeatherLon) = found.Value;
        s.Save();
        CityInput.Text = "";
        ShowWeather();
        await RefreshWeather(true);
    }

    void CityName_Click(object sender, RoutedEventArgs e)
    {
        if (_hub == null) return;
        _hub.Settings.WeatherCity = "";
        _hub.Settings.Save();
        CityInput.Tag = "e.g. Delhi";
        ShowWeather();
    }

    // ---------------- to-do ----------------

    void TodoInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _hub == null) return;
        e.Handled = true;
        _hub.Todos.Add(TodoInput.Text);
        TodoInput.Text = "";
    }

    void ClearDone_Click(object sender, RoutedEventArgs e) => _hub?.Todos.ClearDone();

    void UpdateClearDone()
    {
        ClearDoneBtn.Visibility = _hub != null && _hub.Todos.Items.Any(t => t.Done) ? Visibility.Visible : Visibility.Collapsed;
        TodoEmpty.Visibility = _hub != null && _hub.Todos.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- photos ----------------

    void LoadPhotos()
    {
        _photos.Clear();
        var dir = _hub!.Settings.PhotosFolder;
        try
        {
            if (dir.Length > 0 && Directory.Exists(dir))
                _photos = Directory.EnumerateFiles(dir)
                                   .Where(f => PhotoExt.Contains(Path.GetExtension(f).ToLowerInvariant()))
                                   .Take(500).OrderBy(_ => Random.Shared.Next()).ToList();
        }
        catch (Exception ex) { App.Log(ex); }
        PhotoEmpty.Visibility = _photos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PhotoCard.Width = _photos.Count == 0 ? 166 : 210;
        _photoIndex = -1;
        NextPhoto();
    }

    void NextPhoto()
    {
        if (_photos.Count == 0) { PhotoImage.Background = null; return; }
        for (int tries = 0; tries < 5; tries++)
        {
            _photoIndex = (_photoIndex + 1) % _photos.Count;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(_photos[_photoIndex]);
                bmp.DecodePixelWidth = 420; // small in memory
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                PhotoImage.Background = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                return;
            }
            catch { }
        }
    }

    void Photo_Click(object sender, MouseButtonEventArgs e)
    {
        if (_hub == null) return;
        if (_photos.Count > 0 && (Keyboard.Modifiers & ModifierKeys.Control) == 0) { NextPhoto(); return; }
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Pick a photos folder (Ctrl+click the card to change it later)" };
        if (dlg.ShowDialog() == true)
        {
            _hub.Settings.PhotosFolder = dlg.FolderName;
            _hub.Settings.Save();
            LoadPhotos();
        }
    }

    // ---------------- horizontal scrolling with the wheel ----------------

    void Scroller_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && IsInsideVerticalList(d)) return;
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    bool IsInsideVerticalList(DependencyObject d)
    {
        while (d != null && d != Scroller)
        {
            if (d is ScrollViewer sv && sv.ScrollableHeight > 0) return true;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }
}
