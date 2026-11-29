using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Services;

namespace Island;

/// <summary>What the PC Deck buttons on your phone do. Runs on the UI thread.</summary>
public static class DeckActions
{
    public static Hub? Hub { get; set; }

    const byte VK_LWIN = 0x5B, VK_SHIFT = 0x10, VK_TAB = 0x09;

    public static bool Run(string a)
    {
        try
        {
            switch (a)
            {
                case "play": Tap(0xB3); return true;
                case "next": Tap(0xB0); return true;
                case "prev": Tap(0xB1); return true;
                case "volup": Tap(0xAF); Tap(0xAF); return true; // two steps feels right from a phone
                case "voldown": Tap(0xAE); Tap(0xAE); return true;
                case "mute": Tap(0xAD); return true;
                case "desktop": Combo(VK_LWIN, (byte)'D'); return true;
                case "taskview": Combo(VK_LWIN, VK_TAB); return true;
                case "snip": Combo(VK_LWIN, VK_SHIFT, (byte)'S'); return true;
                case "lock": return LockWorkStation();
                case "mic":
                    if (Hub == null || !Hub.Audio.HasMic) return false;
                    Hub.Audio.SetMicMuted(!Hub.Audio.MicMuted);
                    return true;
                case "focus":
                    if (Hub == null) return false;
                    Hub.Focus.Start(25, false);
                    return true;
            }
            if (a.StartsWith("app:") && Hub != null)
            {
                string name = Uri.UnescapeDataString(a[4..]);
                // Only apps you pinned yourself can be started from the phone.
                if (!Hub.Settings.PinnedApps.Contains(name, StringComparer.OrdinalIgnoreCase)) return false;
                var app = Hub.Apps.All.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (app == null) return false;
                AppCatalog.Launch(app);
                return true;
            }
        }
        catch (Exception ex) { App.Log(ex); }
        return false;
    }

    static void Tap(byte vk)
    {
        keybd_event(vk, 0, 1 /* extended */, UIntPtr.Zero);
        keybd_event(vk, 0, 1 | 2 /* up */, UIntPtr.Zero);
    }

    static void Combo(params byte[] keys)
    {
        foreach (var k in keys) keybd_event(k, 0, 0, UIntPtr.Zero);
        foreach (var k in keys.Reverse()) keybd_event(k, 0, 2, UIntPtr.Zero);
    }

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool LockWorkStation();
}

/// <summary>
/// Plays a muted, looping video behind the desktop icons, the way live-wallpaper apps do:
/// the video window is tucked into the desktop's own wallpaper layer. Pauses during full-screen apps.
/// Turning it off removes the window and the normal wallpaper shows again.
/// </summary>
public sealed class VideoWallpaper
{
    Window? _win;
    Microsoft.Web.WebView2.Wpf.WebView2? _web;
    IntPtr _host;
    readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _paused;
    int _generation;

    public string Error { get; private set; } = "";

    public VideoWallpaper() => _watch.Tick += (_, _) => Watch();

    // Plays through the Edge engine (WebView2): WPF's own video player needs Windows Media Player,
    // which many Windows installs no longer have.
    public async void Start(string path)
    {
        Stop();
        int gen = ++_generation;
        Error = "";
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { Error = "Video not found"; return; }
        _host = FindWallpaperHost(out bool newDesktop);
        if (_host == IntPtr.Zero) { Error = "Couldn't find the desktop layer"; App.Log("Wallpaper: no WorkerW"); return; }

        _web = new Microsoft.Web.WebView2.Wpf.WebView2 { DefaultBackgroundColor = System.Drawing.Color.Black };
        _win = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            Background = Brushes.Black, Content = _web, Title = "Island wallpaper", Left = -32000, Top = -32000, Width = 10, Height = 10,
        };
        _win.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(_win).Handle;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64() | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            // (Not layered: the Edge video surface doesn't show inside layered windows, and Windows 11 25H2 doesn't need it.)
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(ex));
            SetParent(h, _host);
            Cover(h);
        };
        _win.Show();
        try
        {
            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null,
                Path.Combine(ClipboardService.DataDir, "webview-wallpaper"),
                new Microsoft.Web.WebView2.Core.CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            if (gen != _generation || _web == null) return;
            await _web.EnsureCoreWebView2Async(env);
            if (gen != _generation || _web == null) return;
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            // Only the video's own folder is reachable, under a private name.
            core.SetVirtualHostNameToFolderMapping("wallpaper.island", Path.GetDirectoryName(path)!,
                Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.DenyCors); // <video> may load it; scripts can't read it
            core.IsMuted = true;
            string src = "https://wallpaper.island/" + Uri.EscapeDataString(Path.GetFileName(path));
            core.NavigateToString($"<!doctype html><html><body style=\"margin:0;background:#000;overflow:hidden\">" +
                $"<video id=v src=\"{src}\" autoplay muted loop playsinline style=\"width:100vw;height:100vh;object-fit:cover\"></video></body></html>");
            _watch.Start();
            App.Log($"Wallpaper on ({(newDesktop ? "new" : "classic")} desktop)");
        }
        catch (Exception ex)
        {
            Error = "Couldn't start the video engine";
            App.Log(ex);
            Stop();
        }
    }

    /// <summary>Fills the primary screen (coordinates are relative to the desktop layer).</summary>
    void Cover(IntPtr h)
    {
        GetWindowRect(_host, out var hr);
        int w = GetSystemMetrics(0), ht = GetSystemMetrics(1); // primary screen, physical pixels
        SetWindowPos(h, IntPtr.Zero, -hr.Left, -hr.Top, w, ht, 0x0010 /* NOACTIVATE */ | 0x0040 /* SHOWWINDOW */);
    }

    void Watch()
    {
        var core = _web?.CoreWebView2;
        if (core == null) return;
        bool fullScreen = Native.QueryState(out int st) && st is 2 or 3 or 4;
        if (fullScreen && !_paused) { _ = core.ExecuteScriptAsync("v.pause()"); _paused = true; }
        else if (!fullScreen && _paused) { _ = core.ExecuteScriptAsync("v.play()"); _paused = false; }
    }

    public void Stop()
    {
        _generation++;
        _watch.Stop();
        _paused = false;
        if (_web != null) { try { _web.Dispose(); } catch { } _web = null; }
        if (_win != null) { try { _win.Close(); } catch { } _win = null; }
        if (_host != IntPtr.Zero)
        {
            // Ask the desktop to repaint its normal wallpaper.
            RedrawWindow(_host, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100);
            _host = IntPtr.Zero;
        }
    }

    static IntPtr FindWallpaperHost(out bool newDesktop)
    {
        newDesktop = false;
        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return IntPtr.Zero;
        // This message makes Explorer create the layer that sits between the wallpaper and the icons.
        SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);
        SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

        // Windows 11 24H2 and later: the layer is a child of Progman.
        var child = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        if (child != IntPtr.Zero) { newDesktop = true; return child; }

        // Older Windows: the WorkerW right after the one that holds the icons.
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                found = FindWindowEx(IntPtr.Zero, h, "WorkerW", null);
            return found == IntPtr.Zero;
        }, IntPtr.Zero);
        return found;
    }


    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr rgn, uint flags);
}
