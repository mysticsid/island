using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFi;
using Windows.Security.Credentials;

namespace Island.Services;

/// <summary>A Wi-Fi network in range.</summary>
public sealed record WifiNet(string Ssid, int Bars, bool Secure, bool Connected, WiFiAvailableNetwork Raw);

/// <summary>Lists Wi-Fi networks in range and joins them, through Windows' Wi-Fi API.</summary>
public static class WifiScanner
{
    static WiFiAdapter? _adapter;

    /// <summary>Scans (takes a few seconds). Problem is a plain-English reason when the list can't be read.</summary>
    public static async Task<(List<WifiNet> nets, string? problem)> ScanAsync()
    {
        try
        {
            var access = await WiFiAdapter.RequestAccessAsync();
            if (access != WiFiAccessStatus.Allowed) return (new(), LocationHint);
            if (_adapter == null) _adapter = (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault();
            if (_adapter == null) return (new(), "No Wi-Fi adapter found.");
            await _adapter.ScanAsync();
            string current = ConnectedSsid() ?? "";
            var all = _adapter.NetworkReport.AvailableNetworks;
            var named = all.Where(n => !string.IsNullOrWhiteSpace(n.Ssid)).ToList();
            // Windows 11 hides network names from apps when location access is off.
            if (all.Count > 0 && named.Count == 0) return (new(), LocationHint);
            var list = named
                .GroupBy(n => n.Ssid)
                .Select(g => g.OrderByDescending(n => n.SignalBars).First())
                .Select(n => new WifiNet(n.Ssid, n.SignalBars,
                    n.SecuritySettings.NetworkAuthenticationType is not (Windows.Networking.Connectivity.NetworkAuthenticationType.Open80211 or Windows.Networking.Connectivity.NetworkAuthenticationType.None),
                    n.Ssid == current, n))
                .OrderByDescending(n => n.Connected).ThenByDescending(n => n.Bars).ThenBy(n => n.Ssid)
                .ToList();
            return (list, null);
        }
        catch (Exception ex)
        {
            App.Log($"Wi-Fi scan: {ex.Message}");
            return (new(), "Couldn't scan for networks.");
        }
    }

    /// <summary>The network you're on right now (its real name), or null.</summary>
    public static string? ConnectedSsid()
    {
        try
        {
            var net = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            if (net is not { IsWlanConnectionProfile: true })
                net = Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles()
                    .FirstOrDefault(p => p.IsWlanConnectionProfile && p.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None);
            if (net == null) return null;
            string? ssid = null;
            try { ssid = net.WlanConnectionProfileDetails?.GetConnectedSsid(); } catch { }
            return string.IsNullOrEmpty(ssid) ? net.ProfileName : ssid;
        }
        catch (Exception ex) { App.Log($"Wi-Fi name: {ex.Message}"); return null; }
    }

    public const string LocationHint = "Windows only shows nearby network names to apps when Location is on.";

    /// <summary>Joins a network. Without a password it uses the saved one (if Windows has it).</summary>
    public static async Task<WiFiConnectionStatus> ConnectAsync(WifiNet n, string? password)
    {
        if (_adapter == null) return WiFiConnectionStatus.UnspecifiedFailure;
        try
        {
            var result = password == null
                ? await _adapter.ConnectAsync(n.Raw, WiFiReconnectionKind.Automatic)
                : await _adapter.ConnectAsync(n.Raw, WiFiReconnectionKind.Automatic, new PasswordCredential { Password = password });
            return result.ConnectionStatus;
        }
        catch (Exception ex)
        {
            App.Log($"Wi-Fi connect: {ex.Message}");
            return WiFiConnectionStatus.UnspecifiedFailure;
        }
    }

    public static void Disconnect()
    {
        try { _adapter?.Disconnect(); } catch (Exception ex) { App.Log(ex); }
    }
}

/// <summary>A Bluetooth device: paired ones and ones nearby that can be paired.</summary>
public sealed class BtDevice
{
    public required DeviceInformation Info { get; init; }
    public string Name => Info.Name;
    public bool Paired => Get("System.Devices.Aep.IsPaired");
    public bool Connected => Get("System.Devices.Aep.IsConnected");
    bool Get(string key) => Info.Properties.TryGetValue(key, out var v) && v is bool b && b;
}

/// <summary>Watches for Bluetooth devices (classic and low-energy) for a short while.</summary>
public sealed class BluetoothScanner
{
    // Classic Bluetooth and Bluetooth LE protocol ids.
    const string Selector =
        "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
        "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\")";

    static readonly string[] Props = { "System.Devices.Aep.IsPaired", "System.Devices.Aep.IsConnected", "System.Devices.Aep.SignalStrength" };

    DeviceWatcher? _watcher;
    readonly Dictionary<string, BtDevice> _devices = new();

    /// <summary>Background thread; the list changed.</summary>
    public event Action? Changed;
    public event Action? Finished;

    public IReadOnlyList<BtDevice> Devices
    {
        get
        {
            lock (_devices)
                return _devices.Values.Where(d => !string.IsNullOrWhiteSpace(d.Name))
                    .GroupBy(d => d.Name).Select(g => g.OrderByDescending(d => d.Connected).ThenByDescending(d => d.Paired).First())
                    .OrderByDescending(d => d.Connected).ThenByDescending(d => d.Paired).ThenBy(d => d.Name).ToList();
        }
    }

    public void Start(TimeSpan forHowLong)
    {
        Stop();
        lock (_devices) _devices.Clear();
        var w = DeviceInformation.CreateWatcher(Selector, Props, DeviceInformationKind.AssociationEndpoint);
        w.Added += (_, d) => { lock (_devices) _devices[d.Id] = new BtDevice { Info = d }; Changed?.Invoke(); };
        w.Updated += (_, u) => { lock (_devices) if (_devices.TryGetValue(u.Id, out var d)) d.Info.Update(u); Changed?.Invoke(); };
        w.Removed += (_, u) => { lock (_devices) _devices.Remove(u.Id); Changed?.Invoke(); };
        w.EnumerationCompleted += (_, _) => Changed?.Invoke();
        w.Stopped += (_, _) => Finished?.Invoke();
        _watcher = w;
        try { w.Start(); } catch (Exception ex) { App.Log($"Bluetooth scan: {ex.Message}"); Finished?.Invoke(); return; }
        // Discovery uses the radio hard; stop after a while.
        _ = Task.Delay(forHowLong).ContinueWith(_ => { if (_watcher == w) Stop(); });
    }

    public void Stop()
    {
        var w = _watcher;
        _watcher = null;
        if (w == null) return;
        try
        {
            if (w.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) w.Stop();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Pairs with a nearby device; Windows shows its own prompt if a PIN is needed.</summary>
    public static async Task<string> PairAsync(BtDevice d)
    {
        try
        {
            var r = await d.Info.Pairing.PairAsync();
            return r.Status switch
            {
                DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired => "",
                DevicePairingResultStatus.AuthenticationTimeout => "It took too long. Put the device in pairing mode and try again.",
                DevicePairingResultStatus.RejectedByHandler or DevicePairingResultStatus.ConnectionRejected => "The device said no.",
                _ => "Couldn't pair. Put the device in pairing mode and try again.",
            };
        }
        catch (Exception ex) { App.Log(ex); return "Couldn't pair."; }
    }
}
