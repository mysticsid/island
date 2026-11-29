using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Island.Services;
using WF = System.Windows.Forms;
using SD = System.Drawing;

namespace Island;

public partial class App : Application
{
    Mutex? _mutex;
    WF.NotifyIcon? _tray;
    MainWindow? _win;
    Settings _settings = new();
    Hub? _hub;
    DockWindow? _dock;
    VideoWallpaper? _wallpaper;
    WF.ToolStripMenuItem? _islandItem, _notchItem, _lyricsItem, _gameItem, _dockItem, _startupItem;

    /// <summary>Settings window (or tray) changed something: push it to whatever cares.</summary>
    void ApplySetting(string what)
    {
        _win?.ApplySetting(what);
        switch (what)
        {
            case "dock": _dock?.Enable(_settings.DockEnabled); break;
            case "wallpaper":
                if (_settings.WallpaperEnabled) _wallpaper?.Start(_settings.WallpaperVideo);
                else _wallpaper?.Stop();
                break;
        }
        SyncTray();
    }

    void SyncTray()
    {
        if (_islandItem == null) return;
        _islandItem.Checked = _settings.Shape != "notch";
        _notchItem!.Checked = _settings.Shape == "notch";
        _lyricsItem!.Checked = _settings.LyricsInPill;
        _gameItem!.Checked = _settings.GameStrip;
        _dockItem!.Checked = _settings.DockEnabled;
        _startupItem!.Checked = AutoStart.IsEnabled;
    }

    static readonly object LogLock = new();

