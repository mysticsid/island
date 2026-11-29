using System;
using System.Threading.Tasks;
using Windows.Devices.Radios;

namespace Island.Services;

/// <summary>Wi-Fi and Bluetooth on/off through Windows' radio API.</summary>
public sealed class RadioService
{
    bool _started;

    public Radio? Wifi { get; private set; }
    public Radio? Bluetooth { get; private set; }

    /// <summary>Fires on a background thread.</summary>
    public event Action? Changed;

    public async Task InitAsync()
    {
        if (_started) return;
        _started = true;
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed)
            {
                App.Log($"Radio access: {access}");
                return;
            }
            foreach (var r in await Radio.GetRadiosAsync())
            {
                if (r.Kind == RadioKind.WiFi && Wifi == null) Wifi = r;
                else if (r.Kind == RadioKind.Bluetooth && Bluetooth == null) Bluetooth = r;
                else continue;
                r.StateChanged += (_, _) => Changed?.Invoke();
            }
        }
        catch (Exception ex) { App.Log(ex); }
        Changed?.Invoke();
    }

    public static async Task ToggleAsync(Radio? r)
    {
        if (r == null) return;
        try
        {
            var result = await r.SetStateAsync(r.State == RadioState.On ? RadioState.Off : RadioState.On);
            if (result != RadioAccessStatus.Allowed) App.Log($"Radio toggle {r.Kind}: {result}");
        }
        catch (Exception ex) { App.Log(ex); }
    }
}
