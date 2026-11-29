using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Island.Services;

namespace Island.Views;

public partial class CalendarView : UserControl
{
    public sealed record AgendaRow(string Title, string Time, Brush Color);

    CalendarService? _cal;
    ReminderService? _rem;
    DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    DateTime _selected = DateTime.Today;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Brush Red = Frozen(Color.FromRgb(0xFF, 0x45, 0x3A));
    static readonly Brush Blue = Frozen(Color.FromRgb(0x0A, 0x84, 0xFF));
    static readonly Brush Orange = Frozen(Color.FromRgb(0xFF, 0x9F, 0x0A));
    static readonly Brush Selected = Frozen(Color.FromArgb(0x33, 255, 255, 255));
    static readonly Brush Dim = Frozen(Color.FromArgb(0x4D, 255, 255, 255));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public CalendarView()
    {
        InitializeComponent();
        Host.MakeTypable(UrlInput);
        // Monday-first week, like most of the world.
        foreach (var d in new[] { "M", "T", "W", "T", "F", "S", "S" })
            WeekHeader.Children.Add(new TextBlock
            {
                Text = d, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Faint"),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
    }

    public void Bind(CalendarService cal, ReminderService rem)
    {
        _cal = cal;
        _rem = rem;
        cal.Changed += () => Dispatcher.InvokeAsync(Render);
        rem.Items.CollectionChanged += (_, _) => { if (IsVisible) Render(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) Render(); };
        Render();
    }

    public void OnShown()
    {
        _month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        _selected = DateTime.Today;
        Render();
    }

    void Render()
    {
        if (_cal == null || _rem == null) return;
        MonthTitle.Text = _month.ToString("MMMM yyyy", Inv);
        BuildGrid();
        BuildAgenda();
        UpdateStatus();
    }

    void BuildGrid()
    {
        Days.Children.Clear();
        int offset = ((int)_month.DayOfWeek + 6) % 7; // Monday = 0
        var start = _month.AddDays(-offset);
        var today = DateTime.Today;
        for (int i = 0; i < 42; i++)
        {
            var day = start.AddDays(i);
            bool inMonth = day.Month == _month.Month;
            bool isToday = day == today;
            bool isSel = day == _selected;
            bool hasThings = _cal!.HasEvents(day) || _rem!.On(day).Any();

            var cell = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = day };
            if (isToday || isSel)
                cell.Children.Add(new Ellipse
                {
                    Width = 19, Height = 19, Fill = isToday ? Red : Selected,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                });
            cell.Children.Add(new TextBlock
            {
                Text = day.Day.ToString(Inv), FontSize = 11,
                FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = inMonth || isToday ? Brushes.White : Dim,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
            if (hasThings && !isToday)
                cell.Children.Add(new Ellipse
                {
                    Width = 3.5, Height = 3.5, Fill = inMonth ? Orange : Dim,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 0),
                });
            cell.MouseLeftButtonUp += Day_Click;
            Days.Children.Add(cell);
        }
    }

    void BuildAgenda()
    {
        var day = _selected;
        AgendaTitle.Text = day == DateTime.Today ? "Today" : day == DateTime.Today.AddDays(1) ? "Tomorrow" : day.ToString("dddd d MMM", Inv);
        TodayBtn.Visibility = day == DateTime.Today && _month.Month == day.Month && _month.Year == day.Year
            ? Visibility.Collapsed : Visibility.Visible;

        var rows = new List<(bool allDay, DateTime at, AgendaRow row)>();
        foreach (var e in _cal!.On(day))
        {
            string time = e.AllDay ? "All day" : e.Start.Date < day ? "Ongoing" : e.Start.ToString("h:mm tt", Inv);
            rows.Add((e.AllDay, e.Start, new AgendaRow(e.Title, time, Blue)));
        }
        foreach (var r in _rem!.On(day))
            rows.Add((false, r.Due, new AgendaRow(r.Text, r.Due.ToString("h:mm tt", Inv), Orange)));

        var list = rows.OrderBy(x => !x.allDay).ThenBy(x => x.at).Select(x => x.row).ToList();
        Agenda.ItemsSource = list;
        AgendaEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateStatus()
    {
        bool connected = _cal!.Connected;
        ConnectBtn.Content = connected ? "Disconnect" : "Connect calendar";
        CalStatus.Text = !connected ? "Reminders show here too"
                       : _cal.LastError.Length > 0 ? _cal.LastError
                       : "Calendar connected";
        CalStatus.Foreground = connected && _cal.LastError.Length > 0 ? Orange : (Brush)FindResource("Faint");
    }

    void Day_Click(object sender, MouseButtonEventArgs e)
    {
        _selected = (DateTime)((FrameworkElement)sender).Tag;
        if (_selected.Month != _month.Month || _selected.Year != _month.Year)
            _month = new DateTime(_selected.Year, _selected.Month, 1);
        Render();
    }

    void Prev_Click(object sender, RoutedEventArgs e) { _month = _month.AddMonths(-1); Render(); }
    void Next_Click(object sender, RoutedEventArgs e) { _month = _month.AddMonths(1); Render(); }
    void Today_Click(object sender, RoutedEventArgs e) => OnShown();

    void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_cal == null) return;
        if (_cal.Connected)
        {
            Host.Settings.CalendarUrl = "";
            Host.Settings.Save();
            _cal.Disconnect();
            return;
        }
        StatusRow.Visibility = Visibility.Collapsed;
        ConnectRow.Visibility = Visibility.Visible;
    }

    void CancelConnect_Click(object sender, RoutedEventArgs e)
    {
        UrlInput.Text = "";
        ConnectRow.Visibility = Visibility.Collapsed;
        StatusRow.Visibility = Visibility.Visible;
    }

    async void UrlInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _cal == null) return;
        e.Handled = true;
        var url = UrlInput.Text.Trim();
        if (!(url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || url.StartsWith("webcal", StringComparison.OrdinalIgnoreCase)))
        {
            UrlInput.Text = "";
            UrlInput.Tag = "That doesn't look like a link. Paste the iCal (.ics) address";
            return;
        }
        Host.Settings.CalendarUrl = url;
        Host.Settings.Save();
        UrlInput.Text = "";
        ConnectRow.Visibility = Visibility.Collapsed;
        StatusRow.Visibility = Visibility.Visible;
        CalStatus.Text = "Connecting…";
        await _cal.RefreshAsync(force: true);
    }
}
