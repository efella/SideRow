using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SideRow.Desktop;

public partial class DependencyPanel : UserControl
{
    internal string? Folder { get; private set; }
    internal event Action<ToolPair>? Ready;
    CancellationTokenSource? work;
    int revision;

    public DependencyPanel()
    {
        InitializeComponent();
        MacDescription.IsVisible = OperatingSystem.IsMacOS();
        LinuxDescription.IsVisible = OperatingSystem.IsLinux();
        WindowsDescription.IsVisible = OperatingSystem.IsWindows();
        Download.IsVisible = !OperatingSystem.IsLinux();
        CancelWork.Click += (_, _) => work?.Cancel();
        Download.Click += async (_, _) => await Resolve(null, true);
        Reset.Click += async (_, _) => await Resolve(null, false);
        Locate.Click += async (_, _) =>
        {
            try
            {
                var selection = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFolderPickerAsync(new()
                { Title = "Choose the folder containing ffmpeg and ffprobe" });
                if (selection.FirstOrDefault()?.TryGetLocalPath() is { } dir) await Resolve(dir, false);
            }
            catch (Exception ex) { Status.Text = ex.Message; }
        };
    }

    internal async void Configure(Window owner, Task<ToolPair?> discovery, string? folder)
    {
        Folder = folder;
        Reset.IsVisible = folder != null;
        owner.Closing += (_, e) => { if (work != null) { e.Cancel = true; work.Cancel(); } };
        var current = revision;
        try { var pair = await discovery; if (current == revision) Describe(pair); }
        catch (Exception ex) { if (current == revision) Status.Text = ex.Message; }
    }

    void Describe(ToolPair? pair) => Status.Text = pair == null ? "No compatible pair found." :
        $"Ready   ·   {pair.Version}\n{Path.GetDirectoryName(pair.Ffmpeg)}\nStream copy   ·   Soft subtitles   ·   Burn-in {(pair.BurnIn ? "available" : "unavailable (requires libx264 and libass)")}";

    async Task Resolve(string? folder, bool download)
    {
        if (work != null) return;
        revision++;
        using var cts = work = new();
        Actions.IsEnabled = Reset.IsEnabled = false;
        CancelWork.IsVisible = Bar.IsVisible = true;
        Bar.Value = 0;
        Status.Text = "Checking tools…";
        ToolPair? pair = null;
        try
        {
            var progress = new Progress<(double Percent, string Text)>(p =>
            {
                if (work != cts) return;
                Bar.Value = p.Percent;
                Status.Text = p.Text;
            });
            pair = download ? await Task.Run(() => DependencyInstaller.Install(ToolPlatform.Local, progress, cts.Token))
                : folder == null ? await DependencyManager.Discover(null).WaitAsync(cts.Token)
                : await DependencyManager.Verify(folder, false, cts.Token);
            Folder = folder;
            Describe(pair);
        }
        catch (OperationCanceledException) { Status.Text = cts.IsCancellationRequested ? "Cancelled." : "Operation timed out. Try again."; }
        catch (Exception ex) { Status.Text = "Setup failed. " + ex.Message; }
        finally
        {
            work = null;
            Reset.IsVisible = Folder != null;
            Actions.IsEnabled = Reset.IsEnabled = true;
            CancelWork.IsVisible = Bar.IsVisible = false;
        }
        if (pair != null) Ready?.Invoke(pair);
    }
}
