using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Island.Services;

/// <summary>
/// Learns which apps you actually use, so the bottom bar can show just those. Every couple of seconds it notes which
/// program is in front and adds up the time. Kept only on this PC (data\usage.json): program paths and minutes, nothing else.
/// Older use slowly counts for less, so the bar follows what you use these days.
/// </summary>
public sealed class UsageTracker
{
    sealed class Store
    {
        public Dictionary<string, double> Seconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTime LastFade { get; set; } = DateTime.Today;
    }

    static string FilePath => Path.Combine(ClipboardService.DataDir, "usage.json");
    readonly Store _s;
    DateTime _lastSave = DateTime.Now;
    bool _dirty;

    public UsageTracker()
    {
        try
        {
            if (File.Exists(FilePath)) _s = JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath)) ?? new Store();
            else _s = new Store();
            _s.Seconds = new Dictionary<string, double>(_s.Seconds, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { App.Log(ex); _s = new Store(); }
    }

    /// <summary>Called every few seconds with the time since the last call.</summary>
    public void Tick(double seconds)
    {
        string exe = ForegroundExe();
        if (exe.Length > 0)
        {
            _s.Seconds[exe] = _s.Seconds.GetValueOrDefault(exe) + seconds;
            _dirty = true;
        }
        if (_s.LastFade < DateTime.Today)
        {
            // Each new day, yesterday's minutes count a little less.
            foreach (var k in _s.Seconds.Keys.ToList()) _s.Seconds[k] *= 0.85;
            foreach (var k in _s.Seconds.Where(p => p.Value < 30).Select(p => p.Key).ToList()) _s.Seconds.Remove(k);
            _s.LastFade = DateTime.Today;
        }
        if (_dirty && (DateTime.Now - _lastSave).TotalMinutes >= 2) Save();
    }

    /// <summary>Most-used programs first.</summary>
    public IEnumerable<string> Top() =>
        _s.Seconds.Where(p => p.Value >= 60 && File.Exists(p.Key)).OrderByDescending(p => p.Value).Select(p => p.Key);

    public void Forget(string exe) { if (_s.Seconds.Remove(exe)) { _dirty = true; Save(); } }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ClipboardService.DataDir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_s));
            File.Move(tmp, FilePath, true);
            _dirty = false;
            _lastSave = DateTime.Now;
        }
        catch (Exception ex) { App.Log(ex); }
    }

    static string ForegroundExe()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return "";
        var cls = new StringBuilder(64);
        GetClassName(h, cls, cls.Capacity);
        if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow") return "";
        return ProcessPath(h);
    }

    /// <summary>The program behind a window; for Store apps, the real app inside ApplicationFrameHost.</summary>
    public static string ProcessPath(IntPtr h)
    {
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == Environment.ProcessId) return "";
        string exe = ExePath(pid);
        if (exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            string inner = "";
            EnumChildWindows(h, (c, _) =>
            {
                GetWindowThreadProcessId(c, out uint cp);
                if (cp != pid) { inner = ExePath(cp); return false; }
                return true;
            }, IntPtr.Zero);
            exe = inner;
        }
        var name = Path.GetFileName(exe).ToLowerInvariant();
        if (name is "lockapp.exe" or "searchhost.exe" or "startmenuexperiencehost.exe" or "shellexperiencehost.exe"
            or "textinputhost.exe" or "searchapp.exe" or "") return "";
        return exe;
    }

    static string ExePath(uint pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
}
