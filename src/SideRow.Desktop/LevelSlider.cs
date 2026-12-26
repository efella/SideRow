using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace SideRow.Desktop;

/// <summary>A slim slider whose fill starts at a neutral value instead of at the end. Double-click resets it.</summary>
public sealed class LevelSlider : Slider
{
    public static readonly StyledProperty<double> OriginProperty = AvaloniaProperty.Register<LevelSlider, double>(nameof(Origin));
    public static readonly StyledProperty<double> InitialProperty = AvaloniaProperty.Register<LevelSlider, double>(nameof(Initial), double.NaN);

    /// <summary>The width of the round handle. The line leaves half of it free at both ends.</summary>
    internal const double Handle = 14;

    private static readonly IBrush Line = Brush.Parse("#3C3E45");
    private static readonly IBrush Mark = Brush.Parse("#6A6E77");
    private static readonly IBrush Fill = Brush.Parse("#E59A38");

    static LevelSlider() => AffectsRender<LevelSlider>(OriginProperty, ValueProperty, MinimumProperty, MaximumProperty, OrientationProperty);

    public double Origin
    {
        get => GetValue(OriginProperty);
        set => SetValue(OriginProperty, value);
    }

    /// <summary>The value to go back to, if it is not the origin.</summary>
    public double Initial
    {
        get => GetValue(InitialProperty);
        set => SetValue(InitialProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(LevelSlider);

    public LevelSlider() => DoubleTapped += (_, e) => { Value = double.IsNaN(Initial) ? Origin : Initial; e.Handled = true; };

    /// <summary>Where the middle of the handle is for a value, counted from the lowest value.</summary>
    internal static double Along(double value, double minimum, double maximum, double length) =>
        maximum <= minimum ? Handle / 2 : Handle / 2 + (Math.Clamp(value, minimum, maximum) - minimum) / (maximum - minimum) * Math.Max(0, length - Handle);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var vertical = Orientation == Orientation.Vertical;
        var length = vertical ? Bounds.Height : Bounds.Width;
        var middle = (vertical ? Bounds.Width : Bounds.Height) / 2;

        void Bar(IBrush brush, double from, double to, double thickness)
        {
            if (from > to) (from, to) = (to, from);
            var rect = vertical
                ? new Rect(middle - thickness / 2, length - to, thickness, to - from)
                : new Rect(from, middle - thickness / 2, to - from, thickness);
            context.DrawRectangle(brush, null, rect, 1.5, 1.5);
        }

        var origin = Along(Origin, Minimum, Maximum, length);
        Bar(Line, Handle / 2, length - Handle / 2, 3);
        Bar(Mark, origin - .75, origin + .75, 9);
        Bar(IsEffectivelyEnabled ? Fill : Mark, origin, Along(Value, Minimum, Maximum, length), 3);
    }
}
