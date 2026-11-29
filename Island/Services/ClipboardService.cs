using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Island.Services;

public enum ClipKind { Text, Link, Image, Files }

public sealed class ClipItem : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ClipKind Kind { get; set; }
    public string Key { get; set; } = "";
    public string? Text { get; set; }
    public string? ImageFile { get; set; }
    public List<string>? Files { get; set; }
    public string Source { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.Now;

    bool _pinned;
    public bool Pinned
    {
        get => _pinned;
        set { if (_pinned == value) return; _pinned = value; Raise(nameof(Pinned)); }
    }

    [JsonIgnore] public bool IsText => Kind == ClipKind.Text;
    [JsonIgnore] public bool IsLink => Kind == ClipKind.Link;
    [JsonIgnore] public bool IsImage => Kind == ClipKind.Image;
    [JsonIgnore] public bool IsFiles => Kind == ClipKind.Files;

    [JsonIgnore]
    public string Preview
    {
        get
        {
            var t = (Text ?? "").Trim();
            return t.Length > 300 ? t[..300] : t;
        }
    }

    [JsonIgnore]
    public string Domain
    {
        get
        {
            try { return new Uri(Text!.Trim()).Host.Replace("www.", ""); }
            catch { return Text ?? ""; }
        }
    }

    [JsonIgnore]
    public string FilesTitle => Files == null || Files.Count == 0 ? ""
        : Files.Count == 1 ? Path.GetFileName(Files[0].TrimEnd('\\'))
        : $"{Files.Count} files";

    [JsonIgnore]
    public string FilesDetail => Files == null ? ""
        : Files.Count == 1 ? Path.GetDirectoryName(Files[0].TrimEnd('\\')) ?? ""
        : string.Join(", ", Files.Take(4).Select(f => Path.GetFileName(f.TrimEnd('\\'))));

    [JsonIgnore]
    public string Meta
    {
        get
        {
            var d = DateTime.Now - Time;
            string ago = d.TotalMinutes < 1 ? "now"
                : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m"
                : d.TotalDays < 1 ? $"{(int)d.TotalHours}h"
                : $"{(int)d.TotalDays}d";
            return Source.Length > 0 ? $"{Source} · {ago}" : ago;
        }
    }

    BitmapSource? _thumb;
    bool _thumbTried;

    [JsonIgnore]
    public BitmapSource? Thumb
    {
        get
        {
            if (!_thumbTried && ImageFile != null)
            {
                _thumbTried = true;
                _thumb = ClipboardService.LoadImage(ImageFile, 300);
            }
            return _thumb;
        }
    }

    public void Touch() => Raise(nameof(Meta));

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>
/// Clipboard history: text, links, images and files. Everything stays in the data folder next to the exe.
/// Skips anything an app marks as private (password managers set these flags).
/// </summary>
public sealed class ClipboardService
{
    public const int MaxItems = 200;

    public static string DataDir => Path.Combine(AppContext.BaseDirectory, "data");
    public static string ClipsDir => Path.Combine(DataDir, "clips");
    static string JsonPath => Path.Combine(DataDir, "clipboard.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public ObservableCollection<ClipItem> Items { get; } = new();

    DateTime _ignoreUntil;
    readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromSeconds(1.5) };

    public ClipboardService()
    {
        _save.Tick += (_, _) => { _save.Stop(); SaveNow(); };
        Load();
    }

    // ---------------- capture ----------------

    public void OnClipboardUpdate()
    {
        if (DateTime.Now < _ignoreUntil) return; // our own copy-back
        try { Capture(); }
        catch (Exception ex) { App.Log(ex); }
    }

    void Capture()
    {
        var d = Retry(() => Clipboard.GetDataObject());
        if (d == null) return;

        // Respect apps that ask clipboard managers to stay away (password managers etc).
        if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") ||
            d.GetDataPresent("Clipboard Viewer Ignore")) return;
        if (d.GetDataPresent("CanIncludeInClipboardHistory") &&
            d.GetData("CanIncludeInClipboardHistory") is MemoryStream flag)
        {
            var b = flag.ToArray();
            if (b.Length >= 4 && BitConverter.ToInt32(b, 0) == 0) return;
        }

        string src = OwnerApp();

        if (d.GetDataPresent(DataFormats.FileDrop) && d.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            Add(new ClipItem
            {
                Kind = ClipKind.Files,
                Files = files.ToList(),
                Key = "f:" + Hash(Encoding.UTF8.GetBytes(string.Join("|", files))),
                Source = src,
            });
            return;
        }

        string? text = null;
        if (d.GetDataPresent(DataFormats.UnicodeText)) text = d.GetData(DataFormats.UnicodeText) as string;
        else if (d.GetDataPresent(DataFormats.Text)) text = d.GetData(DataFormats.Text) as string;
        if (!string.IsNullOrWhiteSpace(text))
        {
            if (text.Length > 100_000) text = text[..100_000];
            Add(new ClipItem
            {
                Kind = IsUrl(text) ? ClipKind.Link : ClipKind.Text,
                Text = text,
                Key = "t:" + Hash(Encoding.UTF8.GetBytes(text)),
                Source = src,
            });
            return;
        }

        var png = GetPng(d);
        if (png != null)
        {
            string hash = Hash(png);
            var existing = Items.FirstOrDefault(i => i.Key == "i:" + hash);
            if (existing != null) { MoveToTop(existing); return; }
            Directory.CreateDirectory(ClipsDir);
            string file = hash + ".png";
            File.WriteAllBytes(Path.Combine(ClipsDir, file), png);
            Add(new ClipItem { Kind = ClipKind.Image, ImageFile = file, Key = "i:" + hash, Source = src });
        }
    }

    static byte[]? GetPng(IDataObject d)
    {
        try
        {
            if (d.GetDataPresent("PNG") && d.GetData("PNG") is MemoryStream ms) return ms.ToArray();
            if (!d.GetDataPresent(DataFormats.Bitmap)) return null;
            var bmp = Retry(() => Clipboard.GetImage());
            if (bmp == null) return null;
            // Clipboard DIBs often carry a garbage alpha channel; drop it.
            var opaque = new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(opaque));
            using var outMs = new MemoryStream();
            enc.Save(outMs);
            return outMs.ToArray();
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    void Add(ClipItem item)
    {
        var existing = Items.FirstOrDefault(i => i.Key == item.Key);
        if (existing != null)
        {
            if (item.Source.Length > 0) existing.Source = item.Source;
            MoveToTop(existing);
            return;
        }
        Items.Insert(0, item);
        Trim();
        ScheduleSave();
    }

    void MoveToTop(ClipItem item)
    {
        int idx = Items.IndexOf(item);
        if (idx > 0) Items.Move(idx, 0);
        item.Time = DateTime.Now;
        item.Touch();
        ScheduleSave();
    }

    void Trim()
    {
        var unpinned = Items.Where(i => !i.Pinned).ToList();
        for (int k = unpinned.Count - 1; k >= MaxItems; k--) Delete(unpinned[k]);
    }

    // ---------------- actions ----------------

    /// <summary>Puts an item back on the clipboard.</summary>
    public bool Restore(ClipItem item)
    {
        _ignoreUntil = DateTime.Now.AddMilliseconds(500);
        bool ok = Retry(() =>
        {
            switch (item.Kind)
            {
                case ClipKind.Text:
                case ClipKind.Link:
                    Clipboard.SetText(item.Text ?? "");
                    break;
                case ClipKind.Image:
                    var img = item.ImageFile != null ? LoadImage(item.ImageFile, 0) : null;
                    if (img == null) return false;
                    Clipboard.SetImage(img);
                    break;
                case ClipKind.Files:
                    var sc = new StringCollection();
                    sc.AddRange((item.Files ?? new List<string>()).ToArray());
                    Clipboard.SetFileDropList(sc);
                    break;
            }
            return true;
        });
        if (ok) MoveToTop(item);
        return ok;
    }

    public void TogglePin(ClipItem item)
    {
        item.Pinned = !item.Pinned;
        ScheduleSave();
    }

    public void Delete(ClipItem item)
    {
        Items.Remove(item);
        if (item.ImageFile != null && Items.All(i => i.ImageFile != item.ImageFile))
        {
            try { File.Delete(Path.Combine(ClipsDir, item.ImageFile)); } catch { }
        }
        ScheduleSave();
    }

    public void ClearUnpinned()
    {
        foreach (var i in Items.Where(i => !i.Pinned).ToList()) Delete(i);
    }

    // ---------------- helpers ----------------

    static T? Retry<T>(Func<T?> f)
    {
        for (int i = 0; i < 6; i++)
        {
            try { return f(); }
            catch (ExternalException) { Thread.Sleep(30); } // clipboard busy in another app
        }
        return default;
    }

    static string Hash(byte[] b) => Convert.ToHexString(SHA1.HashData(b))[..16];

    static bool IsUrl(string t)
    {
        t = t.Trim();
        if (t.Length > 2000 || t.Any(char.IsWhiteSpace)) return false;
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https");
    }

    static string OwnerApp()
    {
        try
        {
            var h = Native.GetClipboardOwner();
            if (h == IntPtr.Zero) return "";
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return "";
            using var p = Process.GetProcessById((int)pid);
            return AppNames.Friendly(p.ProcessName);
        }
        catch { return ""; }
    }

    public static BitmapSource? LoadImage(string file, int decodeWidth)
    {
        try
        {
            var path = Path.Combine(ClipsDir, file);
            if (!File.Exists(path)) return null;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (decodeWidth > 0) bi.DecodePixelWidth = decodeWidth;
            bi.UriSource = new Uri(path);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    void ScheduleSave()
    {
        _save.Stop();
        _save.Start();
    }

    void Load()
    {
        try
        {
            if (!File.Exists(JsonPath)) return;
            var list = JsonSerializer.Deserialize<List<ClipItem>>(File.ReadAllText(JsonPath), Json);
            if (list != null) foreach (var i in list) Items.Add(i);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public void SaveNow()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var tmp = JsonPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Items.ToList(), Json));
            File.Move(tmp, JsonPath, true);
        }
        catch (Exception ex) { App.Log(ex); }
    }
}
