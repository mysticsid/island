using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.Services;

namespace Island.Views;

public partial class FocusView : UserControl
{
    FocusService? _f;
    bool _ready;

    static readonly Brush FocusColor = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));
    static readonly Brush BreakColor = Frozen(new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58)));
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public FocusView()
    {
        InitializeComponent();
    }

    public void Bind(FocusService f)
    {
        _f = f;
        var s = Host.Settings;
        Check(FocusChoices, s.FocusMinutes);
        Check(BreakChoices, s.BreakMinutes);
        _ready = true;
        if (!f.Running) f.Stop(s.FocusMinutes);
        f.Changed += () => Dispatcher.InvokeAsync(Render);
        Render();
    }

    static void Check(Panel p, int minutes)
    {
        var rb = p.Children.OfType<RadioButton>().FirstOrDefault(r => (string)r.Tag == minutes.ToString())
                 ?? p.Children.OfType<RadioButton>().First();
        rb.IsChecked = true;
    }

    void Render()
    {
        if (_f == null) return;
        TimeText.Text = FocusService.Fmt(_f.Remaining);
        RingCtl.Progress = _f.Running ? 1 - _f.Progress : 1; // ring drains as time passes
        RingCtl.Fill = _f.IsBreak ? BreakColor : FocusColor;
        StateText.Text = !_f.Running ? "Ready" : _f.Paused ? $"{_f.Label} · paused" : _f.Label;
        StartBtn.Content = !_f.Running ? "Start focus" : _f.Paused ? "Resume" : "Pause";
        ResetBtn.IsEnabled = _f.Running;
    }

    void Focus_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _f == null) return;
        Host.Settings.FocusMinutes = int.Parse((string)((RadioButton)sender).Tag);
        Host.Settings.Save();
        if (!_f.Running) _f.Stop(Host.Settings.FocusMinutes);
    }

    void Break_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        Host.Settings.BreakMinutes = int.Parse((string)((RadioButton)sender).Tag);
        Host.Settings.Save();
    }

    void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_f == null) return;
        if (!_f.Running) _f.Start(Host.Settings.FocusMinutes, false);
        else if (_f.Paused) _f.Resume();
        else _f.Pause();
    }

    void Break_Click(object sender, RoutedEventArgs e) => _f?.Start(Host.Settings.BreakMinutes, true);
    void Reset_Click(object sender, RoutedEventArgs e) => _f?.Stop(Host.Settings.FocusMinutes);
}
