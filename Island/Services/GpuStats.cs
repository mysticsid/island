using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Island.Services;

/// <summary>
/// GPU load from Windows' own performance counters (the same numbers Task Manager shows), no admin needed.
/// Only sampled while a full-screen app is running.
/// </summary>
public sealed class GpuStats : IDisposable
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhOpenQuery(string? src, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")] static extern int PdhCloseQuery(IntPtr query);

    const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000;
    const int PDH_MORE_DATA = unchecked((int)0x800007D2);

    IntPtr _query, _engine;
    bool _ok, _primed;

    public GpuStats()
    {
        if (!Environment.Is64BitProcess) return;
        try
        {
            _ok = PdhOpenQuery(null, IntPtr.Zero, out _query) == 0 &&
                  PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _engine) == 0;
        }
        catch (Exception ex) { App.Log(ex); _ok = false; }
    }

    public bool Available => _ok;

    /// <summary>Busiest GPU engine % overall, and the 3D engine % used by one process (the game).</summary>
    public (double total, double forPid) Sample(int pid)
    {
        if (!_ok || PdhCollectQueryData(_query) != 0) return (0, 0);
        if (!_primed) { _primed = true; return (0, 0); } // rates need two samples

        uint size = 0;
        int r = PdhGetFormattedCounterArray(_engine, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out uint count, IntPtr.Zero);
        if (r != PDH_MORE_DATA || size == 0) return (0, 0);
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(_engine, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buf) != 0) return (0, 0);
            // Each item: name pointer, then { status, padding, double } = 24 bytes on 64-bit.
            var perEngine = new Dictionary<string, double>();
            double forPid = 0;
            string pidTag = $"pid_{pid}_";
            for (int i = 0; i < count; i++)
            {
                IntPtr item = buf + i * 24;
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                int status = Marshal.ReadInt32(item, 8);
                if (status != 0 && status != 1) continue;
                double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                // name: pid_1234_luid_0x..._0x..._phys_0_eng_3_engtype_3D
                int luid = name.IndexOf("_luid_", StringComparison.Ordinal);
                if (luid < 0) continue;
                string engineKey = name[(luid + 1)..];
                perEngine[engineKey] = perEngine.TryGetValue(engineKey, out var cur) ? cur + v : v;
                if (name.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase) && name.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)) forPid += v;
            }
            double max = 0;
            foreach (var v in perEngine.Values) max = Math.Max(max, v);
            return (Math.Min(100, max), Math.Min(100, forPid));
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Reset() => _primed = false;

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
        _ok = false;
    }
}
