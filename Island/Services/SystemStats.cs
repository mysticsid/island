using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Island.Services;

/// <summary>CPU, memory, disk and battery straight from Windows (no polling unless the Widgets tab is open).</summary>
public sealed class SystemStats
{
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    long _idle, _kernel, _user;

    /// <summary>Whole-PC CPU % since the last call.</summary>
    public double Cpu()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return 0;
        long di = idle - _idle, dk = kernel - _kernel, du = user - _user;
        bool first = _kernel == 0;
        _idle = idle; _kernel = kernel; _user = user;
        long total = dk + du; // kernel time includes idle
        return first || total <= 0 ? 0 : Math.Clamp((total - di) * 100.0 / total, 0, 100);
    }

    public (double percent, double usedGb, double totalGb) Memory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return (0, 0, 0);
        double total = m.ullTotalPhys / 1073741824.0, used = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
        return (m.dwMemoryLoad, used, total);
    }

    public (double percent, double freeGb) Disk(string drive = "C")
    {
        try
        {
            var d = new DriveInfo(drive);
            return ((d.TotalSize - d.AvailableFreeSpace) * 100.0 / d.TotalSize, d.AvailableFreeSpace / 1073741824.0);
        }
        catch { return (0, 0); }
    }

    /// <summary>Null on desktops without a battery.</summary>
    public (int percent, bool charging, TimeSpan? left)? Battery()
    {
        if (!GetSystemPowerStatus(out var s) || s.BatteryFlag == 128 || s.BatteryFlag == 255 || s.BatteryLifePercent > 100) return null;
        TimeSpan? left = s.BatteryLifeTime > 0 ? TimeSpan.FromSeconds(s.BatteryLifeTime) : null;
        return (s.BatteryLifePercent, s.ACLineStatus == 1, left);
    }
}
