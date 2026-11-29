using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

/// <summary>
/// Screen brightness: laptop panels through WMI, external monitors through DDC/CI.
/// Both are slow (tens of ms), so they run off the UI thread and coalesce rapid drags.
/// </summary>
public sealed class BrightnessService
{
    bool _useWmi;
    int _pending = -1;
    int _busy;

    public bool Supported { get; private set; }

    public Task<int?> InitAsync() => Task.Run(() =>
    {
        var w = GetWmi();
        if (w != null) { _useWmi = true; Supported = true; return w; }
        var d = GetDdc();
        if (d != null) { Supported = true; return d; }
        return (int?)null;
    });

    public void Set(int percent)
    {
        Interlocked.Exchange(ref _pending, Math.Clamp(percent, 0, 100));
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try
            {
                int p;
                while ((p = Interlocked.Exchange(ref _pending, -1)) >= 0)
                {
                    try { if (_useWmi) SetWmi(p); else SetDdc(p); }
                    catch (Exception ex) { App.Log(ex); }
                }
            }
            finally { Interlocked.Exchange(ref _busy, 0); }
        });
    }

    // ---- WMI (built-in laptop screens) ----
    static readonly ManagementScope Scope = new(@"\\.\root\wmi");

    static int? GetWmi()
    {
        try
        {
            using var s = new ManagementObjectSearcher(Scope, new SelectQuery("WmiMonitorBrightness"));
            foreach (ManagementObject o in s.Get())
                using (o) return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch { }
        return null;
    }

    static void SetWmi(int v)
    {
        using var s = new ManagementObjectSearcher(Scope, new SelectQuery("WmiMonitorBrightnessMethods"));
        foreach (ManagementObject o in s.Get())
        {
            using (o) o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)v });
            break;
        }
    }

    // ---- DDC/CI (external monitors) ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint v);

    static T? WithPrimary<T>(Func<IntPtr, T?> f)
    {
        var hmon = MonitorFromPoint(new POINT(), 1); // primary
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out uint n) || n == 0) return default;
        var arr = new PHYSICAL_MONITOR[n];
        if (!GetPhysicalMonitorsFromHMONITOR(hmon, n, arr)) return default;
        try { return f(arr[0].Handle); }
        finally { DestroyPhysicalMonitors(n, arr); }
    }

    static int? GetDdc()
    {
        try
        {
            return WithPrimary<int?>(h =>
                GetMonitorBrightness(h, out uint min, out uint cur, out uint max) && max > min
                    ? (int)Math.Round((cur - min) * 100.0 / (max - min))
                    : null);
        }
        catch { return null; }
    }

    static void SetDdc(int v)
    {
        WithPrimary<object?>(h =>
        {
            if (GetMonitorBrightness(h, out uint min, out _, out uint max))
                SetMonitorBrightness(h, (uint)(min + (max - min) * v / 100.0));
            return null;
        });
    }
}
