using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Island.Services;

/// <summary>
/// Hides the Windows taskbar while Island's bottom bar is on, and always gives it back exactly as it was
/// (including whether it auto-hid). A small watchdog copy of Island restores it even if Island crashes or is closed.
/// </summary>
public static class TaskbarHider
{
    public static void Hide(Settings s)
    {
        try
        {
            if (!s.TaskbarHidden)
            {
                s.TaskbarWasAutoHide = (GetState() & ABS_AUTOHIDE) != 0;
                s.TaskbarHidden = true;
                s.Save();
            }
            SetState(ABS_AUTOHIDE);   // frees the screen space the taskbar kept
            foreach (var h in TrayWindows()) if (IsWindowVisible(h)) ShowWindow(h, 0 /* SW_HIDE */);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Hidden again if Windows brought it back (Explorer restart, display change).</summary>
    public static void KeepHidden()
    {
        foreach (var h in TrayWindows()) if (IsWindowVisible(h)) ShowWindow(h, 0);
    }

    public static void Restore(Settings s)
    {
        try
        {
            foreach (var h in TrayWindows()) ShowWindow(h, 8 /* SW_SHOWNA */);
            if (!s.TaskbarHidden) return;
            SetState(s.TaskbarWasAutoHide ? ABS_AUTOHIDE : ABS_ALWAYSONTOP);
            s.TaskbarHidden = false;
            s.Save();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Starts a tiny copy of Island that waits for this one to end, then gives the taskbar back.</summary>
    public static void StartWatchdog()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--watchdog {Environment.ProcessId}")
            { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>The watchdog itself: no windows, just waits.</summary>
    public static void RunWatchdog(int pid)
    {
        try { Process.GetProcessById(pid).WaitForExit(); } catch { }
        var s = Settings.Load();
        if (s.TaskbarHidden) Restore(s);
    }

    static IEnumerable<IntPtr> TrayWindows()
    {
        var main = FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) yield return main;
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) yield return h;
    }

    const int ABS_AUTOHIDE = 1, ABS_ALWAYSONTOP = 2;

    static int GetState()
    {
        var d = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
        return (int)SHAppBarMessage(4 /* ABM_GETSTATE */, ref d);
    }

    static void SetState(int state)
    {
        var d = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = FindWindow("Shell_TrayWnd", null), lParam = (IntPtr)state };
        SHAppBarMessage(10 /* ABM_SETSTATE */, ref d);
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential)] struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public IntPtr lParam; }
    [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA d);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
}
