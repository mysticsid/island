using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;

namespace Island.Services;

/// <summary>Reads what was dragged in: apps (programs, shortcuts, Start-menu apps) and web links.</summary>
public static class AppDrop
{
    public static readonly string[] Droppable = { ".exe", ".lnk", ".url", ".appref-ms", ".bat", ".cmd", ".msc" };

    /// <summary>
    /// The dragged apps: a file path (program, shortcut) or a Start-menu app's name. Apps dragged out of the Start menu
    /// (Store apps like Slack have no file at all) arrive as shell items, not files, so both are read.
    /// </summary>
    public static string[] Read(IDataObject data, AppCatalog apps)
    {
        var found = new List<string>();
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] paths)
                found.AddRange(paths.Where(p => File.Exists(p) && Droppable.Contains(Path.GetExtension(p).ToLowerInvariant())));
            if (found.Count == 0 && data.GetDataPresent("Shell IDList Array") && data.GetData("Shell IDList Array") is MemoryStream ms)
                found.AddRange(ShellItems(ms.ToArray(), apps));
        }
        catch (Exception ex) { App.Log(ex); }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>A web link dragged from a browser (address bar, tab or link), or null.</summary>
    public static string? Url(IDataObject data)
    {
        try
        {
            foreach (var fmt in new[] { "UniformResourceLocatorW", "UniformResourceLocator", DataFormats.UnicodeText, DataFormats.Text })
            {
                if (!data.GetDataPresent(fmt)) continue;
                string s = data.GetData(fmt) switch
                {
                    string str => str,
                    MemoryStream m => fmt.EndsWith("W") ? System.Text.Encoding.Unicode.GetString(m.ToArray()) : System.Text.Encoding.Default.GetString(m.ToArray()),
                    _ => "",
                };
                s = s.Trim('\0', ' ', '\r', '\n').Split('\n')[0].Trim();
                if (Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")) return u.ToString();
            }
        }
        catch (Exception ex) { App.Log(ex); }
        return null;
    }

    /// <summary>Short name for a site: "www.instagram.com" → "Instagram".</summary>
    public static string SiteName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        var parts = u.Host.Split('.').Where(p => p.Length > 0 && p != "www" && p != "m").ToArray();
        string main = parts.Length >= 2 ? parts[^2] : parts.FirstOrDefault() ?? u.Host;
        if (main.Length <= 3 && parts.Length >= 3) main = parts[^3]; // e.g. "bbc.co.uk"
        return main.Length == 0 ? u.Host : char.ToUpperInvariant(main[0]) + main[1..];
    }

    /// <summary>Display name for a dropped program file.</summary>
    public static string NameOf(string path)
    {
        if (Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            try
            {
                var d = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
            }
            catch { }
        return Path.GetFileNameWithoutExtension(path);
    }

    static IEnumerable<string> ShellItems(byte[] cida, AppCatalog apps)
    {
        var result = new List<string>();
        if (cida.Length < 8) return result;
        var pin = GCHandle.Alloc(cida, GCHandleType.Pinned);
        try
        {
            IntPtr b = pin.AddrOfPinnedObject();
            int count = BitConverter.ToInt32(cida, 0);
            IntPtr parent = b + BitConverter.ToInt32(cida, 4);
            for (int i = 0; i < count && 8 + i * 4 + 4 <= cida.Length; i++)
            {
                IntPtr full = ILCombine(parent, b + BitConverter.ToInt32(cida, 8 + i * 4));
                if (full == IntPtr.Zero) continue;
                try
                {
                    string file = ShellName(full, 0x80058000 /* SIGDN_FILESYSPATH */);
                    if (file.Length > 0 && File.Exists(file) && Droppable.Contains(Path.GetExtension(file).ToLowerInvariant())) { result.Add(file); continue; }
                    // A Start-menu app: its shell name is the same id Island's app list uses (e.g. "...slackdesktop_...!Slack").
                    string id = ShellName(full, 0x80018001 /* SIGDN_PARENTRELATIVEPARSING */);
                    string abs = ShellName(full, 0x80028000 /* SIGDN_DESKTOPABSOLUTEPARSING */);
                    var app = apps.All.FirstOrDefault(a => a.Path.Equals(id, StringComparison.OrdinalIgnoreCase) || a.Path.Equals(abs, StringComparison.OrdinalIgnoreCase));
                    if (app != null) result.Add(app.Name);
                }
                finally { ILFree(full); }
            }
        }
        finally { pin.Free(); }
        return result;
    }

    static string ShellName(IntPtr pidl, uint sigdn)
    {
        if (SHGetNameFromIDList(pidl, sigdn, out IntPtr p) != 0 || p == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUni(p) ?? ""; } finally { Marshal.FreeCoTaskMem(p); }
    }

    [DllImport("shell32.dll")] static extern IntPtr ILCombine(IntPtr a, IntPtr b);
    [DllImport("shell32.dll")] static extern void ILFree(IntPtr p);
    [DllImport("shell32.dll")] static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdn, out IntPtr name);
}
