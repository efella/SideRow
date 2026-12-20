using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using System.Globalization;

namespace WatchTogether.Desktop;

public partial class FilterPanel : UserControl
{
    public FilterPanel() => InitializeComponent();

    internal Slider AddBand(float frequency)
    {
        var slider = new Slider
        {
            Minimum = -20,
            Maximum = 20,
            SmallChange = .5,
            LargeChange = 2,
            Orientation = Orientation.Vertical,
            Height = 80,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(slider, $"{frequency:G} Hz gain");
        var frequencyLabel = new TextBlock
        {
            Text = frequency >= 1000 ? $"{frequency / 1000:0.#}k" : $"{frequency:0}",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        frequencyLabel.Classes.Add("numeric");
        var value = NumberLabel(slider, "+0.#;-0.#;0");
        var column = new StackPanel { Spacing = 3 };
        column.Children.Add(value);
        column.Children.Add(slider);
        column.Children.Add(frequencyLabel);
        EqBands.Children.Add(column);
        return slider;
    }

    internal Slider AddPictureSlider(string label, double minimum, double maximum)
    {
        var slider = new Slider
        {
            Minimum = minimum,
            Maximum = maximum,
            Value = 1,
            SmallChange = .05,
            LargeChange = .2
        };
        AutomationProperties.SetName(slider, label);
        var title = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var value = NumberLabel(slider, "0.00");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("76,*,34"), ColumnSpacing = 5 };
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(value, 2);
        row.Children.Add(title);
        row.Children.Add(slider);
        row.Children.Add(value);
        PictureRows.Children.Add(row);
        return slider;
    }

    private static TextBlock NumberLabel(Slider slider, string format)
    {
        var value = new TextBlock
        {
            Text = slider.Value.ToString(format, CultureInfo.InvariantCulture),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        value.Classes.Add("numeric");
        slider.ValueChanged += (_, _) => value.Text = slider.Value.ToString(format, CultureInfo.InvariantCulture);
        return value;
    }
}
