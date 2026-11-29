using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using GSession = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using GStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Island.Services;

/// <summary>
/// Now-playing from any app that reports to Windows' media controls
/// (Spotify, browsers, Apple Music, VLC...). Event driven, no polling.
/// Changed fires on a background thread.
/// </summary>
public sealed class MediaService
{
    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    GSession? _session;
    readonly List<GSession> _watched = new();
    readonly SemaphoreSlim _gate = new(1, 1);
    string _artKey = "";
    TimeSpan _pos, _dur;
    DateTimeOffset _stamp;

    public static readonly Color DefaultAccent = Color.FromRgb(0x0A, 0x84, 0xFF);

    public event Action? Changed;

    public bool HasSession => _session != null && Title.Length > 0;
    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public string AppName { get; private set; } = "";
    public bool IsPlaying { get; private set; }
    public BitmapSource? Art { get; private set; }
    public Color Accent { get; private set; } = DefaultAccent;
    public TimeSpan Duration => _dur;

    /// <summary>Estimated live position (apps only report position on change).</summary>
    public TimeSpan Position
    {
        get
        {
            var p = _pos;
            if (IsPlaying && _stamp != default) p += DateTimeOffset.Now - _stamp;
            if (_dur > TimeSpan.Zero && p > _dur) p = _dur;
            return p < TimeSpan.Zero ? TimeSpan.Zero : p;
        }
    }

    public async Task InitAsync()
    {
        _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _mgr.SessionsChanged += (_, _) => { Rewatch(); _ = PickAsync(); };
        _mgr.CurrentSessionChanged += (_, _) => _ = PickAsync();
        Rewatch();
        await PickAsync();
    }

    // Watch every session's play/pause so we can jump to whichever one is actually playing.
    void Rewatch()
    {
        if (_mgr == null) return;
        lock (_watched)
        {
            foreach (var s in _watched) s.PlaybackInfoChanged -= OnAnyPlayback;
            _watched.Clear();
            foreach (var s in _mgr.GetSessions())
            {
                s.PlaybackInfoChanged += OnAnyPlayback;
                _watched.Add(s);
            }
        }
    }

    void OnAnyPlayback(GSession s, PlaybackInfoChangedEventArgs a) => _ = PickAsync();
    void OnProps(GSession s, MediaPropertiesChangedEventArgs a) => _ = PickAsync();
    void OnTimeline(GSession s, TimelinePropertiesChangedEventArgs a) => _ = PickAsync();

    static GStatus? Status(GSession s)
    {
        try { return s.GetPlaybackInfo()?.PlaybackStatus; } catch { return null; }
    }

