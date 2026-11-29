using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Island.Services;

/// <summary>
/// Knows when any app is using the microphone, and which one, without polling.
/// It reads the same registry data Windows' own mic indicator uses
/// (CapabilityAccessManager: LastUsedTimeStop == 0 means "in use now")
/// and sleeps until Windows says that data changed.
/// </summary>
public sealed class MicMonitor : IDisposable
{
    const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    readonly Thread _thread;
    volatile bool _stop;
    readonly AutoResetEvent _changed = new(false);
    readonly ManualResetEvent _quit = new(false);
    readonly string _myExe = Path.GetFileName(Environment.ProcessPath ?? "Island.exe");

    public bool InUse { get; private set; }
    public string App { get; private set; } = "";

    /// <summary>Fires on a background thread when InUse or App changes.</summary>
    public event Action? Changed;

    [DllImport("advapi32.dll")]
    static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, int filter, SafeWaitHandle ev, bool async);

    const int REG_NOTIFY_CHANGE_NAME = 0x1, REG_NOTIFY_CHANGE_LAST_SET = 0x4;

    public MicMonitor()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MicMonitor" };
        _thread.Start();
    }

    void Run()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Root);
            if (key == null) { Island.App.Log("Mic monitor: consent store not found"); return; }
            while (!_stop)
            {
                // Arm the watch before scanning so no change can slip between them.
                RegNotifyChangeKeyValue(key.Handle, true, REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET,
                    _changed.SafeWaitHandle, true);
                Scan(key);
                if (WaitHandle.WaitAny(new WaitHandle[] { _changed, _quit }) == 1) break;
                Thread.Sleep(150); // let a burst of writes settle
            }
        }
        catch (Exception ex) { Island.App.Log(ex); }
    }

    void Scan(RegistryKey root)
    {
        string? app = null;
        try
        {
            app = FindActive(root, false);
            if (app == null)
            {
                using var np = root.OpenSubKey("NonPackaged");
                if (np != null) app = FindActive(np, true);
            }
        }
        catch (Exception ex) { Island.App.Log(ex); }

        bool inUse = app != null;
        string name = app ?? "";
        if (inUse == InUse && name == App) return;
        InUse = inUse;
        App = name;
        Changed?.Invoke();
    }

    string? FindActive(RegistryKey parent, bool nonPackaged)
    {
        foreach (var sub in parent.GetSubKeyNames())
        {
            if (sub == "NonPackaged") continue;
            using var k = parent.OpenSubKey(sub);
            if (k == null) continue;
            if (k.GetValue("LastUsedTimeStart") is long start && start > 0 &&
                k.GetValue("LastUsedTimeStop") is long stop && stop == 0)
            {
                string name = nonPackaged ? FromPath(sub) : FromPackage(sub);
                if (name.Equals(Path.GetFileNameWithoutExtension(_myExe), StringComparison.OrdinalIgnoreCase)) continue;
                return name;
            }
        }
        return null;
    }

    // "C:#Users#me#AppData#Local#Discord#app-1.0#Discord.exe" -> "Discord"
    static string FromPath(string s)
    {
        var last = s[(s.LastIndexOf('#') + 1)..];
        return Nice(Path.GetFileNameWithoutExtension(last));
    }

    // "MSTeams_8wekyb3d8bbwe" -> "MSTeams"
    static string FromPackage(string s)
    {
        var name = s.Split('_')[0];
        int dot = name.LastIndexOf('.');
        return Nice(dot >= 0 ? name[(dot + 1)..] : name);
    }

    static string Nice(string n) => n.ToLowerInvariant() switch
    {
        "msteams" or "ms-teams" or "teams" => "Teams",
        "zoom" => "Zoom",
        "discord" => "Discord",
        "chrome" => "Chrome",
        "msedge" => "Edge",
        "brave" => "Brave",
        "firefox" => "Firefox",
        "slack" => "Slack",
        "obs64" => "OBS",
        "windowssoundrecorder" => "Sound Recorder",
        _ => n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..] : n,
    };

    public void Dispose()
    {
        _stop = true;
        _quit.Set();
    }
}
