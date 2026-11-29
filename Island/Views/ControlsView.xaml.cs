using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.Services;
using Windows.Devices.Radios;

namespace Island.Views;

public partial class ControlsView : UserControl
{
    AudioService? _audio;
    BrightnessService? _bri;
    RadioService? _radios;
    Action? _toggleMic;

    static readonly Brush On = Frozen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    static readonly Brush Muted = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)));
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public ControlsView()
    {
        InitializeComponent();
    }

    Brush Tile => (Brush)FindResource("Tile");

    public void Bind(AudioService audio, BrightnessService bri, RadioService radios, Action toggleMic)
    {
        _audio = audio;
        _bri = bri;
        _radios = radios;
        _toggleMic = toggleMic;

        VolSlider.ValueChanging += v =>
        {
            _audio.Volume = (float)v;
            if (v > 0 && _audio.OutputMuted) _audio.OutputMuted = false;
            VolText.Text = $"{v * 100:0}";
        };
        BriSlider.ValueChanging += v =>
        {
            int p = (int)Math.Round(v * 100);
            _bri.Set(p);
            BriText.Text = $"{p}";
        };
        _radios.Changed += () => Dispatcher.InvokeAsync(RefreshRadios);
        // Joining or leaving a network updates the Wi-Fi tile (an event, not polling).
        Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += _ => Dispatcher.InvokeAsync(RefreshRadios);

        RefreshAudio();
        RefreshMic();
        _ = InitAsync();
    }

    async Task InitAsync()
    {
        try
        {
            var b = await _bri!.InitAsync();
            if (b is int v)
            {
                BriSlider.Value = v / 100.0;
                BriText.Text = $"{v}";
            }
            else
            {
                BriTile.IsEnabled = false;
                BriTile.Opacity = 0.4;
                BriTile.ToolTip = "This screen doesn't let apps change brightness";
                BriText.Text = "–";
            }
            await _radios!.InitAsync();
        }
        catch (Exception ex) { App.Log(ex); }
        RefreshRadios();
    }

    public void SetHotkeyLabel(string label) =>
        MicChip.ToolTip = label.Length > 0 ? $"Mute every mic ({label})" : "Mute every mic";

    public void Refresh()
    {
        RefreshAudio();
        RefreshRadios();
        RefreshMic();
    }

    public void RefreshAudio()
    {
        if (_audio == null) return;
        float v = _audio.Volume;
        VolSlider.Value = v;
        if (!VolSlider.IsDragging) VolText.Text = $"{v * 100:0}";
        bool muted = _audio.OutputMuted || v <= 0.001f;
        VolIcon.Content = muted ? "" : "";
        VolIcon.IsEnabled = _audio.HasOutput;
    }

    public void RefreshMic()
    {
        if (_audio == null) return;
        if (!_audio.HasMic)
        {
            MicChip.IsEnabled = false;
            MicSub.Text = "None found";
            MicChip.Background = Tile;
            return;
        }
        MicChip.IsEnabled = true;
        bool m = _audio.MicMuted;
        MicChip.Background = m ? Muted : Tile;
        MicSub.Text = m ? "Muted" : "Live";
    }

    void RefreshRadios()
    {
        SetChip(WifiChip, WifiSub, _radios?.Wifi);
        SetChip(BtChip, BtSub, _radios?.Bluetooth);
        if (_radios?.Wifi is { State: RadioState.On })
        {
            string? name = WifiScanner.ConnectedSsid();
            WifiSub.Text = name ?? "Not connected";
            WifiChip.ToolTip = name != null ? $"Connected to {name}" : null;
        }
        if (_radios?.Bluetooth is { State: RadioState.On }) _ = ShowBtConnectedSoon();
    }

    /// <summary>An audio device came or went (often a Bluetooth headset): update the Bluetooth tile.</summary>
    public void RefreshDevices()
    {
        if (_radios?.Bluetooth is { State: RadioState.On }) _ = ShowBtConnected();
    }

    int _btCheck;

    /// <summary>Devices take a few seconds to reconnect after Bluetooth comes on, so look again a little later.</summary>
    async Task ShowBtConnectedSoon()
    {
        int me = ++_btCheck;
        await ShowBtConnected();
        foreach (int ms in new[] { 4000, 8000 })
        {
            await Task.Delay(ms);
            if (me != _btCheck) return;
            await ShowBtConnected();
        }
    }

    /// <summary>Bluetooth tile shows what's connected (e.g. your earbuds), like the Wi-Fi tile shows the network.</summary>
    async Task ShowBtConnected()
    {
        try
        {
            var names = new List<string>();
            foreach (var aqs in new[]
            {
                Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromConnectionStatus(Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected),
                Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected),
            })
                foreach (var d in await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(aqs))
                    if (!string.IsNullOrWhiteSpace(d.Name) && !names.Contains(d.Name)) names.Add(d.Name);
            if (_radios?.Bluetooth is not { State: RadioState.On }) return;
            BtSub.Text = names.Count switch { 0 => "On", 1 => names[0], _ => $"{names[0]} +{names.Count - 1}" };
            BtChip.ToolTip = names.Count > 0 ? "Connected: " + string.Join(", ", names) : null;
        }
        catch (Exception ex) { App.Log($"Bluetooth connected: {ex.Message}"); }
    }

    /// <summary>
    /// Name of the Wi-Fi network you're on. Uses the connection profile's name (Windows names it after the network),
    /// which, unlike reading the SSID directly, doesn't need location permission on Windows 11.
    /// </summary>
    static string? WifiName()
    {
        try
        {
            var net = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            if (net is { IsWlanConnectionProfile: true }) return net.ProfileName;
            foreach (var p in Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles())
                if (p.IsWlanConnectionProfile && p.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None)
                    return p.ProfileName;
        }
        catch (Exception ex) { App.Log($"Wi-Fi name: {ex.Message}"); }
        return null;
    }

    void SetChip(Button chip, TextBlock sub, Radio? r)
    {
        if (r == null)
        {
            chip.IsEnabled = false;
            chip.Background = Tile;
            sub.Text = "Unavailable";
            return;
        }
        chip.IsEnabled = true;
        bool on = r.State == RadioState.On;
        chip.Background = on ? On : Tile;
        sub.Text = on ? "On" : "Off";
    }

    void VolIcon_Click(object sender, RoutedEventArgs e)
    {
        if (_audio == null) return;
        _audio.OutputMuted = !_audio.OutputMuted;
        RefreshAudio();
    }

    // ---------------- Wi-Fi / Bluetooth lists ----------------

    enum ListKind { Wifi, Bluetooth }
    ListKind _list;
    BluetoothScanner? _bt;
    string? _askPasswordFor;   // network whose password row is open
    string _rowNote = "";      // a short message under the list (errors)
    List<WifiNet> _nets = new();
    bool _scanning;

    void WifiList_Click(object sender, RoutedEventArgs e) { e.Handled = true; OpenList(ListKind.Wifi); }
    void BtList_Click(object sender, RoutedEventArgs e) { e.Handled = true; OpenList(ListKind.Bluetooth); }

    void OpenList(ListKind k)
    {
        _list = k;
        _askPasswordFor = null;
        _rowNote = "";
        ListTitle.Text = k == ListKind.Wifi ? "Wi-Fi" : "Bluetooth";
        MainPanel.Visibility = Visibility.Collapsed;
        ListPanel.Visibility = Visibility.Visible;
        _ = Scan();
    }

    /// <summary>Back to the controls (also used when the island closes).</summary>
    public void CloseList()
    {
        _bt?.Stop();
        ListPanel.Visibility = Visibility.Collapsed;
        MainPanel.Visibility = Visibility.Visible;
    }

    void Back_Click(object sender, RoutedEventArgs e) => CloseList();
    void Refresh_Click(object sender, RoutedEventArgs e) { _rowNote = ""; _ = Scan(); }

    void ListSettings_Click(object sender, RoutedEventArgs e) =>
        OpenUri(_list == ListKind.Wifi ? "ms-settings:network-wifi" : "ms-settings:bluetooth");

    static void OpenUri(string uri)
    {
        Host.CloseIsland?.Invoke();
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
    }

    async Task Scan()
    {
        var radio = _list == ListKind.Wifi ? _radios?.Wifi : _radios?.Bluetooth;
        if (radio is not { State: RadioState.On })
        {
            ListStatus.Text = "Off";
            ShowMessage($"Turn {ListTitle.Text} on to see what's nearby.", "Turn on", async () => { await RadioService.ToggleAsync(radio); await Task.Delay(1500); _ = Scan(); });
            return;
        }
        if (_list == ListKind.Wifi)
        {
            if (_scanning) return;
            _scanning = true;            ListStatus.Text = "Searching…";
            if (_nets.Count == 0) ShowMessage("Looking for networks…");
            var (nets, problem) = await WifiScanner.ScanAsync();
            _scanning = false;
            if (_list != ListKind.Wifi || ListPanel.Visibility != Visibility.Visible) return;
            _nets = nets;
            ListStatus.Text = problem == null ? (nets.Count == 1 ? "1 network" : $"{nets.Count} networks") : "";
            if (problem == WifiScanner.LocationHint)
                ShowMessage(problem, "Location settings", () => { OpenUri("ms-settings:privacy-location"); return Task.CompletedTask; });
            else if (problem != null) ShowMessage(problem);
            else BuildWifiRows();
        }
        else
        {
            ListStatus.Text = "Searching…";
            ShowMessage("Looking for devices…");
            if (_bt == null)
            {
                _bt = new BluetoothScanner();
                _bt.Changed += () => Dispatcher.InvokeAsync(() => { if (_list == ListKind.Bluetooth && ListPanel.IsVisible) BuildBtRows(); });
                _bt.Finished += () => Dispatcher.InvokeAsync(() => { if (_list == ListKind.Bluetooth) ListStatus.Text = $"{_bt.Devices.Count} found"; });
            }
            _bt.Start(TimeSpan.FromSeconds(20));
        }
    }

    void ShowMessage(string text, string? button = null, Func<Task>? act = null)
    {
        ListRows.Children.Clear();
        var panel = new StackPanel { Margin = new Thickness(4, 14, 4, 0) };
        panel.Children.Add(new TextBlock { Text = text, FontSize = 12.5, Foreground = Sub, TextWrapping = TextWrapping.Wrap });
        if (button != null && act != null)
        {
            var b = new Button { Content = button, Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            b.Click += async (_, _) => { try { await act(); } catch (Exception ex) { App.Log(ex); } };
            panel.Children.Add(b);
        }
        ListRows.Children.Add(panel);
    }

    Brush Sub => (Brush)FindResource("Sub");

    /// <summary>One list line: icon · name (+ small detail) · right side.</summary>
    Grid Row(string glyph, string name, string detail, UIElement? right, Action? click, string? tip = null, bool highlight = false)
    {
        var bg = new Border { CornerRadius = new CornerRadius(10), Background = highlight ? (Brush)FindResource("Tile") : Brushes.Transparent };
        var g = new Grid { Height = 38, Background = Brushes.Transparent, Cursor = click != null ? System.Windows.Input.Cursors.Hand : null, ToolTip = tip };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(bg);
        Grid.SetColumnSpan(bg, 3);
        var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = highlight ? On : Brushes.White };
        g.Children.Add(icon);
        var text = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = name, FontSize = 13, FontWeight = highlight ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 });
        if (detail.Length > 0) text.Children.Add(new TextBlock { Text = detail, FontSize = 11.5, Foreground = Sub, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        if (right != null) { Grid.SetColumn(right, 2); g.Children.Add(right); }
        if (click != null)
        {
            var hover = (Brush)FindResource("Tile");
            g.MouseEnter += (_, _) => { if (!highlight) bg.Background = hover; };
            g.MouseLeave += (_, _) => { if (!highlight) bg.Background = Brushes.Transparent; };
            g.MouseLeftButtonUp += (_, e) => { if (e.OriginalSource is not Button) click(); };
        }
        return g;
    }

    TextBlock RightText(string t, Brush? fg = null) => new()
    {
        Text = t, FontSize = 12, Foreground = fg ?? Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
    };

    static string Bars(int bars) => bars switch { <= 1 => "", 2 => "", 3 => "", _ => "" };

    void BuildWifiRows()
    {
        ListRows.Children.Clear();
        if (_nets.Count == 0) { ShowMessage("No networks in range."); return; }
        foreach (var n in _nets)
        {
            if (n.Connected)
            {
                var off = new Button { Content = "Disconnect", Style = (Style)FindResource("TextButton"), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                off.Click += async (_, _) => { WifiScanner.Disconnect(); await Task.Delay(1200); _ = Scan(); };
                ListRows.Children.Add(Row(Bars(n.Bars), n.Ssid, "Connected", off, null, highlight: true));
                continue;
            }
            var right = n.Secure ? new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("Icons"), FontSize = 12, Foreground = Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) } : RightText("Open");
            var net = n;
            ListRows.Children.Add(Row(Bars(n.Bars), n.Ssid, "", right, () => _ = Join(net, null)));
            if (_askPasswordFor == n.Ssid) ListRows.Children.Add(PasswordRow(n));
        }
        if (_rowNote.Length > 0)
            ListRows.Children.Add(new TextBlock { Text = _rowNote, FontSize = 12, Foreground = Muted, Margin = new Thickness(10, 6, 10, 0), TextWrapping = TextWrapping.Wrap });
    }

    FrameworkElement PasswordRow(WifiNet n)
    {
        var box = new PasswordBox { Height = 32, FontSize = 13, Padding = new Thickness(10, 6, 10, 0), Background = (Brush)FindResource("Tile"), Foreground = Brushes.White, BorderThickness = new Thickness(0), CaretBrush = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center };
        Host.MakeTypable(box);
        var join = new Button { Content = "Join", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("TextButton"), Margin = new Thickness(6, 0, 0, 0) };
        join.Click += (_, _) => { if (box.Password.Length > 0) _ = Join(n, box.Password); };
        box.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && box.Password.Length > 0) { e.Handled = true; _ = Join(n, box.Password); } };
        cancel.Click += (_, _) => { _askPasswordFor = null; _rowNote = ""; BuildWifiRows(); };
        var g = new Grid { Margin = new Thickness(36, 2, 6, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = box });
        Grid.SetColumn(join, 1); g.Children.Add(join);
        Grid.SetColumn(cancel, 2); g.Children.Add(cancel);
        Dispatcher.InvokeAsync(() => { Host.RequestKeyboard?.Invoke(); box.Focus(); System.Windows.Input.Keyboard.Focus(box); }, System.Windows.Threading.DispatcherPriority.Input);
        return g;
    }

    async Task Join(WifiNet n, string? password)
    {
        _rowNote = "";
        ListStatus.Text = $"Joining {n.Ssid}…";
        var status = await WifiScanner.ConnectAsync(n, password);
        if (status == Windows.Devices.WiFi.WiFiConnectionStatus.Success)
        {
            _askPasswordFor = null;
            await Task.Delay(800);
            _ = Scan();
            RefreshRadios();
            return;
        }
        ListStatus.Text = "";
        if (n.Secure)
        {
            // No saved password (or a wrong one): ask for it.
            _rowNote = password != null ? "That password didn't work." : "";
            _askPasswordFor = n.Ssid;
        }
        else _rowNote = "Couldn't join that network.";
        BuildWifiRows();
    }

    static string DeviceGlyph(string name)
    {
        var s = name.ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(s, "bud|pod|head|ear|air|sound|speaker|jbl|boat|sony|bose|audio|wh-|wf-|nirvana|rockerz")) return "";
        if (s.Contains("keyboard") || s.Contains("keys")) return "";
        if (s.Contains("mouse") || s.Contains("mx ")) return "";
        if (s.Contains("watch") || s.Contains("band")) return "";
        if (s.Contains("phone") || s.Contains("galaxy") || s.Contains("redmi") || s.Contains("pixel") || s.Contains("oneplus") || s.Contains("vivo") || s.Contains("oppo") || s.Contains("realme")) return "";
        if (s.Contains("controller") || s.Contains("xbox") || s.Contains("gamepad")) return "";
        return "";
    }

    void BuildBtRows()
    {
        if (_bt == null) return;
        var list = _bt.Devices;
        ListRows.Children.Clear();
        if (list.Count == 0) { ShowMessage("Looking for devices… Put the device in pairing mode to see it here."); return; }
        ListStatus.Text = $"{list.Count} found";
        foreach (var d in list)
        {
            var dev = d;
            if (d.Connected)
                ListRows.Children.Add(Row(DeviceGlyph(d.Name), d.Name, "Connected", RightText("Settings"), () => OpenUri("ms-settings:bluetooth"),
                    "Disconnect or remove it in Windows Bluetooth settings", highlight: true));
            else if (d.Paired)
                ListRows.Children.Add(Row(DeviceGlyph(d.Name), d.Name, "Paired", RightText("Settings"), () => OpenUri("ms-settings:bluetooth"),
                    "Windows only lets its own Bluetooth settings connect paired devices"));
            else
                ListRows.Children.Add(Row(DeviceGlyph(d.Name), d.Name, "", RightText("Pair", On), () => _ = Pair(dev)));
        }
        if (_rowNote.Length > 0)
            ListRows.Children.Add(new TextBlock { Text = _rowNote, FontSize = 12, Foreground = Muted, Margin = new Thickness(10, 6, 10, 0), TextWrapping = TextWrapping.Wrap });
    }

    async Task Pair(BtDevice d)
    {
        _rowNote = "";
        ListStatus.Text = $"Pairing {d.Name}…";
        _rowNote = await BluetoothScanner.PairAsync(d);
        ListStatus.Text = _rowNote.Length == 0 ? $"Paired {d.Name}" : "";
        BuildBtRows();
    }

    void Wifi_Click(object sender, RoutedEventArgs e) => _ = RadioService.ToggleAsync(_radios?.Wifi);
    void Bt_Click(object sender, RoutedEventArgs e) => _ = RadioService.ToggleAsync(_radios?.Bluetooth);
    void Mic_Click(object sender, RoutedEventArgs e) => _toggleMic?.Invoke();

    void Snip_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true }); }
        catch (Exception ex) { App.Log(ex); }
    }
}
