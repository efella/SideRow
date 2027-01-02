using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Platform;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using LibVLCSharp.Shared;

namespace SideRow.Desktop;

public class App : Application
{
    private static Mutex? _instanceMutex;
    private static DeepLinkRequest? _pendingDeepLink;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "setenv", SetLastError = true)]
    private static extern int SetNativeEnvironment(string name, string value, int overwrite);

    internal static void AcquireInstanceMutex()
    {
        if (!OperatingSystem.IsWindows() || _instanceMutex != null) return;
        _instanceMutex = new Mutex(initiallyOwned: false, name: "SideRowDesktopMutex");
    }

    internal static void ReleaseInstanceMutex()
    {
        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }

    internal static string FormatLinuxLibVlcError(Exception ex)
    {
        var summary = Localization.Loc.Instance["errors.linuxLibVlcMissing"];
        return $"{summary}\n" +
               "  Debian/Ubuntu: sudo apt install vlc\n" +
               "  Fedora:        sudo dnf install vlc\n" +
               "  Arch Linux:    sudo pacman -S vlc\n" +
               $"Details: {ex.Message}";
    }

    /// VLC installs libvlc.so.5. The plain name .NET looks for exists only with VLC's development files.
    private static nint FindLinuxVlc(string name, System.Reflection.Assembly assembly,
        System.Runtime.InteropServices.DllImportSearchPath? path) =>
        name == "libvlc" && System.Runtime.InteropServices.NativeLibrary.TryLoad("libvlc.so.5", out var library)
            ? library : 0;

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
        else
        {
            try
            {
                System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Core).Assembly, FindLinuxVlc);
                Core.Initialize();
            }
            catch (Exception ex) when (ex is VLCException or DllNotFoundException or TypeInitializationException)
            {
                Console.Error.WriteLine(FormatLinuxLibVlcError(ex));
                return 1;
            }
        }
        _pendingDeepLink = DeepLink.FromCommandLine(args);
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
        if (OperatingSystem.IsMacOS()) Name = "SideRow";
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        // SideRow's amber on every system, instead of the color that Windows or macOS is set to.
        Styles.Add(new FluentTheme
        {
            Palettes = { [Avalonia.Styling.ThemeVariant.Dark] = new ColorPaletteResources { Accent = Avalonia.Media.Color.Parse("#E59A38") } }
        });
        foreach (var (key, color) in new[]
        {
            ("ComboBoxBorderBrush", "#3C3D44"), ("ComboBoxBorderBrushPointerOver", "#5A5C65"), ("ComboBoxBackground", "#1A1A1D"), ("ComboBoxBackgroundPointerOver", "#202024"),
            ("TextControlBorderBrush", "#3C3D44"), ("TextControlBorderBrushPointerOver", "#5A5C65"), ("TextControlBackground", "#1A1A1D"), ("TextControlBackgroundPointerOver", "#1D1D21"),
            ("ButtonBackgroundDisabled", "#232326"), ("ButtonForegroundDisabled", "#6B6E77"), ("ButtonBorderBrushDisabled", "#303136"),
            ("RepeatButtonBackgroundDisabled", "#1A1A1D"), ("RepeatButtonForegroundDisabled", "#55585F"), ("RepeatButtonBorderBrushDisabled", "#3C3D44"),
            ("CheckBoxCheckBackgroundStrokeUnchecked", "#6B6E77"), ("CheckBoxCheckBackgroundStrokeUncheckedPointerOver", "#9296A0"),
            ("ToggleSwitchStrokeOff", "#6B6E77"), ("ToggleSwitchKnobFillOff", "#A4A8B1"), ("ToggleSwitchKnobFillOn", "#1B1B1D"), ("ToggleSwitchKnobFillOnPointerOver", "#1B1B1D"), ("ToggleSwitchKnobFillOnPressed", "#1B1B1D"),
            ("SliderThumbBackground", "#F1F1F1"), ("SliderThumbBackgroundPointerOver", "#FFFFFF"), ("SliderThumbBackgroundPressed", "#FFFFFF")
        })
            Resources[key] = Avalonia.Media.Brush.Parse(color);
        // Code-created confirmation and setup dialogs use the same icon.
        using var icon = AssetLoader.Open(new Uri("avares://SideRow.Desktop/Assets/SideRow.ico"));
        // These boxes stay left to right for codes and addresses, but their hint is a translated sentence.
        Styles.Add(new Style(s => s.OfType<TextBox>().Class("translatedhint").Template().Name("PART_Watermark"))
        {
            Setters = { new Setter(Visual.FlowDirectionProperty, new Avalonia.Data.Binding(nameof(Localization.Loc.FlowDirection)) { Source = Localization.Loc.Instance }) }
        });
        // The player bar runs left to right in every language, but its tooltips are translated sentences.
        Styles.Add(new Style(s => s.OfType<ToolTip>())
        {
            Setters = { new Setter(Visual.FlowDirectionProperty, new Avalonia.Data.Binding(nameof(Localization.Loc.FlowDirection)) { Source = Localization.Loc.Instance }) }
        });
        Styles.Add(new Style(s => s.OfType<Window>())
        {
            Setters = { new Setter(Window.IconProperty, new WindowIcon(icon)) }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            if (_pendingDeepLink is { } startupLink)
            {
                _pendingDeepLink = null;
                window.QueueDeepLink(startupLink);
            }
        }
        if (this.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e is ProtocolActivatedEventArgs proto &&
                    DeepLink.TryParse(proto.Uri.AbsoluteUri, out var req) && req != null &&
                    ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow win })
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => win.HandleDeepLink(req));
                }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
