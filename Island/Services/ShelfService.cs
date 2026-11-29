using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Island.Services;

public sealed class ShelfItem
{
    public ShelfItem(string path)
    {
        Path = path;
        IsFolder = Directory.Exists(path);
        Name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
        if (Name.Length == 0) Name = path;
    }

    public string Path { get; }
    public string Name { get; }
    public bool IsFolder { get; }
    public bool Exists => File.Exists(Path) || Directory.Exists(Path);

    BitmapSource? _icon;
    bool _iconTried;

    /// <summary>Picture thumbnail for images, otherwise the file's Windows icon.</summary>
    public BitmapSource? Icon
    {
        get
        {
            if (_iconTried) return _icon;
            _iconTried = true;
            _icon = ShelfService.IconFor(Path, IsFolder);
            return _icon;
        }
    }

    /// <summary>Images get a full-bleed thumbnail; other files show a centred icon.</summary>
    public bool IsPicture => !IsFolder && ShelfService.IsPictureExt(Path);
    public bool IsNotPicture => !IsPicture;
}

/// <summary>
/// File shelf: remembers files you drop on the island (by reference, nothing is copied),
/// so you can drag them out again into any app.
/// </summary>
public sealed class ShelfService
{
    static string JsonPath => System.IO.Path.Combine(ClipboardService.DataDir, "shelf.json");

    public ObservableCollection<ShelfItem> Items { get; } = new();

    public ShelfService() => Load();

    public void Add(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            if (Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            var item = new ShelfItem(p);
            if (item.Exists) Items.Add(item);
        }
        Save();
    }

    public void Remove(ShelfItem item)
    {
        Items.Remove(item);
        Save();
    }

    public void Clear()
    {
        Items.Clear();
        Save();
    }

    /// <summary>Drops entries whose file was moved or deleted (e.g. dragged out as a move).</summary>
    public void Prune()
    {
        bool changed = false;
        foreach (var i in Items.Where(i => !i.Exists).ToList()) { Items.Remove(i); changed = true; }
        if (changed) Save();
    }

    void Load()
    {
        try
        {
            if (!File.Exists(JsonPath)) return;
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(JsonPath));
            if (list == null) return;
            foreach (var p in list)
            {
                var item = new ShelfItem(p);
                if (item.Exists) Items.Add(item);
            }
        }
        catch (Exception ex) { App.Log(ex); }
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(ClipboardService.DataDir);
            File.WriteAllText(JsonPath, JsonSerializer.Serialize(Items.Select(i => i.Path).ToList()));
        }
        catch (Exception ex) { App.Log(ex); }
    }

    // ---------------- icons ----------------

    static readonly string[] PictureExts = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico" };

    public static bool IsPictureExt(string path) =>
        PictureExts.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr h);

    const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0;

    public static BitmapSource? IconFor(string path, bool isFolder)
    {
        try
        {
            if (!isFolder && IsPictureExt(path) && File.Exists(path))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.DecodePixelWidth = 200;
                bi.UriSource = new Uri(path);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }
        catch { /* fall through to the shell icon */ }

        try
        {
            var info = new SHFILEINFO();
            SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
            if (info.hIcon == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DestroyIcon(info.hIcon); }
        }
        catch { return null; }
    }
}
