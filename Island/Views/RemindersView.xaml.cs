using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Island.Services;

namespace Island.Views;

public partial class RemindersView : UserControl
{
    ReminderService? _svc;

    public RemindersView()
    {
        InitializeComponent();
        Host.MakeTypable(Input);
    }

    public void Bind(ReminderService svc)
    {
        _svc = svc;
        List.ItemsSource = svc.Items;
        svc.Items.CollectionChanged += (_, _) => UpdateEmpty();
        UpdateEmpty();
        UpdatePreview();
    }

    void UpdateEmpty()
    {
        bool empty = _svc == null || _svc.Items.Count == 0;
        Empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ListScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    (string text, DateTime when, Repeat repeat, int every, bool guessed, string? problem) Interpret()
    {
        var p = ReminderService.Parse(Input.Text, DateTime.Now);
        bool guessed = p.When == null;
        var when = p.When ?? DateTime.Now.AddHours(1);
        var text = p.Text.Length > 0 ? p.Text : "Reminder"; // "tomorrow 9am" alone still makes a reminder
        return (text, when, p.Repeat, p.EveryMinutes, guessed, p.Problem);
    }

    void UpdatePreview()
    {
        if (Input.Text.Trim().Length == 0)
        {
            Preview.Text = "Type naturally: “at 6pm”, “tomorrow 9am”, “on 31st”, “every 2 hours”, “kal subah 9 baje”";
            AddBtn.IsEnabled = false;
            return;
        }
        var (text, when, repeat, every, guessed, problem) = Interpret();
        if (problem != null)
        {
            Preview.Text = $"⚠ {problem}. Try “at 6pm”, “in 20 min” or “on 31st”.";
            AddBtn.IsEnabled = false;
            return;
        }
        string rep = repeat != Repeat.None ? $" · repeats {ReminderService.RepeatLabel(repeat, every)}" : "";
        Preview.Text = guessed
            ? $"→ “{text}” in 1 hour{rep}   (add a time like “at 6pm” or “in 20 min”)"
            : $"→ “{text}” · {ReminderService.FormatWhen(when)}{rep}";
        AddBtn.IsEnabled = true;
    }

    void Commit()
    {
        if (_svc == null || Input.Text.Trim().Length == 0) return;
        var (text, when, repeat, every, _, problem) = Interpret();
        if (problem != null) return;
        _svc.Add(text, when, repeat, every);
        Input.Text = "";
    }

    void Input_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
    }

    void Add_Click(object sender, RoutedEventArgs e) => Commit();

    void Done_Click(object sender, RoutedEventArgs e)
    {
        if (_svc != null && ((FrameworkElement)sender).DataContext is Reminder r) _svc.Done(r);
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_svc != null && ((FrameworkElement)sender).DataContext is Reminder r) _svc.Delete(r);
    }
}
