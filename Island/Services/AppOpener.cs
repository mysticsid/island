using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Island.Services;

/// <summary>
/// Opens the app an alert came from: brings its window to the front if it's already open,
/// otherwise starts it from the Start menu (shell:AppsFolder\{AppUserModelID}).
/// </summary>
public static class AppOpener
{
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

    /// <summary>The agent's own app: Codex lives in the ChatGPT/Codex app, Claude Code in Claude (or a terminal / VS Code).</summary>
    public static void OpenAgent(string tool, Hub hub)
    {
        if (tool == "Codex")
            Open(new[] { "Codex", "ChatGPT" }, null, hub, "Codex", "ChatGPT");
        else
            Open(new[] { "claude", "WindowsTerminal", "Code" }, null, hub, "Claude", "Claude Code");
    }

    /// <summary>A Windows notification: its app by window first, then by its AppUserModelID.</summary>
    public static void OpenNotification(Notif n, Hub hub)
    {
        // Match running apps by the same friendly names Island shows (e.g. "WhatsApp.Root" → WhatsApp).
        var procs = Process.GetProcesses()
            .Where(p => { try { return p.MainWindowHandle != IntPtr.Zero && string.Equals(AppNames.Friendly(p.ProcessName), n.App, StringComparison.OrdinalIgnoreCase); } catch { return false; } })
            .Select(p => p.ProcessName).Distinct().ToArray();
        Open(procs, n.Aumid, hub, n.App);
    }

    static void Open(string[] processNames, string? aumid, Hub hub, params string[] startMenuNames)
    {
        try
        {
            foreach (var name in processNames)
            {
                var p = Process.GetProcessesByName(name).FirstOrDefault(x => x.MainWindowHandle != IntPtr.Zero);
                if (p == null) continue;
                Focus(p.MainWindowHandle);
                return;
            }
            string? id = aumid;
            if (string.IsNullOrEmpty(id) && hub.Apps.IsLoaded)
                id = startMenuNames.Select(s => hub.Apps.All.FirstOrDefault(a => string.Equals(a.Name, s, StringComparison.OrdinalIgnoreCase)))
                                   .FirstOrDefault(a => a != null)?.Path;
            if (!string.IsNullOrEmpty(id))
                Process.Start(new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\" + id) { UseShellExecute = true });
            else
                App.Log("AppOpener: nothing to open for " + string.Join("/", startMenuNames));
        }
        catch (Exception ex) { App.Log(ex); }
    }

    static void Focus(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, 9); // SW_RESTORE
        // Windows only lets the foreground app hand focus over; a tap of Alt counts as user input and unlocks it.
        keybd_event(0x12, 0, 0, IntPtr.Zero);
        keybd_event(0x12, 0, 2, IntPtr.Zero);
        SetForegroundWindow(h);
    }
}
