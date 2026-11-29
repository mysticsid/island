using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Island;

/// <summary>
/// Lets the glass island appear in screenshots. Glass styles hide the island from screen capture (Windows needs that
/// for it to see behind itself), so when a screenshot key is pressed this briefly shows the island to capture, with its
/// last glass picture frozen in place, and then hides it again.
///
/// Watches only Print Screen and Win+Shift(+S); no other keys are looked at or kept.
/// Snipping Tool and Print Screen photograph the screen the moment they start, so about a second is enough.
/// </summary>
public sealed class ScreenshotKeys : IDisposable
{
    readonly Action<bool> _show;           // true = visible to capture (frozen), false = back to normal
    readonly DispatcherTimer _release = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    readonly LowLevelKeyboardProc _proc;   // kept alive: the hook calls it from native code
    IntPtr _hook;
    bool _winShiftHeld, _showing, _winDown, _shiftDown;

    public ScreenshotKeys(Action<bool> show)
    {
        _show = show;
        _proc = Hook;
        _release.Tick += (_, _) => { _release.Stop(); if (!_winShiftHeld) Set(false); };
        using var mod = Process.GetCurrentProcess().MainModule!;
        _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandle(mod.ModuleName), 0);
        if (_hook == IntPtr.Zero) App.Log("Screenshot key watch couldn't start: " + Marshal.GetLastWin32Error());
    }

    void Set(bool on)
    {
        if (on == _showing) return;
        _showing = on;
        _show(on);
    }

    IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool down = wParam == (IntPtr)0x100 || wParam == (IntPtr)0x104;   // WM_KEYDOWN / WM_SYSKEYDOWN
            bool injected = (k.flags & 0x10) != 0;                          // LLKHF_INJECTED: our own re-sent key
            const int VK_SNAPSHOT = 0x2C, VK_S = 0x53;

            if (k.vkCode == VK_SNAPSHOT && down && !injected)
            {
                // Hold the key back for a moment so Windows has un-hidden the island before the screen is grabbed.
                Set(true);
                var resend = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
                resend.Tick += (_, _) => { resend.Stop(); Tap(VK_SNAPSHOT); _release.Stop(); _release.Start(); };
                resend.Start();
                return (IntPtr)1;
            }

            // Track Win and Shift from the events themselves: inside the hook, Windows hasn't updated the key state yet.
            if (k.vkCode is 0x5B or 0x5C) _winDown = down;
            if (k.vkCode is 0x10 or 0xA0 or 0xA1) _shiftDown = down;
            bool held = _winDown && _shiftDown;
            if (held && !_winShiftHeld)
            {
                // Win+Shift is how Win+Shift+S starts: show the island now, before S arrives.
                _winShiftHeld = true;
                Set(true);
                _release.Stop();
            }
            else if (!held && _winShiftHeld)
            {
                _winShiftHeld = false;
                _release.Stop();
                _release.Start();
            }
            if (k.vkCode == VK_S && down && held) { _release.Stop(); _release.Start(); }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    static void Tap(int vk)
    {
        var inputs = new INPUT[2];
        inputs[0].type = 1; inputs[0].u.ki = new KEYBDINPUT { wVk = (ushort)vk };
        inputs[1].type = 1; inputs[1].u.ki = new KEYBDINPUT { wVk = (ushort)vk, dwFlags = 2 /* KEYEVENTF_KEYUP */ };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        _release.Stop();
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
        if (_showing) Set(false);
    }

    delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public int vkCode, scanCode, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit)] struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public INPUTUNION u; }
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
}
