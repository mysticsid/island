using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Island.Services;

public sealed class Notif
{
    public uint Id { get; init; }
    public string App { get; init; } = "";
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public DateTime When { get; init; } = DateTime.Now;
    public BitmapSource? Icon { get; init; }
    /// <summary>The sending app's id, used to open it when the alert is clicked.</summary>
    public string Aumid { get; init; } = "";
    public string Initial => App.Length > 0 ? App[..1].ToUpperInvariant() : "•";
    public string TimeText => When.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Reads new Windows notifications (WhatsApp, Mail, Teams…) so the island can show them.
/// Uses Windows' own notification listener; nothing leaves the PC.
/// </summary>
public sealed class NotificationService
{
    UserNotificationListener? _listener;
    readonly HashSet<uint> _seen = new();
    bool _running, _primed;

    public bool Available { get; private set; }
    public string Error { get; private set; } = "";

    /// <summary>Background thread.</summary>
    public event Action<Notif>? Arrived;

    public async Task StartAsync(Func<bool> enabled)
    {
        if (_running) return;
        try
        {
            _listener = UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                Error = "Windows is blocking notification access (Settings › Privacy › Notifications)";
                App.Log("Notification access: " + access);
                return;
            }
            Available = true;
        }
        catch (Exception ex)
        {
            Error = "Notifications aren't available on this PC";
            App.Log(ex);
            return;
        }

        _running = true;
        // Apps not installed from the Store can't subscribe to Windows' "changed" event, so Island asks every 3 seconds.
        // Each ask costs a little CPU, so it skips asking while the PC is locked / presenting / in a full-screen app.
        while (_running)
        {
            try
            {
                // 1 locked/screensaver, 2 full-screen app, 3 full-screen game, 4 presenting, 7 full-screen Store app.
                // Anything that arrived meanwhile still pops up afterwards (at most three at once).
                bool quiet = Native.QueryState(out int st) && st is 1 or 2 or 3 or 4 or 7;
                if (!_primed || (enabled() && !quiet)) await Poll();
            }
            catch (Exception ex) { App.Log("Notification poll: " + ex.Message); }
            await Task.Delay(3000);
        }
    }

    public void Stop() => _running = false;

    async Task Poll()
    {
        var list = await _listener!.GetNotificationsAsync(NotificationKinds.Toast);
        var ids = new HashSet<uint>();
        foreach (var n in list)
        {
            ids.Add(n.Id);
            if (_seen.Contains(n.Id)) continue;
            _seen.Add(n.Id);
            if (!_primed) continue; // don't replay what was already in the action centre
            var item = await Read(n);
            if (item != null) Arrived?.Invoke(item);
        }
        _seen.IntersectWith(ids); // forget dismissed ones
        _primed = true;
    }

    static async Task<Notif?> Read(UserNotification n)
    {
        string app = "", aumid = "";
        BitmapSource? icon = null;
        try { aumid = n.AppInfo?.AppUserModelId ?? ""; } catch { }
        try
        {
            app = n.AppInfo?.DisplayInfo?.DisplayName ?? "";
            var logo = n.AppInfo?.DisplayInfo?.GetLogo(new Windows.Foundation.Size(48, 48));
            if (logo != null)
            {
                using var ras = await logo.OpenReadAsync();
                using var s = ras.AsStreamForRead();
                var ms = new MemoryStream();
                await s.CopyToAsync(ms);
                ms.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = 48;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                icon = bi;
            }
        }
        catch { /* some apps don't expose a name or logo */ }

        var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
        if (binding == null) return null;
        var texts = binding.GetTextElements().Select(t => t.Text?.Trim() ?? "").Where(t => t.Length > 0).ToList();
        if (texts.Count == 0) return null;
        return new Notif
        {
            Id = n.Id,
            App = app.Length > 0 ? app : "Notification",
            Title = texts[0],
            Body = string.Join("  ", texts.Skip(1)),
            Icon = icon,
            Aumid = aumid,
        };
    }
}
