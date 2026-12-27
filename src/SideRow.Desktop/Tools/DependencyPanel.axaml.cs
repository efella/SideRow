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
                { Title = T("tools.pickToolFolder") });
                if (selection.FirstOrDefault()?.TryGetLocalPath() is { } dir) await Resolve(dir, false);
            }
            catch (Exception ex) { Status.Text = ErrorText.Describe(ex); }
        };
    }

    internal async void Configure(Window owner, Task<ToolPair?> discovery, string? folder)
    {
        Folder = folder;
        Reset.IsVisible = folder != null;
        owner.Closing += (_, e) => { if (work != null) { e.Cancel = true; work.Cancel(); } };
        var current = revision;
        try { var pair = await discovery; if (current == revision) Describe(pair); }
        catch (Exception ex) { if (current == revision) Status.Text = ErrorText.Describe(ex); }
    }

    void Describe(ToolPair? pair) => Status.Text = pair == null ? T("tools.notFound") :
        $"{T("room.ready")} · {pair.Version}\n{Path.GetDirectoryName(pair.Ffmpeg)}" + (pair.BurnIn ? "" : "\n" + T("tools.noBurnIn"));

    async Task Resolve(string? folder, bool download)
    {
        if (work != null) return;
        revision++;
        using var cts = work = new();
        Actions.IsEnabled = Reset.IsEnabled = false;
        CancelWork.IsVisible = Bar.IsVisible = true;
        Bar.Value = 0;
        Status.Text = T("tools.checkingTools");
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
        catch (OperationCanceledException) { Status.Text = T(cts.IsCancellationRequested ? "tools.cancelled" : "tools.timedOut"); }
        catch (Exception ex) { Status.Text = T("tools.setupFailed", ("error", download ? ErrorText.DescribeDownload(ex) : ErrorText.Describe(ex))); }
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
