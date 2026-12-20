using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace WatchTogether.Desktop;

public sealed class ScrubReadout : TextBlock
{
    private const double StepDistance = 6;
    private IPointer? _drag;
    private double _anchor;

    public event Action<int>? Scrub;
    public event Action? ResetRequested;

    public ScrubReadout()
    {
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        TextAlignment = TextAlignment.Center;
        Background = Brushes.Transparent;
        Padding = new Thickness(0, 5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            ResetRequested?.Invoke();
            return;
        }

        _anchor = e.GetPosition(this).X;
        _drag = e.Pointer;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_drag != e.Pointer) return;
        ApplyMovement(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag != e.Pointer) return;
        ApplyMovement(e.GetPosition(this).X);
        _drag = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _drag = null;
        base.OnPointerCaptureLost(e);
    }

    private void ApplyMovement(double x)
    {
        var steps = (int)((x - _anchor) / StepDistance);
        if (steps == 0) return;
        _anchor += steps * StepDistance;
        Scrub?.Invoke(steps);
    }
}