    async Task PickAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_mgr == null) return;
            var sessions = _mgr.GetSessions();
            var best = sessions.FirstOrDefault(s => Status(s) == GStatus.Playing)
                       ?? _mgr.GetCurrentSession()
                       ?? sessions.FirstOrDefault();

            if (!ReferenceEquals(best, _session) &&
                best?.SourceAppUserModelId != _session?.SourceAppUserModelId)
            {
                if (_session != null)
                {
                    _session.MediaPropertiesChanged -= OnProps;
                    _session.TimelinePropertiesChanged -= OnTimeline;
                }
                _session = best;
                if (_session != null)
                {
                    _session.MediaPropertiesChanged += OnProps;
                    _session.TimelinePropertiesChanged += OnTimeline;
                }
            }
            await RefreshAsync();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { _gate.Release(); }
    }

    async Task RefreshAsync()
    {
        var s = _session;
        if (s == null)
        {
            Title = Artist = AppName = "";
            IsPlaying = false;
            Art = null;
            _artKey = "";
            _dur = _pos = TimeSpan.Zero;
            Accent = DefaultAccent;
            Changed?.Invoke();
            return;
        }

        GlobalSystemMediaTransportControlsSessionMediaProperties? p = null;
        try { p = await s.TryGetMediaPropertiesAsync(); } catch { }

        IsPlaying = Status(s) == GStatus.Playing;
        try
        {
            var tl = s.GetTimelineProperties();
            _dur = tl.EndTime - tl.StartTime;
            _pos = tl.Position - tl.StartTime;
            _stamp = tl.LastUpdatedTime;
        }
        catch { _dur = _pos = TimeSpan.Zero; }

        Title = p?.Title ?? "";
        Artist = !string.IsNullOrEmpty(p?.Artist) ? p!.Artist : p?.AlbumArtist ?? "";
        AppName = FriendlyName(s.SourceAppUserModelId);

        // Apps often send the title first and the artwork a moment later.
        string key = Title + "|" + Artist;
        if (key != _artKey || (Art == null && p?.Thumbnail != null))
        {
            _artKey = key;
            Art = p?.Thumbnail != null ? await LoadArt(p.Thumbnail) : null;
            Accent = Art != null ? ComputeAccent(Art) : DefaultAccent;
        }
        Changed?.Invoke();
    }

    public async Task PlayPauseAsync()
    {
        try { if (_session != null) await _session.TryTogglePlayPauseAsync(); } catch (Exception ex) { App.Log(ex); }
    }

    public async Task NextAsync()
    {
        try { if (_session != null) await _session.TrySkipNextAsync(); } catch (Exception ex) { App.Log(ex); }
    }

    public async Task PreviousAsync()
    {
        try { if (_session != null) await _session.TrySkipPreviousAsync(); } catch (Exception ex) { App.Log(ex); }
    }

    public async Task SeekAsync(double fraction)
    {
        var s = _session;
        if (s == null || _dur <= TimeSpan.Zero) return;
        try
        {
            var tl = s.GetTimelineProperties();
            var target = tl.StartTime + TimeSpan.FromTicks((long)(_dur.Ticks * Math.Clamp(fraction, 0, 1)));
            _pos = target - tl.StartTime;
            _stamp = DateTimeOffset.Now;
            await s.TryChangePlaybackPositionAsync(target.Ticks);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    static string FriendlyName(string aumid)
    {
        var a = aumid.ToLowerInvariant();
        if (a.Contains("spotify")) return "Spotify";
        if (a.Contains("chrome")) return "Chrome";
        if (a.Contains("msedge")) return "Edge";
        if (a.Contains("firefox") || a.Contains("308046b0af4a39cb")) return "Firefox";
        if (a.Contains("brave")) return "Brave";
        if (a.Contains("opera")) return "Opera";
        if (a.Contains("applemusic")) return "Apple Music";
        if (a.Contains("zunemusic")) return "Media Player";
        if (a.Contains("vlc")) return "VLC";
        if (a.Contains("foobar")) return "foobar2000";
        var name = aumid;
        int bang = name.LastIndexOf('!');
        if (bang >= 0) name = name[(bang + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name;
    }

    static async Task<BitmapSource?> LoadArt(IRandomAccessStreamReference r)
    {
        try
        {
            using var ras = await r.OpenReadAsync();
            using var s = ras.AsStreamForRead();
            var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            ms.Position = 0;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 256;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    /// <summary>A lively colour from the artwork, weighted toward saturated pixels.</summary>
    static Color ComputeAccent(BitmapSource src)
    {
        try
        {
            var small = new TransformedBitmap(src, new ScaleTransform(24.0 / src.PixelWidth, 24.0 / src.PixelHeight));
            var conv = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);
            double r = 0, g = 0, b = 0, wt = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double B = px[i], G = px[i + 1], R = px[i + 2];
                double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B));
                double sat = max <= 0 ? 0 : (max - min) / max;
                double weight = sat * sat * (max > 40 ? 1 : 0.05) + 0.002;
                r += R * weight; g += G * weight; b += B * weight; wt += weight;
            }
            var (hh, ss, ll) = ToHsl(r / wt, g / wt, b / wt);
            ss = Math.Max(ss, 0.55);
            ll = Math.Clamp(ll, 0.55, 0.68);
            return FromHsl(hh, ss, ll);
        }
        catch { return DefaultAccent; }
    }

    static (double h, double s, double l) ToHsl(double r, double g, double b)
    {
        r /= 255; g /= 255; b /= 255;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double h = 0, s, l = (max + min) / 2;
        if (max == min) return (0, 0, l);
        double d = max - min;
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        return (h / 6, s, l);
    }

    static Color FromHsl(double h, double s, double l)
    {
        double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        return Color.FromRgb((byte)(Hue(p, q, h + 1.0 / 3) * 255), (byte)(Hue(p, q, h) * 255), (byte)(Hue(p, q, h - 1.0 / 3) * 255));
    }
}
