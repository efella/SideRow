using Avalonia.Controls;

namespace SideRow.Desktop;

public partial class MainWindow
{
    Task<ToolPair?> toolDiscovery = Task.FromResult<ToolPair?>(null);

    void SetupTools()
    {
        toolDiscovery = DependencyManager.Discover(prefs.ToolFolder);
        TrackEditorMenu.Click += async (_, _) => await OpenTools(false);
        BatchMenu.Click += async (_, _) => await OpenTools(true);
        MakeProxyMenu.Click += async (_, _) => await OpenProxyTranscoderAsync();
        MakeProxyButton.Click += async (_, _) => await OpenProxyTranscoderAsync();
        DependenciesMenu.Click += async (_, _) => await Settings("tools");
    }

    /// <summary>FFmpeg, or a window to add it when it is missing. Null when the person closed that window.</summary>
    async Task<ToolPair?> ToolsOrSetup(string title)
    {
        var tools = await toolDiscovery;
        if (tools == null || !File.Exists(tools.Ffmpeg) || !File.Exists(tools.Ffprobe))
            tools = await (toolDiscovery = DependencyManager.Discover(prefs.ToolFolder));
        if (tools != null || closed) return tools;
        var panel = new DependencyPanel();
        var setup = new Window
        {
            Title = title,
            Width = 580,
            Height = 350,
            MinWidth = 480,
            Content = new ScrollViewer { Content = panel, Margin = new(22) },
            FlowDirection = Localization.Loc.Instance.FlowDirection,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        panel.Configure(setup, toolDiscovery, prefs.ToolFolder);
        panel.Ready += pair => setup.Close(pair);
        tools = await setup.ShowDialog<ToolPair?>(this);
        if (tools == null || closed) return null;
        SaveSettings(prefs with { ToolFolder = panel.Folder });
        toolDiscovery = Task.FromResult<ToolPair?>(tools);
        return tools;
    }

    async Task OpenProxyTranscoderAsync()
    {
        try
        {
            if (!loaded || string.IsNullOrEmpty(movie) || !File.Exists(movie))
            {
                Notice(Localization.Loc.Instance["proxy.loadLocalFirst"]);
                return;
            }
            var tools = await ToolsOrSetup(Localization.Loc.Instance["proxy.dialogTitle"]);
            if (tools == null || closed) return;

            var dialog = new ProxyTranscodeDialog(tools.Ffmpeg, movie, Math.Max(0, Duration));
            if (await dialog.ShowDialog<ProxyTranscodeDialogResult?>(this) is { LoadAndShare: true } result && !closed)
            {
                var preservedSubs = sidecars.Where(File.Exists).ToArray();
                LoadVideo(result.OutputPath, preservedSubs);
                if (epoch != "" && transfer.State is "idle" or "sent")
                {
                    ShowInspector(0);
                    OpenTransferSection();
                    OfferMovie();
                }
                else
                {
                    Notice(Localization.Loc.Instance.Format("proxy.loadedNotice", ("name", Path.GetFileName(result.OutputPath))));
                }
            }
            RestoreFocus();
        }
        catch (Exception ex) { if (!closed) Notice(ErrorText.Describe(ex)); }
    }

    async Task OpenTools(bool batch)
    {
        try
        {
            if (!File.Exists(ToolPlatform.Core)) throw new IOException($"Missing bin/{Path.GetFileName(ToolPlatform.Core)}. Reinstall SideRow.");
            if (OperatingSystem.IsMacOS()) ToolPlatform.RequireArm64(ToolPlatform.Core);
            var tools = await ToolsOrSetup(T(batch ? "tools.batchEmbedTitle" : "tools.trackEditorTitle"));
            if (tools == null || closed) return;
            var coordinator = new MuxCoordinator(tools);
            Window editor = batch ? new BatchEmbed(coordinator) :
                new TrackEditor(coordinator, loaded && File.Exists(movie) ? movie : null, sidecars.ToArray());
            if(editor is TrackEditor track) track.EnableReplacement(ReplaceVideo);
            await editor.ShowDialog(this);
        }
        catch (Exception ex) { if (!closed) Notice(ErrorText.Describe(ex)); }
    }
}
