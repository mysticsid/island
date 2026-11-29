using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Island;

/// <summary>User settings, stored next to the exe (on D:) as settings.json.</summary>
public sealed class Settings
{
    public string Shape { get; set; } = "island"; // "island" or "notch"

    // Weather (only fetched once you type a city)
    public string WeatherCity { get; set; } = "";
    public double WeatherLat { get; set; }
    public double WeatherLon { get; set; }

    // World clock: Windows time zone ids
    public List<string> WorldClocks { get; set; } = new() { "GMT Standard Time", "Eastern Standard Time", "Tokyo Standard Time" };

    public string PhotosFolder { get; set; } = "";

    /// <summary>Secret iCal (.ics) link from Google / Outlook calendar.</summary>
    public string CalendarUrl { get; set; } = "";

    public List<string> PinnedApps { get; set; } = new();
    public bool PinsInitialized { get; set; }

    public int FocusMinutes { get; set; } = 25;
    public int BreakMinutes { get; set; } = 5;

    /// <summary>Off until you press Lyrics (song + artist are then looked up on lrclib.net).</summary>
    public bool LyricsEnabled { get; set; }
    public bool LyricsInPill { get; set; } = true;

    /// <summary>Small CPU / GPU / RAM strip instead of hiding while a full-screen game runs.</summary>
    public bool GameStrip { get; set; } = true;

    // Phase 5
    public bool NotificationsEnabled { get; set; } = true;
    public bool AgentStatus { get; set; } = true;
    public string TwitchChannel { get; set; } = "";
    public List<string> WebSites { get; set; } = new()
    {
        "ChatGPT|https://chatgpt.com", "Claude|https://claude.ai", "Google|https://www.google.com",
        "Translate|https://translate.google.com", "YouTube|https://m.youtube.com", "Maps|https://maps.google.com",
    };

    // Phase 6: look
    public string Theme { get; set; } = "black"; // black | glass | album
    public double Scale { get; set; } = 1.0;
    public double OffsetX { get; set; }
    /// <summary>Keep the strip under the closed island empty (like the Mac menu bar), so tabs aren't hidden.</summary>
    public bool ReserveTop { get; set; }
    /// <summary>Over a window that reaches under the island (maximized browser tabs), shrink to a thin line.</summary>
    public bool AutoTuck { get; set; }
    public List<string> TabOrder { get; set; } = new();
    public List<string> HiddenTabs { get; set; } = new();

    // Phase 7
    public bool DockEnabled { get; set; } = true;
    /// <summary>Bottom bar hides the Windows taskbar (given back exactly as it was when the bar is off or Island closes).</summary>
    public bool ReplaceTaskbar { get; set; } = true;
    /// <summary>Bottom bar slides away when an app window reaches down to it (push the mouse to the bottom edge to show it).</summary>
    public bool DockAutoHide { get; set; } = true;
    /// <summary>Apps you removed from the bottom bar (program paths or app names).</summary>
    public List<string> HiddenDockApps { get; set; } = new();
    /// <summary>Apps you chose to keep in the bottom bar (app names), shown first.</summary>
    public List<string> DockPins { get; set; } = new();
    // Bookkeeping so the taskbar always comes back the way it was.
    public bool TaskbarHidden { get; set; }
    public bool TaskbarWasAutoHide { get; set; }
    public bool WallpaperEnabled { get; set; }
    public string WallpaperVideo { get; set; } = "";

    static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch (Exception ex)
        {
            App.Log(ex);
            // Keep the unreadable file so the first save with defaults doesn't wipe the old settings for good.
            try { File.Copy(FilePath, Path.ChangeExtension(FilePath, ".broken.json"), true); } catch { }
        }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            // Write to a temp file, then swap it in: a crash or power cut mid-save can't leave a half-written file.
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex) { App.Log(ex); }
    }
}

/// <summary>"Start with Windows" via the per-user Run key. Only changed when the user ticks it in the tray menu.</summary>
public static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Island";

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is string;
        }
    }

    public static void Set(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k == null) return;
            if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue(Name, false);
        }
        catch (Exception ex) { App.Log(ex); }
    }
}
