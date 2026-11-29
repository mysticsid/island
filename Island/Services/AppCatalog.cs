using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Island.Services;

public sealed class AppEntry : INotifyPropertyChanged
{
    public AppEntry(string name, string path)
    {
        Name = name;
        Path = path;
    }

    public string Name { get; }
    /// <summary>Parsing name inside shell:AppsFolder (an app id or a file path).</summary>
    public string Path { get; }

    bool _pinned;
    public bool Pinned
    {
        get => _pinned;
        set { if (_pinned == value) return; _pinned = value; Raise(nameof(Pinned)); }
    }

    BitmapSource? _icon;
    bool _iconQueued;

    /// <summary>Loaded in the background the first time it's shown.</summary>
    public BitmapSource? Icon
    {
        get
        {
            if (!_iconQueued)
            {
                _iconQueued = true;
                Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    _icon = ShellIcons.Get(@"shell:AppsFolder\" + Path, 48);
                    Raise(nameof(Icon));
                }, DispatcherPriority.Background);
            }
            return _icon;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>Everything in the Start menu's "All apps" list, desktop and Store apps alike.</summary>
public sealed class AppCatalog
{
    public List<AppEntry> All { get; private set; } = new();
    public bool IsLoaded { get; private set; }
    public event Action? Loaded;

    public Task LoadAsync()
    {
        var tcs = new TaskCompletionSource();
        // Shell COM objects need an STA thread.
        var t = new Thread(() =>
        {
            var list = new List<AppEntry>();
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application")!;
                dynamic shell = Activator.CreateInstance(type)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                dynamic items = folder.Items();
                int n = items.Count;
                for (int i = 0; i < n; i++)
                {
                    dynamic it = items.Item(i);
                    string name = it.Name;
                    string path = it.Path;
                    if (Skip(name, path)) continue;
                    list.Add(new AppEntry(name, path));
                }
                Marshal.FinalReleaseComObject(shell);
            }
            catch (Exception ex) { App.Log(ex); }

            All = list.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                      .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            IsLoaded = true;
            tcs.SetResult();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        return tcs.Task.ContinueWith(_ => Application.Current.Dispatcher.InvokeAsync(() => Loaded?.Invoke()));
    }

    static bool Skip(string name, string path)
    {
        var n = name.ToLowerInvariant();
        var p = path.ToLowerInvariant();
        return n.StartsWith("uninstall") || n.Contains("documentation") || n.Contains(" website") ||
               n.Contains("read me") || n.Contains("readme") || n.EndsWith(" help") || n.Contains("release notes") ||
               p.EndsWith(".url") || p.EndsWith(".chm") || p.EndsWith(".txt") || p.EndsWith(".pdf") ||
               p.EndsWith(".html") || p.EndsWith(".htm");
    }

    /// <summary>Best match first: names that start with the query, then words that start with it, then anywhere.</summary>
    public IEnumerable<AppEntry> Search(string q)
    {
        q = q.Trim();
        return All.Select(a => (a, score: Score(a.Name, q))).Where(x => x.score > 0)
                  .OrderByDescending(x => x.score).ThenBy(x => x.a.Name.Length).Select(x => x.a);
    }

    static int Score(string name, string q)
    {
        if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 3;
        if (name.Split(' ', '-', '.').Any(w => w.StartsWith(q, StringComparison.OrdinalIgnoreCase))) return 2;
        if (name.Contains(q, StringComparison.OrdinalIgnoreCase)) return 1;
        // initials: "vsc" -> Visual Studio Code
        var initials = new string(name.Split(' ').Where(w => w.Length > 0).Select(w => char.ToLowerInvariant(w[0])).ToArray());
        return q.Length >= 2 && initials.StartsWith(q.ToLowerInvariant()) ? 1 : 0;
    }

    public static void Launch(AppEntry app)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{app.Path}") { UseShellExecute = true }); }
        catch (Exception ex) { App.Log(ex); }
    }
}

/// <summary>Crisp icons (with transparency) for anything the Windows shell knows about.</summary>
public static class ShellIcons
{
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr pbc,
        [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

    public static BitmapSource? Get(string parsingName, int size)
    {
        try
        {
            SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out object o);
            var factory = (IShellItemImageFactory)o;
            int hr = factory.GetImage(new SIZE { cx = size, cy = size }, 0, out IntPtr hbm);
            Marshal.ReleaseComObject(o);
            if (hr != 0 || hbm == IntPtr.Zero) return null;
            try
            {
                GetObject(hbm, Marshal.SizeOf<BITMAP>(), out var bm);
                if (bm.bmBits == IntPtr.Zero || bm.bmBitsPixel != 32)
                {
                    var s = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    s.Freeze();
                    return s;
                }
                // Copy the raw pixels so the alpha channel survives (CreateBitmapSourceFromHBitmap drops it).
                int stride = bm.bmWidthBytes, h = bm.bmHeight;
                var raw = new byte[stride * h];
                Marshal.Copy(bm.bmBits, raw, 0, raw.Length);
                var rows = new byte[raw.Length];
                for (int y = 0; y < h; y++) Buffer.BlockCopy(raw, y * stride, rows, (h - 1 - y) * stride, stride); // DIB is bottom-up
                var bmp = BitmapSource.Create(bm.bmWidth, h, 96, 96, PixelFormats.Pbgra32, null, rows, stride);
                bmp.Freeze();
                return bmp;
            }
            finally { DeleteObject(hbm); }
        }
        catch { return null; }
    }
}
