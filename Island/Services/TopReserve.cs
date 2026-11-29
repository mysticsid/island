using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Island;

/// <summary>
/// Keeps a strip at the top of the main screen empty, like the Mac menu bar under the notch: Windows treats it the way it
/// treats the taskbar, so maximized windows (and their tabs) start below the island instead of underneath it.
/// Uses a tiny hidden window registered as an "app bar"; removing it gives the space straight back.
/// </summary>
public sealed class TopReserve : IDisposable
{
    HwndSource? _src;
    int _callbackMsg, _taskbarCreatedMsg, _height;
    bool _registered;

    /// <summary>Reserve <paramref name="heightPx"/> physical pixels at the top, or 0 to give the space back.</summary>
    public void Set(int heightPx)
    {
        _height = Math.Max(0, heightPx);
        if (_height == 0) { Unregister(); return; }
        try
        {
            EnsureWindow();
            if (!_registered) Register();
            if (_registered) Place();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    void EnsureWindow()
    {
        if (_src != null) return;
        var p = new HwndSourceParameters("Island top space")
        {
            WindowStyle = unchecked((int)0x80000000),   // WS_POPUP, never shown
            ExtendedWindowStyle = 0x80,                 // WS_EX_TOOLWINDOW: not in Alt+Tab / taskbar
            Width = 0, Height = 0,
        };
        _src = new HwndSource(p);
        _src.AddHook(WndProc);
        _callbackMsg = RegisterWindowMessage("IslandTopSpace");
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated"); // Explorer restarted: register again
    }

    void Register()
    {
        var d = Data();
        d.uCallbackMessage = (uint)_callbackMsg;
        _registered = SHAppBarMessage(ABM_NEW, ref d) != 0;
        if (!_registered) App.Log("Couldn't reserve the top strip");
    }

    void Place()
    {
        int w = GetSystemMetrics(0 /* SM_CXSCREEN */);
        var d = Data();
        d.uEdge = ABE_TOP;
        d.rc = new RECT { left = 0, top = 0, right = w, bottom = _height };
        SHAppBarMessage(ABM_QUERYPOS, ref d);        // Windows may nudge it (e.g. a taskbar docked at the top)
        d.rc.bottom = d.rc.top + _height;
        SHAppBarMessage(ABM_SETPOS, ref d);
    }

    void Unregister()
    {
        if (!_registered) return;
        var d = Data();
        SHAppBarMessage(ABM_REMOVE, ref d);
        _registered = false;
    }

    APPBARDATA Data() => new() { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = _src!.Handle };

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _callbackMsg && wParam.ToInt32() == 1 /* ABN_POSCHANGED */ && _registered)
            Place();
        else if (msg == _taskbarCreatedMsg && _height > 0)
        {
            _registered = false;
            Set(_height);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        try { Unregister(); } catch { }
        _src?.Dispose();
        _src = null;
    }

    const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABE_TOP = 1;
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA { public uint cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public IntPtr lParam; }
    [DllImport("shell32.dll")] static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
}
