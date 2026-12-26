using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace SideRow.Desktop;

/// <summary>One setting in Preferences: the name and an explanation on one side, the control on the other. Wide controls go below.</summary>
public sealed class SettingRow : Grid
{
    public static readonly StyledProperty<string?> LabelProperty = AvaloniaProperty.Register<SettingRow, string?>(nameof(Label));
    public static readonly StyledProperty<string?> HintProperty = AvaloniaProperty.Register<SettingRow, string?>(nameof(Hint));
    public static readonly StyledProperty<bool> StackedProperty = AvaloniaProperty.Register<SettingRow, bool>(nameof(Stacked));

    private readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush.Parse("#9DA3AC"), IsVisible = false };
    private bool pressed;

    public string? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string? Hint { get => GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public bool Stacked { get => GetValue(StackedProperty); set => SetValue(StackedProperty, value); }

    public SettingRow()
    {
        ColumnDefinitions = new("*,Auto");
        RowDefinitions = new("Auto,Auto");
        ColumnSpacing = 18;
        MinHeight = 32;
        Background = Brushes.Transparent;
        Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { label, hint } });
    }

    private Control? Setting => Children.Count > 1 ? Children[1] : null;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty)
        {
            label.Text = Label;
            Describe(Setting);
        }
        else if (change.Property == HintProperty)
        {
            hint.Text = Hint;
            hint.IsVisible = !string.IsNullOrEmpty(Hint);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Setting is not { } setting) return;
        if (Stacked)
        {
            SetColumnSpan(Children[0], 2);
            SetColumnSpan(setting, 2);
            SetRow(setting, 1);
            setting.Margin = new Thickness(0, 7, 0, 0);
        }
        else
        {
            SetColumn(setting, 1);
            setting.VerticalAlignment = VerticalAlignment.Center;
            if (setting is TextBox or ComboBox or NumericUpDown && double.IsNaN(setting.Width)) setting.Width = 230;
        }
        Describe(setting);
    }

    /// <summary>Screen readers read the label with the control.</summary>
    private void Describe(Control? setting)
    {
        if (setting != null && Label != null) AutomationProperties.SetName(setting, Label);
    }

    // A click on the text works the switch, like the text of a check box does.
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        pressed = Setting is ToggleSwitch { IsEffectivelyEnabled: true } toggle && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            (e.Source as Visual)?.FindAncestorOfType<ToggleSwitch>(true) != toggle;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pressed && Setting is ToggleSwitch toggle && new Rect(Bounds.Size).Contains(e.GetPosition(this))) toggle.IsChecked = toggle.IsChecked != true;
        pressed = false;
    }
}
