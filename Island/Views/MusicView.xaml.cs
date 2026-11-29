using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Services;

namespace Island.Views;

public partial class MusicView : UserControl
{
    MediaService? _m;
    LyricsService? _lyrics;
    Settings? _settings;
    Action? _lyricsSwitched;
    bool _binding;
    int _lyricIndex = int.MinValue;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public MusicView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => { UpdateProgress(); UpdateLyrics(); };
        Progress.ValueChanging += v =>
        {
            if (_m != null) PosText.Text = Fmt(TimeSpan.FromTicks((long)(_m.Duration.Ticks * v)));
        };
        Progress.ValueCommitted += v => { if (_m != null) _ = _m.SeekAsync(v); };
    }

    public void Bind(MediaService m, LyricsService lyrics, Settings settings, Action lyricsSwitched)
    {
        _m = m;
        _lyrics = lyrics;
        _settings = settings;
        _lyricsSwitched = lyricsSwitched;
        _binding = true;
        LyricsBtn.IsChecked = settings.LyricsEnabled;
        _binding = false;
        lyrics.Changed += () => Dispatcher.InvokeAsync(() => { _lyricIndex = int.MinValue; UpdateLyrics(); });
        Update();
    }

    void Lyrics_Toggled(object sender, RoutedEventArgs e)
    {
        if (_binding || _settings == null) return;
        _settings.LyricsEnabled = LyricsBtn.IsChecked == true;
        _settings.Save();
        _lyricIndex = int.MinValue;
        _lyricsSwitched?.Invoke();
        UpdateLyrics();
    }

    void UpdateLyrics()
    {
        bool on = _settings?.LyricsEnabled == true && _m?.HasSession == true && _lyrics != null;
        InfoPanel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        LyricsPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        var l = _lyrics!;
        if (l.Loading) { Show("Finding lyrics…", $"{_m!.Title}"); return; }
        if (!l.HasSynced)
        {
            Show(l.Plain != null ? "Only unsynced lyrics found" : "No lyrics found for this song", _m!.Title);
            return;
        }
        int i = l.IndexAt(_m!.Position);
        if (i == _lyricIndex) return;
        _lyricIndex = i;
        var lines = l.Lines!;
        string now = i < 0 ? "♪" : lines[i].Text.Length > 0 ? lines[i].Text : "♪";
        string next = i + 1 < lines.Count ? lines[i + 1].Text : "";
        Show(now, next);
    }

    void Show(string now, string next)
    {
        LyricNow.Text = now;
        LyricNext.Text = next;
    }

    /// <summary>Progress only ticks while the card is open on this tab.</summary>
    public void SetActive(bool on)
    {
        if (on) { Update(); _timer.Start(); }
        else _timer.Stop();
    }

    public void Update()
    {
        var m = _m;
        bool has = m != null && m.HasSession;
        Empty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        Main.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has) return;

        AppName.Text = m!.AppName.ToUpperInvariant();
        TitleText.Text = m.Title;
        ArtistText.Text = m.Artist;
        ArtistText.Visibility = m.Artist.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (m.Art != null)
        {
            ArtImage.Background = new ImageBrush(m.Art) { Stretch = Stretch.UniformToFill };
            ArtPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            ArtImage.Background = null;
            ArtPlaceholder.Visibility = Visibility.Visible;
        }

        PlayBtn.Content = m.IsPlaying ? "" : "";
        var accent = new SolidColorBrush(m.Accent);
        accent.Freeze();
        Progress.Accent = accent;

        var timeline = m.Duration > TimeSpan.Zero ? Visibility.Visible : Visibility.Hidden;
        Progress.Visibility = timeline;
        Times.Visibility = timeline;
        UpdateProgress();
        _lyricIndex = int.MinValue;
        UpdateLyrics();
    }

    void UpdateProgress()
    {
        var m = _m;
        if (m == null || m.Duration <= TimeSpan.Zero) return;
        var pos = m.Position;
        if (!Progress.IsDragging)
        {
            Progress.Value = pos.TotalSeconds / m.Duration.TotalSeconds;
            PosText.Text = Fmt(pos);
        }
        DurText.Text = Fmt(m.Duration);
    }

    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    void Prev_Click(object sender, RoutedEventArgs e) { if (_m != null) _ = _m.PreviousAsync(); }
    void Play_Click(object sender, RoutedEventArgs e) { if (_m != null) _ = _m.PlayPauseAsync(); }
    void Next_Click(object sender, RoutedEventArgs e) { if (_m != null) _ = _m.NextAsync(); }
}
