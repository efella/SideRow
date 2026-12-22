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
    private static Mutex? _instanceMutex;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "setenv", SetLastError = true)]
    private static extern int SetNativeEnvironment(string name, string value, int overwrite);

    internal static void AcquireInstanceMutex()
    {
        if (!OperatingSystem.IsWindows() || _instanceMutex != null) return;
        _instanceMutex = new Mutex(initiallyOwned: false, name: "WatchTogetherDesktopMutex");
    }

    internal static void ReleaseInstanceMutex()
    {
        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsMacOS())
        {
            var native = Path.Combine(AppContext.BaseDirectory, "vlc");
            // On Unix, managed environment updates are invisible to libvlc's getenv.
            var plugins = Path.Combine(native, "plugins");
            if (SetNativeEnvironment("VLC_PLUGIN_PATH", plugins, 1) != 0)
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", plugins);
            Core.Initialize(Path.Combine(native, "lib"));
        }
        else if (OperatingSystem.IsWindows())
            Core.Initialize(Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64"));
        else Core.Initialize();
        AcquireInstanceMutex();
        try
        {
            return AppBuilder.Configure<App>().UsePlatformDetect()
                .StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            ReleaseInstanceMutex();
        }
    }

    public override void Initialize()
    {
        if (OperatingSystem.IsMacOS()) Name = "Watch Together";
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