    public static void Log(object? msg)
    {
        try
        {
            lock (LogLock)
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "island.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Watchdog copy: waits for the real Island to end, then gives the Windows taskbar back. No windows at all.
        if (e.Args.Length == 2 && e.Args[0] == "--watchdog" && int.TryParse(e.Args[1], out int watchPid))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await Task.Run(() => TaskbarHider.RunWatchdog(watchPid));
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, @"Local\IslandApp.SingleInstance", out bool first);
        if (!first) { Shutdown(); return; }
        // An update downloaded last time: swap it in first (a tiny script copies it over and starts Island again).
        bool justUpdated = e.Args.Contains("--updated");
        if (!justUpdated && UpdateService.ApplyPending()) { _mutex.ReleaseMutex(); Shutdown(); return; }

        DispatcherUnhandledException += (_, a) => { Log(a.Exception); a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log(a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log(a.Exception); a.SetObserved(); };

        _settings = Settings.Load();
        Host.Settings = _settings;
        _hub = new Hub(_settings);
        _win = new MainWindow(_hub);
        _win.Show();
        Host.OpenSettings = () => SettingsWindow.ShowSingle(_settings, ApplySetting);
        CreateTray();

        TaskbarHider.StartWatchdog();
        if (!_settings.DockEnabled && _settings.TaskbarHidden) TaskbarHider.Restore(_settings); // left hidden by a crash
        _dock = new DockWindow(_hub);
        if (_settings.DockEnabled) _dock.Enable(true);
        _wallpaper = new VideoWallpaper();
        if (_settings.WallpaperEnabled) _wallpaper.Start(_settings.WallpaperVideo);
        DeckActions.Hub = _hub;
        _hub.Phone.DeckAction = DeckActions.Run;
        _hub.Phone.DeckApps = () => _settings.PinnedApps.ToList();

        Updates.Ready += v => Dispatcher.InvokeAsync(() => _win?.ShowUpdateReady(v, RestartForUpdate));
        Updates.Start();
        if (justUpdated) _win.ShowUpdated(UpdateService.Current.ToString(3));

        _ = _hub.Notifications.StartAsync(() => _settings.NotificationsEnabled);
        _ = _hub.Apps.LoadAsync();
        _ = _hub.Calendar.RefreshAsync();
        try { await _hub.Media.InitAsync(); }
        catch (Exception ex) { Log(ex); }
    }

    void CreateTray()
    {
        var menu = new WF.ContextMenuStrip();
        var settings = new WF.ToolStripMenuItem("Settings…") { Font = new SD.Font(menu.Font, SD.FontStyle.Bold) };
        settings.Click += (_, _) => Host.OpenSettings?.Invoke();

        _islandItem = new WF.ToolStripMenuItem("Floating island");
        _notchItem = new WF.ToolStripMenuItem("Notch");
        _islandItem.Click += (_, _) => { _settings.Shape = "island"; _settings.Save(); ApplySetting("shape"); };
        _notchItem.Click += (_, _) => { _settings.Shape = "notch"; _settings.Save(); ApplySetting("shape"); };

        _lyricsItem = new WF.ToolStripMenuItem("Lyrics on the closed island");
        _lyricsItem.Click += (_, _) => { _win?.SetLyricsInPill(!_settings.LyricsInPill); SyncTray(); };
        _gameItem = new WF.ToolStripMenuItem("Game stats in full-screen");
        _gameItem.Click += (_, _) => { _settings.GameStrip = !_settings.GameStrip; _settings.Save(); SyncTray(); };
        _dockItem = new WF.ToolStripMenuItem("Bottom bar (instead of the taskbar)");
        _dockItem.Click += (_, _) => { _settings.DockEnabled = !_settings.DockEnabled; _settings.Save(); ApplySetting("dock"); };

        _startupItem = new WF.ToolStripMenuItem("Start with Windows");
        _startupItem.Click += (_, _) => { AutoStart.Set(!AutoStart.IsEnabled); SyncTray(); };

        var quit = new WF.ToolStripMenuItem("Quit Island");
        quit.Click += (_, _) => Quit();

        menu.Items.Add(settings);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(new WF.ToolStripLabel("Shape") { ForeColor = SD.Color.Gray });
        menu.Items.Add(_islandItem);
        menu.Items.Add(_notchItem);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(_lyricsItem);
        menu.Items.Add(_gameItem);
        menu.Items.Add(_dockItem);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(_startupItem);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(quit);
        menu.Opening += (_, _) => SyncTray();
        SyncTray();

        _tray = new WF.NotifyIcon { Icon = MakeIcon(), Text = "Island", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => Host.OpenSettings?.Invoke();
    }

    public static readonly UpdateService Updates = new();

    void RestartForUpdate()
    {
        if (UpdateService.ApplyPending()) Quit();
    }

    void Quit()
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _wallpaper?.Stop();
        _dock?.Enable(false);   // also gives the Windows taskbar back
        WebDrawer.CloseIfOpen();
        _hub?.Notifications.Stop();
        _hub?.Chat.Stop();
        _hub?.Agents.Dispose();
        _hub?.Phone.Stop();
        _hub?.Gpu.Dispose();
        _hub?.Clipboard.SaveNow();
        _hub?.Audio.Dispose();
        Shutdown();
    }

    static SD.Icon MakeIcon()
    {
        try
        {
            // The app's own icon (Island.ico, built into the exe), at tray size.
            var ico = Path.Combine(AppContext.BaseDirectory, "Island.ico");
            if (File.Exists(ico)) return new SD.Icon(ico, WF.SystemInformation.SmallIconSize);
            var exe = SD.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            if (exe != null) return exe;
        }
        catch (Exception ex) { Log(ex); }
        return DrawIcon();
    }

    static SD.Icon DrawIcon()
    {
        var bmp = new SD.Bitmap(32, 32);
        using (var g = SD.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(SD.Color.Transparent);
            using var path = new SD.Drawing2D.GraphicsPath();
            var r = new SD.RectangleF(2, 9, 28, 14);
            float d = 14;
            path.AddArc(r.X, r.Y, d, d, 90, 180);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            path.CloseFigure();
            g.FillPath(SD.Brushes.Black, path);
            using var pen = new SD.Pen(SD.Color.White, 2);
            g.DrawPath(pen, path);
            g.FillEllipse(SD.Brushes.White, 20, 13, 6, 6);
        }
        return SD.Icon.FromHandle(bmp.GetHicon());
    }
}
