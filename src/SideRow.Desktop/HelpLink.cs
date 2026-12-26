using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

/// <summary>A small "?" that opens a topic from docs/docs-anchors.json in the browser.</summary>
public sealed class HelpLink : Button
{
    public static readonly StyledProperty<string> TopicProperty = AvaloniaProperty.Register<HelpLink, string>(nameof(Topic), "");

    public string Topic
    {
        get => GetValue(TopicProperty);
        set => SetValue(TopicProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    public HelpLink()
    {
        Content = "?";
        Width = Height = 18;
        MinWidth = MinHeight = 0;
        Padding = default;
        CornerRadius = new CornerRadius(9);
        BorderThickness = new Thickness(1);
        BorderBrush = Brush.Parse("#44474E");
        Background = Brushes.Transparent;
        Foreground = Brush.Parse("#A0A5AE");
        FontSize = 11;
        FontWeight = FontWeight.Normal;
        HorizontalContentAlignment = HorizontalAlignment.Center;
        VerticalContentAlignment = VerticalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.LanguageChanged += Describe;
        Describe(null, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= Describe;
        base.OnDetachedFromVisualTree(e);
    }

    private void Describe(object? sender, EventArgs e)
    {
        var topic = DocsLinks.Current.Topics[Topic];
        AutomationProperties.SetName(this, T(topic.LabelKey));
        ToolTip.SetTip(this, new TextBlock { Text = $"{T(topic.LabelKey)}\n{T(topic.TipKey)}", TextWrapping = TextWrapping.Wrap, MaxWidth = 300 });
    }

    protected override async void OnClick()
    {
        base.OnClick();
        var url = DocsLinks.Url(Topic, Loc.Instance.CurrentLanguage);
        var opened = false;
        try { opened = TopLevel.GetTopLevel(this) is { } window && await window.Launcher.LaunchUriAsync(url); }
        catch (Exception) { }
        if (opened || TopLevel.GetTopLevel(this) == null) return;
        new Flyout
        {
            Content = new SelectableTextBlock { Text = T("help.openFailed", ("url", url)), TextWrapping = TextWrapping.Wrap, MaxWidth = 300 }
        }.ShowAt(this);
    }
}
