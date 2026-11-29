using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Island.Services;

namespace Island.Views;

public partial class ClipboardView : UserControl
{
    ClipboardService? _svc;
    Action? _requestKeyboard;
    Action? _paste;
    ICollectionView? _view;
    string _filter = "all";
    string _query = "";

    public ClipboardView()
    {
        InitializeComponent();
    }

    /// <param name="requestKeyboard">lets the island take keyboard focus for the search box</param>
    /// <param name="paste">closes the island and pastes into the app you were in</param>
    public void Bind(ClipboardService svc, Action requestKeyboard, Action paste)
    {
        _svc = svc;
        _requestKeyboard = requestKeyboard;
        _paste = paste;
        _view = CollectionViewSource.GetDefaultView(svc.Items);
        _view.Filter = o => Match((ClipItem)o);
        List.ItemsSource = _view;
        svc.Items.CollectionChanged += (_, _) => UpdateEmpty();
        UpdateEmpty();
    }

    /// <summary>Called when the tab becomes visible: refresh "2m ago" labels, jump to newest.</summary>
    public void OnShown()
    {
        if (_svc == null) return;
        foreach (var i in _svc.Items.Take(30)) i.Touch();
        ScrollViewer()?.ScrollToHorizontalOffset(0);
    }

    public void ResetSearch()
    {
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
    }

    bool Match(ClipItem i)
    {
        bool kindOk = _filter switch
        {
            "pinned" => i.Pinned,
            "text" => i.Kind == ClipKind.Text,
            "link" => i.Kind == ClipKind.Link,
            "image" => i.Kind == ClipKind.Image,
            "files" => i.Kind == ClipKind.Files,
            _ => true,
        };
        if (!kindOk) return false;
        if (_query.Length == 0) return true;
        return (i.Text?.Contains(_query, StringComparison.OrdinalIgnoreCase) ?? false)
               || (i.Files?.Any(f => f.Contains(_query, StringComparison.OrdinalIgnoreCase)) ?? false)
               || i.Source.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    void Refilter()
    {
        _view?.Refresh();
        UpdateEmpty();
    }

    void UpdateEmpty()
    {
        if (_view == null || _svc == null) return;
        bool empty = _view.IsEmpty;
        Empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = _svc.Items.Count == 0 ? "Copy something and it shows up here" : "Nothing matches";
        ClearBtn.IsEnabled = _svc.Items.Any(i => !i.Pinned);
    }

    ScrollViewer? ScrollViewer() => List.Template?.FindName("SV", List) as ScrollViewer;

    // ---------------- events ----------------

    void Filter_Checked(object sender, RoutedEventArgs e)
    {
        _filter = (string)((RadioButton)sender).Tag;
        Refilter();
    }

    void SearchBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _requestKeyboard?.Invoke();
        Dispatcher.InvokeAsync(() => { SearchBox.Focus(); Keyboard.Focus(SearchBox); }, DispatcherPriority.Input);
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _query = SearchBox.Text.Trim();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Refilter();
    }

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _view == null) return;
        var first = _view.Cast<ClipItem>().FirstOrDefault();
        if (first != null) Pick(first, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        e.Handled = true;
    }

    void Card_Click(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ClipItem item)
            Pick(item, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    void Pick(ClipItem item, bool copyOnly)
    {
        if (_svc == null || !_svc.Restore(item)) return;
        if (copyOnly) ShowFlash();
        else _paste?.Invoke();
    }

    void ShowFlash()
    {
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
        Flash.BeginAnimation(OpacityProperty, a);
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (_svc == null || ((FrameworkElement)sender).DataContext is not ClipItem item) return;
        _svc.TogglePin(item);
        if (_filter == "pinned") Refilter();
        UpdateEmpty();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_svc != null && ((FrameworkElement)sender).DataContext is ClipItem item) _svc.Delete(item);
    }

    void Clear_Click(object sender, RoutedEventArgs e) => _svc?.ClearUnpinned();

    void List_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = ScrollViewer();
        if (sv == null) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
}
