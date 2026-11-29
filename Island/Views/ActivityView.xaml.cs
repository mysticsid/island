using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Services;

namespace Island.Views;

public partial class ActivityView : UserControl
{
    public sealed record AgentRow(string Name, string Detail, Brush Dot, string Tool);

    Hub? _hub;
    AgentMonitor? _agents;
    ObservableCollection<Notif>? _notifs;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    static readonly Brush Working = Frozen(Color.FromRgb(0x30, 0xD1, 0x58));
    static readonly Brush Waiting = Frozen(Color.FromRgb(0xFF, 0x9F, 0x0A));
    static readonly Brush Done = Frozen(Color.FromArgb(0x80, 255, 255, 255));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public ActivityView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => RefreshAgents();
        IsVisibleChanged += (_, _) => { if (IsVisible) { RefreshAgents(); _timer.Start(); } else _timer.Stop(); };
    }

    public void Bind(Hub hub)
    {
        _hub = hub;
        var (agents, notifs) = (hub.Agents, hub.NotifHistory);
        _agents = agents;
        _notifs = notifs;
        Notifs.ItemsSource = notifs;
        notifs.CollectionChanged += (_, _) => UpdateNotifEmpty();
        UpdateNotifEmpty();
    }

    void UpdateNotifEmpty()
    {
        bool empty = _notifs == null || _notifs.Count == 0;
        NotifEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    void RefreshAgents()
    {
        if (_agents == null) return;
        var rows = _agents.Visible(DateTime.Now).Select(s => new AgentRow(
            $"{s.Tool} · {s.Project}",
            s.State == AgentState.Done ? $"Done {s.Elapsed} ago" : $"{s.StateText} · {s.Elapsed}",
            s.State switch { AgentState.Working => Working, AgentState.Waiting => Waiting, _ => Done }, s.Tool)).ToList();
        Agents.ItemsSource = rows;
        AgentsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Clear_Click(object sender, RoutedEventArgs e) => _notifs?.Clear();

    // Clicking a row opens the app it's about, and closes the island so the app is in view.
    void Agent_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_hub == null || ((FrameworkElement)sender).DataContext is not AgentRow row) return;
        Host.CloseIsland?.Invoke();
        AppOpener.OpenAgent(row.Tool, _hub);
    }

    void Notif_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_hub == null || ((FrameworkElement)sender).DataContext is not Notif n) return;
        Host.CloseIsland?.Invoke();
        AppOpener.OpenNotification(n, _hub);
    }
}
