using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace SideRow.Desktop;

internal sealed record MemberView(string Name, string Tag, string Status, IBrush StatusColor, string Details, string Reply, IBrush ReplyColor);

/// <summary>One person in the participants list. It is updated in place, so a click or an open menu survives the ping changing.</summary>
internal sealed class MemberRow : DockPanel
{
    private readonly TextBlock initial = new() { FontSize = 13, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock name = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock tag = new() { FontSize = 11, Foreground = Brush.Parse("#C9A97A"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock reply = new() { FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Ellipse dot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
    private readonly TextBlock status = new() { FontSize = 12, Foreground = Brush.Parse("#C6CAD1"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock details = new() { FontSize = 12, Foreground = Brush.Parse("#949AA4"), TextWrapping = TextWrapping.Wrap };
    private readonly Button? kick, rename;

    public MemberRow(bool host, Action? remove, Action<Button>? edit)
    {
        var avatar = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = Brush.Parse(host ? "#4A3820" : "#34363D"), Child = initial
        };
        initial.Foreground = Brush.Parse(host ? "#F0C88A" : "#DDE0E5");
        SetDock(avatar, Dock.Left);
        Children.Add(avatar);
        if (remove != null)
        {
            kick = new Button { Focusable = false, FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            kick.Classes.Add("ghost");
            kick.Click += (_, _) => remove();
            SetDock(kick, Dock.Right);
            Children.Add(kick);
        }
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        // Long names must not push the button away.
        name.MaxWidth = 150;
        title.Children.Add(name);
        title.Children.Add(tag);
        if (edit != null)
        {
            rename = new Button
            {
                Padding = new Thickness(4), Cursor = new Cursor(StandardCursorType.Hand), Focusable = false,
                Content = new PathIcon { Width = 11, Height = 11, Foreground = Brush.Parse("#A0A5AE"), Data = Geometry.Parse("M3,17.2 V21 H6.8 L17.8,9.9 L14.1,6.2 Z M20.7,7 C21.1,6.6 21.1,6 20.7,5.6 L18.4,3.3 C18,2.9 17.4,2.9 17,3.3 L15.1,5.2 L18.8,8.9 Z") }
            };
            rename.Classes.Add("flat");
            rename.Click += (_, _) => edit(rename);
            title.Children.Add(rename);
        }
        title.Children.Add(reply);
        var state = new Grid { ColumnDefinitions = new("Auto,*") };
        Grid.SetColumn(status, 1);
        state.Children.Add(dot);
        state.Children.Add(status);
        Children.Add(new StackPanel { Spacing = 1, Children = { title, state, details } });
    }

    public void Show(MemberView view)
    {
        initial.Text = DisplayNames.Initial(view.Name);
        name.Text = view.Name;
        ToolTip.SetTip(name, view.Name);
        tag.Text = view.Tag;
        tag.IsVisible = view.Tag.Length > 0;
        reply.Text = view.Reply;
        reply.Foreground = view.ReplyColor;
        reply.IsVisible = view.Reply.Length > 0;
        dot.Fill = view.StatusColor;
        status.Text = view.Status;
        details.Text = view.Details;
        details.IsVisible = view.Details.Length > 0;
        if (kick != null)
        {
            kick.Content = T("room.kick");
            ToolTip.SetTip(kick, T("room.kickTip", ("name", view.Name)));
        }
        if (rename != null)
        {
            ToolTip.SetTip(rename, T("room.changeName"));
            AutomationProperties.SetName(rename, T("room.changeName"));
        }
    }
}
