using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Island.Controls;

/// <summary>Thin rounded slider (0..1) that thickens on hover. Used for song progress, volume and brightness.</summary>
public sealed class PillSlider : Grid
{
    readonly Border _track, _fill;
    double _value;

    public event Action<double>? ValueChanging;
    public event Action<double>? ValueCommitted;
    public bool IsDragging { get; private set; }

    public PillSlider()
    {
        Background = Brushes.Transparent; // makes the whole row grabbable
        Height = 20;
        Cursor = Cursors.Hand;
        _track = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _fill = new Border
        {
            Background = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0,
        };
        SetThickness(5);
        Children.Add(_track);
        Children.Add(_fill);
        SizeChanged += (_, _) => Render();
        MouseEnter += (_, _) => SetThickness(8);
        MouseLeave += (_, _) => { if (!IsDragging) SetThickness(5); };
    }

    public Brush Accent
    {
        get => _fill.Background;
        set => _fill.Background = value;
    }

    /// <summary>Ignored while the user is dragging, so live updates don't fight the finger.</summary>
    public double Value
    {
        get => _value;
        set
        {
            if (IsDragging) return;
            _value = Math.Clamp(value, 0, 1);
            Render();
        }
    }

    void SetThickness(double h)
    {
        _track.Height = h;
        _fill.Height = h;
        _track.CornerRadius = new CornerRadius(h / 2);
        _fill.CornerRadius = new CornerRadius(h / 2);
    }

    void Render() => _fill.Width = Math.Max(0, ActualWidth * _value);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        CaptureMouse();
        IsDragging = true;
        Track(e);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsDragging) Track(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsDragging) return;
        IsDragging = false;
        ReleaseMouseCapture();
        ValueCommitted?.Invoke(_value);
        if (!IsMouseOver) SetThickness(5);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (IsDragging)
        {
            IsDragging = false;
            ValueCommitted?.Invoke(_value);
            SetThickness(5);
        }
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        _value = Math.Clamp(_value + e.Delta / 120.0 * 0.04, 0, 1);
        Render();
        ValueChanging?.Invoke(_value);
        ValueCommitted?.Invoke(_value);
        e.Handled = true;
    }

    void Track(MouseEventArgs e)
    {
        if (ActualWidth <= 0) return;
        _value = Math.Clamp(e.GetPosition(this).X / ActualWidth, 0, 1);
        Render();
        ValueChanging?.Invoke(_value);
    }
}
