using System;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Island.Services;

namespace Island;

/// <summary>Small bridge so tabs can ask the island window for things without passing it around.</summary>
public static class Host
{
    /// <summary>Let the island take keyboard focus (it normally never does).</summary>
    public static Action? RequestKeyboard;

    /// <summary>Close the island card.</summary>
    public static Action? CloseIsland;

    public static Settings Settings { get; set; } = new();

    /// <summary>Installed apps (Start menu), for opening and dropping apps from any tab.</summary>
    public static AppCatalog? Apps { get; set; }

    /// <summary>Open the settings window.</summary>
    public static Action? OpenSettings;

    /// <summary>Clicking this text box lets the island accept typing.</summary>
    public static void MakeTypable(Control tb)
    {
        tb.PreviewMouseLeftButtonDown += (_, _) =>
        {
            RequestKeyboard?.Invoke();
            tb.Dispatcher.InvokeAsync(() => { tb.Focus(); Keyboard.Focus(tb); }, DispatcherPriority.Input);
        };
    }
}

/// <summary>Every service the island uses, created once at startup.</summary>
public sealed class Hub
{
    public Hub(Settings settings)
    {
        Settings = settings;
        Audio = new AudioService();
        Clipboard = new ClipboardService();
        Shelf = new ShelfService();
        Reminders = new ReminderService();
        Todos = new TodoService();
        Calendar = new CalendarService();
        // The phone page reads the shelf from the web server's thread, so it asks the UI thread for a copy.
        Phone = new PhoneServer(() => System.Windows.Application.Current.Dispatcher.Invoke(() =>
            (System.Collections.Generic.IReadOnlyList<PhoneServer.SharedFile>)System.Linq.Enumerable.ToList(
                System.Linq.Enumerable.Select(Shelf.Items, i => new PhoneServer.SharedFile(i.Path, i.Name, i.IsFolder)))));
    }

    public AgentMonitor Agents { get; } = new();
    public NotificationService Notifications { get; } = new();
    public TwitchChat Chat { get; } = new();
    /// <summary>Recent notifications, newest first (UI thread only).</summary>
    public System.Collections.ObjectModel.ObservableCollection<Notif> NotifHistory { get; } = new();

    public LyricsService Lyrics { get; } = new();
    public PhoneServer Phone { get; }
    public GpuStats Gpu { get; } = new();

    public Settings Settings { get; }
    public MediaService Media { get; } = new();
    public AudioService Audio { get; }
    public BrightnessService Brightness { get; } = new();
    public RadioService Radios { get; } = new();
    public ClipboardService Clipboard { get; }
    public ShelfService Shelf { get; }
    public ReminderService Reminders { get; }
    public FocusService Focus { get; } = new();
    public SystemStats Stats { get; } = new();
    public WeatherService Weather { get; } = new();
    public TodoService Todos { get; }
    public AppCatalog Apps { get; } = new();
    public CalendarService Calendar { get; }
}
