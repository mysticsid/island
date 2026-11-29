using System;
using System.Collections.Generic;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Island.Services;

/// <summary>
/// Speaker volume and one mute for every microphone. ("Is a mic in use" lives in MicMonitor.)
/// All COM calls stay on the UI thread.
/// </summary>
public sealed class AudioService : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator _en = new();
    MMDevice? _out;
    readonly List<MMDevice> _mics = new();

    /// <summary>Volume, mute or default speaker changed. Fires on any thread.</summary>
    public event Action? OutputChanged;

    public AudioService()
    {
        AttachOutput();
        LoadMics();
        try { _en.RegisterEndpointNotificationCallback(this); } catch (Exception ex) { App.Log(ex); }
    }

    void AttachOutput()
    {
        try
        {
            if (_out != null) _out.AudioEndpointVolume.OnVolumeNotification -= OnVolume;
            _out = _en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _out.AudioEndpointVolume.OnVolumeNotification += OnVolume;
        }
        catch { _out = null; }
        OutputChanged?.Invoke();
    }

    // "Mute every mic" is a promise: while it's on, a mic that turns up later (earbuds, a webcam) is muted too.
    bool _keepMuted;
    bool _loaded;

    /// <summary>UI thread; a mic was plugged in, connected or removed.</summary>
    public event Action? MicsChanged;

    void LoadMics()
    {
        foreach (var m in _mics) m.Dispose();
        _mics.Clear();
        try
        {
            foreach (var d in _en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) _mics.Add(d);
        }
        catch (Exception ex) { App.Log(ex); }
        if (!_loaded)
        {
            _loaded = true;
            _keepMuted = MicMuted; // muted when Island starts = keep it that way
        }
        else if (_keepMuted)
        {
            foreach (var m in _mics)
                try { if (!m.AudioEndpointVolume.Mute) { m.AudioEndpointVolume.Mute = true; App.Log($"Muted new mic: {m.FriendlyName}"); } }
                catch (Exception ex) { App.Log(ex); }
        }
        MicsChanged?.Invoke();
    }

    void OnVolume(AudioVolumeNotificationData d) => OutputChanged?.Invoke();

    public bool HasOutput => _out != null;

    /// <summary>How loud the speakers are playing right now, 0..1 (left, right). Used for the live visualizer.</summary>
    public (float left, float right) Peaks
    {
        get
        {
            try
            {
                var m = _out?.AudioMeterInformation;
                if (m == null) return (0, 0);
                var pv = m.PeakValues;
                return pv.Count >= 2 ? (pv[0], pv[1]) : (m.MasterPeakValue, m.MasterPeakValue);
            }
            catch { return (0, 0); }
        }
    }
    public bool HasMic => _mics.Count > 0;

    public float Volume
    {
        get { try { return _out?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0; } catch { return 0; } }
        set { try { if (_out != null) _out.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(value, 0f, 1f); } catch { } }
    }

    public bool OutputMuted
    {
        get { try { return _out?.AudioEndpointVolume.Mute ?? false; } catch { return false; } }
        set { try { if (_out != null) _out.AudioEndpointVolume.Mute = value; } catch { } }
    }

    /// <summary>True when every microphone is muted.</summary>
    public bool MicMuted
    {
        get
        {
            if (_mics.Count == 0) return false;
            try
            {
                foreach (var m in _mics) if (!m.AudioEndpointVolume.Mute) return false;
                return true;
            }
            catch { return false; }
        }
    }

    public void SetMicMuted(bool muted)
    {
        _keepMuted = muted;
        foreach (var m in _mics)
        {
            try { m.AudioEndpointVolume.Mute = muted; } catch (Exception ex) { App.Log(ex); }
        }
    }

    // ---- device notifications (arrive on a COM thread) ----
    void OnUi(Action a) => Application.Current?.Dispatcher.InvokeAsync(a);

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) OnUi(AttachOutput);
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => OnUi(LoadMics);
    public void OnDeviceAdded(string pwstrDeviceId) => OnUi(LoadMics);
    public void OnDeviceRemoved(string deviceId) => OnUi(LoadMics);
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _en.UnregisterEndpointNotificationCallback(this); } catch { }
        foreach (var m in _mics) m.Dispose();
        _out?.Dispose();
        _en.Dispose();
    }
}
