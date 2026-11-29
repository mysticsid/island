using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Island.Services;

namespace Island.Views;

public partial class ShelfView : UserControl
{
    ShelfService? _svc;
    Point _start;
    ShelfItem? _pressed;
    bool _pressedAll;

    /// <summary>True while a file is being dragged out of the shelf, so the island ignores it as a drop.</summary>
    public static bool IsDraggingOut { get; private set; }

    static readonly Brush ZoneIdle = Frozen(new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)));
    static readonly Brush ZoneHot = Frozen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    static readonly Brush ZoneHotFill = Frozen(new SolidColorBrush(Color.FromArgb(0x1F, 0x0A, 0x84, 0xFF)));
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public ShelfView()
    {
        InitializeComponent();
    }

    PhoneServer? _phone;
    string _qrFor = "";

    public void Bind(ShelfService svc, PhoneServer phone)
    {
        _svc = svc;
        _phone = phone;
        List.ItemsSource = svc.Items;
        svc.Items.CollectionChanged += (_, _) => UpdateState();
        phone.Changed += () => Dispatcher.InvokeAsync(UpdatePhone);
        UpdateState();
        UpdatePhone();
    }

    // ---------------- send to phone ----------------

    void Phone_Click(object sender, RoutedEventArgs e)
    {
        if (_phone == null) return;
        PhonePanel.Visibility = Visibility.Visible;
        _phone.Start();
        UpdatePhone();
    }

    void PhoneBack_Click(object sender, RoutedEventArgs e) => PhonePanel.Visibility = Visibility.Collapsed;

    void PhoneStop_Click(object sender, RoutedEventArgs e)
    {
        _phone?.Stop();
        PhonePanel.Visibility = Visibility.Collapsed;
    }

    void UpdatePhone()
    {
        if (_phone == null) return;
        PhoneBtnText.Text = _phone.Running ? "Sharing" : "Phone";
        PhoneBtn.Foreground = _phone.Running ? ZoneHot : Brushes.White;
        if (!_phone.Running)
        {
            QrImage.Source = null;
            _qrFor = "";
            PhoneUrl.Text = "";
            StopBtn.Visibility = Visibility.Collapsed;
            PhoneTitle.Text = _phone.Error.Length > 0 ? _phone.Error : "Sharing stopped";
            if (_phone.Error.Length == 0 && PhonePanel.Visibility == Visibility.Visible) PhonePanel.Visibility = Visibility.Collapsed;
            return;
        }
        StopBtn.Visibility = Visibility.Visible;
        PhoneTitle.Text = "Scan with your phone's camera";
        PhoneUrl.Text = _phone.Url;
        if (_qrFor != _phone.Url)
        {
            _qrFor = _phone.Url;
            try { QrImage.Source = QrCode.ToImage(QrCode.Encode(_phone.Url)); }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>Called when the tab closes or opens; the panel isn't sticky.</summary>
    public void OnHidden() => PhonePanel.Visibility = Visibility.Collapsed;

    void UpdateState()
    {
        int n = _svc?.Items.Count ?? 0;
        Empty.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
        DropZone.Visibility = n == 0 ? Visibility.Visible : Visibility.Hidden;
        CountText.Text = n == 0 ? "Shelf" : n == 1 ? "1 item" : $"{n} items";
        DragAll.IsEnabled = n > 0;
        DragAll.Opacity = n > 0 ? 1 : 0.35;
        ClearBtn.IsEnabled = n > 0;
    }

    /// <summary>Blue outline while files are dragged over the island.</summary>
    public void SetDragHighlight(bool on)
    {
        DropZone.Stroke = on ? ZoneHot : ZoneIdle;
        DropZone.Fill = on ? ZoneHotFill : Brushes.Transparent;
        if (on) { DropZone.Visibility = Visibility.Visible; PhonePanel.Visibility = Visibility.Collapsed; }
        else UpdateState();
        EmptyTitle.Text = on ? "Let go to add" : "Drop files on the island";
    }

    // ---------------- drag out ----------------

    void Item_Down(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ShelfItem item) return;
        if (e.ClickCount == 2) { Open(item.Path); _pressed = null; return; }
        _pressed = item;
        _pressedAll = false;
        _start = e.GetPosition(this);
    }

    void DragAll_Down(object sender, MouseButtonEventArgs e)
    {
        if (_svc == null || _svc.Items.Count == 0) return;
        _pressedAll = true;
        _pressed = null;
        _start = e.GetPosition(this);
        e.Handled = true;
    }

    void Item_Move(object sender, MouseEventArgs e) => TryStartDrag(e);
    void DragAll_Move(object sender, MouseEventArgs e) => TryStartDrag(e);

    void Item_Up(object sender, MouseButtonEventArgs e)
    {
        _pressed = null;
        _pressedAll = false;
    }

    void TryStartDrag(MouseEventArgs e)
    {
        if (_svc == null || e.LeftButton != MouseButtonState.Pressed || (_pressed == null && !_pressedAll)) return;
        var d = e.GetPosition(this) - _start;
        if (Math.Abs(d.X) < 5 && Math.Abs(d.Y) < 5) return;

        string[] paths = _pressedAll ? _svc.Items.Select(i => i.Path).ToArray() : new[] { _pressed!.Path };
        _pressed = null;
        _pressedAll = false;

        IsDraggingOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths);
            DragDrop.DoDragDrop(this, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        catch (Exception ex) { App.Log(ex); }
        finally { IsDraggingOut = false; }
        _svc.Prune(); // a "move" drop takes the file away
    }

    // ---------------- buttons ----------------

    static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { App.Log(ex); }
    }

    void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ShelfItem item) return;
        try { Process.Start("explorer.exe", $"/select,\"{item.Path}\""); }
        catch (Exception ex) { App.Log(ex); }
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_svc != null && ((FrameworkElement)sender).DataContext is ShelfItem item) _svc.Remove(item);
    }

    void Clear_Click(object sender, RoutedEventArgs e) => _svc?.Clear();

    void List_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (List.Template?.FindName("SV", List) is not ScrollViewer sv) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
}
