using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace SideRow.Desktop;

public partial class CommandPalette : Window
{
    private sealed record Command(string Name, string Shortcut);

    private readonly Command[] commands = [];

    public CommandPalette()
    {
        InitializeComponent();
        FlowDirection = Localization.Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);
        Opened += (_, _) => SearchBox.Focus();
        SearchBox.TextChanged += (_, _) => RefreshCommands();
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
        CommandList.AddHandler(TappedEvent, (_, e) =>
        {
            if (e.Source is Visual visual &&
                visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is Command command)
                Close(command.Name);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        RefreshCommands();
    }

    public CommandPalette((string Name, string Key)[] commands) : this()
    {
        this.commands = commands.Select(command => new Command(command.Name, DesktopKeys.Label(command.Key))).ToArray();
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        var filter = SearchBox.Text?.Trim() ?? "";
        var matches = commands.Where(command =>
            command.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
            command.Shortcut.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        CommandList.ItemsSource = matches;
        CommandList.SelectedIndex = matches.Length > 0 ? 0 : -1;
        EmptyMessage.IsVisible = matches.Length == 0;
        if (matches.Length > 0)
            CommandList.ScrollIntoView(0);
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close(null);
                break;
            case Key.Enter:
                e.Handled = true;
                if (CommandList.SelectedItem is Command selected)
                    Close(selected.Name);
                break;
            case Key.Up:
            case Key.Down:
                e.Handled = true;
                if (CommandList.ItemCount == 0)
                    break;
                var offset = e.Key == Key.Up ? -1 : 1;
                var index = Math.Clamp(CommandList.SelectedIndex + offset, 0, CommandList.ItemCount - 1);
                CommandList.SelectedIndex = index;
                CommandList.ScrollIntoView(index);
                break;
        }
    }
}
