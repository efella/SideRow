using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace SideRow.Desktop;

public sealed class VolumeWedge : RangeBase
{
    private const int DragLimit=125;
    private static readonly IBrush Track = Brush.Parse("#262626");
    private static readonly Pen TrackBorder = new(Brush.Parse("#383838"), 1);
    private static readonly IBrush Normal = Brush.Parse("#A7A19A");
    private static readonly IBrush Boost = Brush.Parse("#E59A38");
    private static readonly Pen Marker = new(Brush.Parse("#C4BDB4"), 1);
    private IPointer? drag;

    static VolumeWedge() => AffectsRender<VolumeWedge>(ValueProperty);

    public VolumeWedge()
    {
        Maximum=200;
        Height=28;
        VerticalAlignment=Avalonia.Layout.VerticalAlignment.Center;
        Cursor=new Cursor(StandardCursorType.Hand);
        Bind(ToolTip.TipProperty,(Avalonia.Data.Binding)new Localization.TExtension("player.volumeWedgeTip").ProvideValue(null!));
    }

    public override void Render(DrawingContext context)
    {
        var w=Bounds.Width;
        var h=Bounds.Height;
        if (w<=0 || h<=0) return;
        context.DrawRectangle(Brushes.Transparent,null,new Rect(Bounds.Size));
        const double trackHeight = 4;
        var y = (h - trackHeight) / 2;
        var unity = w * 100 / DragLimit;
        var position = w * Math.Clamp(Value / DragLimit, 0, 1);
        context.DrawRectangle(Track, TrackBorder, new Rect(.5, y-.5, Math.Max(0, w - 1), trackHeight+1));
        if (position > 0)
            context.DrawRectangle(Normal, null, new Rect(0, y, Math.Min(position, unity), trackHeight));
        if (position > unity)
            context.DrawRectangle(Boost, null, new Rect(unity, y, position - unity, trackHeight));
        context.DrawLine(Marker, new Point(unity, y - 2), new Point(unity, y + trackHeight + 2));
        var handle = Math.Clamp(position, 1, Math.Max(1, w - 1));
        context.DrawRectangle(Value > 100 ? Boost : Normal, null, new Rect(handle - 1, y - 2, 2, trackHeight + 4));
    }
    internal void SetFromPointer(double x)
    {
        if (Bounds.Width>0) Value=Math.Round(Math.Clamp(x/Bounds.Width,0,1)*DragLimit);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        drag=e.Pointer;
        drag.Capture(this);
        SetFromPointer(e.GetPosition(this).X);
        e.Handled=true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (drag==e.Pointer) SetFromPointer(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (drag!=e.Pointer) return;
        SetFromPointer(e.GetPosition(this).X);
        drag=null;
        e.Pointer.Capture(null);
        e.Handled=true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        drag=null;
        base.OnPointerCaptureLost(e);
    }
}

