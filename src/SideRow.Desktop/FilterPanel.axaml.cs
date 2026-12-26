using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using System.Globalization;

namespace SideRow.Desktop;

public partial class FilterPanel : UserControl
{
    private readonly List<(TextBlock Title, Slider Slider, string Key)> pictureTitles = [];

    public FilterPanel() => InitializeComponent();

    internal Slider AddBand(float frequency)
    {
        var slider = new LevelSlider
        {
            Minimum = -20,
            Maximum = 20,
            SmallChange = .5,
            LargeChange = 2,
            Orientation = Orientation.Vertical,
            Height = 112,
            Width = 24,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(slider, $"{frequency:G} Hz");
        var frequencyLabel = new TextBlock
        {
            Text = frequency >= 1000 ? $"{frequency / 1000:0.#}k" : $"{frequency:0}",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        frequencyLabel.Classes.Add("numeric");
        var value = NumberLabel(slider, "+0.#;-0.#;0");
        value.HorizontalAlignment = HorizontalAlignment.Center;
        var column = new StackPanel { Spacing = 4 };
        column.Children.Add(value);
        column.Children.Add(slider);
        column.Children.Add(frequencyLabel);
        EqBands.Children.Add(column);
        return slider;
    }

    internal Slider AddPictureSlider(string key, double minimum, double maximum)
    {
        var slider = new LevelSlider
        {
            Minimum = minimum,
            Maximum = maximum,
            Value = 1,
            Origin = 1,
            SmallChange = .05,
            LargeChange = .2,
            Height = 20,
            FlowDirection = Avalonia.Media.FlowDirection.LeftToRight
        };
        var title = new TextBlock { FontSize = 12, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var value = NumberLabel(slider, "0.00");
        value.FontSize = 12;
        var row = new Grid { ColumnDefinitions = new("*,Auto"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(value, 1);
        Grid.SetRow(slider, 1);
        Grid.SetColumnSpan(slider, 2);
        row.Children.Add(title);
        row.Children.Add(value);
        row.Children.Add(slider);
        PictureRows.Children.Add(row);
        pictureTitles.Add((title, slider, key));
        Localize();
        return slider;
    }

    internal void Localize()
    {
        foreach (var (title, slider, key) in pictureTitles)
        {
            title.Text = T(key);
            AutomationProperties.SetName(slider, title.Text);
        }
    }

    private static TextBlock NumberLabel(Slider slider, string format)
    {
        var value = new TextBlock
        {
            Text = slider.Value.ToString(format, CultureInfo.InvariantCulture),
            VerticalAlignment = VerticalAlignment.Center
        };
        value.Classes.Add("numeric");
        slider.ValueChanged += (_, _) => value.Text = slider.Value.ToString(format, CultureInfo.InvariantCulture);
        return value;
    }
}
