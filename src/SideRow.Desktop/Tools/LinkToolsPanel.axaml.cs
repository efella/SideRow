using Avalonia.Controls;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

/// <summary>yt-dlp, its JavaScript runtime and the quality of videos from links, on the Tools page of Preferences.</summary>
public partial class LinkToolsPanel : UserControl
{
    private static readonly int[] Heights = [2160, 1440, 1080, 720, 480, 360];
    private CancellationTokenSource? work;
    private string? tool;
    private string version = "";
    private JsRuntime? runtime;
    private bool looked;

    public LinkToolsPanel()
    {
        InitializeComponent();
        Quality.ItemsSource = Heights.Select(height => $"{height}p").ToArray();
        UpdateTool.Click += async (_, _) => await Run(async (progress, token) => await YtDlpManager.Update(progress, token) == null ? "links.upToDate" : "links.updated");
        GetRuntime.Click += async (_, _) => await Run(async (progress, token) => { await JsRuntime.InstallQuickJs(progress, token); return ""; });
        CancelWork.Click += (_, _) => work?.Cancel();
        AttachedToVisualTree += async (_, _) => { Loc.Instance.LanguageChanged += Describe; Describe(null, EventArgs.Empty); if (!looked) await Look(); };
        DetachedFromVisualTree += (_, _) => Loc.Instance.LanguageChanged -= Describe;
    }

    internal int HighestVideo
    {
        get => Heights[Math.Max(0, Quality.SelectedIndex)];
        set => Quality.SelectedIndex = Array.IndexOf(Heights, Heights.OrderBy(height => Math.Abs(height - value)).First());
    }

    internal void Configure(Window owner) => owner.Closing += (_, _) => work?.Cancel();

    private async Task Look()
    {
        (tool, version, runtime) = await Task.Run(async () =>
        {
            var found = YtDlpManager.FindExecutable();
            return (found, found == null ? "" : await YtDlpManager.Version(found, CancellationToken.None), JsRuntime.Find());
        });
        looked = true;
        Describe(null, EventArgs.Empty);
    }

    private void Describe(object? sender, EventArgs e)
    {
        var own = tool != null && Path.GetDirectoryName(tool) == Path.GetFullPath(ToolPlatform.ToolsRoot);
        ToolText.Text = !looked ? T("tools.checkingTools")
            : tool == null ? T("links.toolMissing")
            : T("links.toolFound", ("version", version)) + "\n" + Loc.Instance.Mark(tool) + (own ? "" : "\n" + T("links.toolElsewhere"));
        RuntimeText.IsVisible = looked;
        RuntimeText.Text = runtime == null ? T("links.runtimeMissing") : T("links.runtimeFound", ("name", runtime.Name));
        UpdateTool.Content = T(tool == null ? "url.downloadYtDlp" : "links.update");
        UpdateTool.IsVisible = looked && work == null;
        GetRuntime.IsVisible = looked && runtime == null && work == null;
        CancelWork.IsVisible = Bar.IsVisible = work != null;
    }

    private async Task Run(Func<IProgress<UpdateDownloadProgress>, CancellationToken, Task<string>> action)
    {
        if (work != null) return;
        using var cancel = work = new();
        var message = "";
        Bar.IsIndeterminate = true;
        Result.IsVisible = false;
        Describe(null, EventArgs.Empty);
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                if (work != cancel || p.TotalBytes is not > 0) return;
                Bar.IsIndeterminate = false;
                Bar.Value = p.BytesReceived * 100d / p.TotalBytes.Value;
            });
            message = await action(progress, cancel.Token);
            if (message.Length > 0) message = T(message);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (UpdateChecksumException ex) { message = ex.Message; }
        catch (Exception ex) { message = T("url.errorToolDownload", ("error", ErrorText.DescribeDownload(ex))); }
        work = null;
        await Look();
        Result.Text = message;
        Result.IsVisible = message.Length > 0;
    }
}
