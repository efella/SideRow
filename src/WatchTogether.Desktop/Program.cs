using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Platform;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using LibVLCSharp.Shared;

namespace WatchTogether.Desktop;

public class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsMacOS())
        {
            var native = Path.Combine(AppContext.BaseDirectory, "vlc");
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", Path.Combine(native, "plugins"));
            Core.Initialize(Path.Combine(native, "lib"));
        }
        else Core.Initialize();
        return AppBuilder.Configure<App>().UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        // Code-created confirmation and setup dialogs use the same icon.
        using var icon = AssetLoader.Open(new Uri("avares://WatchTogether.Desktop/Assets/WatchTogether.ico"));
        Styles.Add(new Style(s => s.OfType<Window>())
        {
            Setters = { new Setter(Window.IconProperty, new WindowIcon(icon)) }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
