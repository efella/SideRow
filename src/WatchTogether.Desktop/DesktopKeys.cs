using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace WatchTogether.Desktop;

internal static class DesktopKeys
{
    internal static readonly KeyModifiers Primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    // Leave Command-M and Command-H to the system.
    internal static readonly KeyModifiers Interface = OperatingSystem.IsMacOS() ? Primary | KeyModifiers.Shift : Primary;
    internal const KeyModifiers MacFullscreen = KeyModifiers.Control | KeyModifiers.Meta;

    internal static string Label(string text) => OperatingSystem.IsMacOS()
        ? text.Replace("Ctrl+Shift+", "⇧⌘").Replace("Ctrl+", "⌘").Replace("Alt+", "⌥").Replace("Shift+", "⇧")
        : text;

    internal static void ConfigureDialog(Window dialog)
    {
        if (!OperatingSystem.IsMacOS()) return;
        dialog.SystemDecorations = SystemDecorations.Full;
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.W || e.KeyModifiers != Primary) return;
            e.Handled = true;
            dialog.Close();
        }, RoutingStrategies.Tunnel);
    }
}
