using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

internal sealed record OpenUrlDialogResult(ResolvedUrlMedia Media, bool AddToPlaylist);

public partial class OpenUrlDialog : Window
{
    private readonly bool _addToPlaylist;
    private string? _ytDlpPath;
    private CancellationTokenSource? _activeCts;
    private bool _busy;
    private readonly int _maxHeight;
    private JsRuntime? _runtime;
    private bool _runtimeKnown, _updateSuggested;

    public OpenUrlDialog() : this(false, null, null) { }

    internal OpenUrlDialog(bool addToPlaylist, string? initialUrl = null, string? promptMessage = null, string? errorKey = null, int maxHeight = YtDlpManager.DefaultMaxHeight)
    {
        InitializeComponent();
        _addToPlaylist = addToPlaylist;
        _maxHeight = maxHeight;
        FlowDirection = Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);

        var L = Loc.Instance;
        HeaderText.Text = addToPlaylist ? L["playlist.addUrlTitle"] : L["url.dialogTitle"];
        Title = HeaderText.Text;
        ConfirmButton.Content = addToPlaylist ? L["url.addToPlaylistAction"] : L["url.openAction"];
        if (!string.IsNullOrWhiteSpace(promptMessage))
            HintText.Text = promptMessage;

        if (!string.IsNullOrWhiteSpace(initialUrl))
            UrlInput.Text = initialUrl;

        Opened += (_, _) =>
        {
            UrlInput.Focus();
            UrlInput.SelectAll();
        };

        Closing += (_, _) => _activeCts?.Cancel();
        CancelButton.Click += (_, _) =>
        {
            if (_busy)
                _activeCts?.Cancel();
            else
                Close(null);
        };
        CancelDownloadButton.Click += (_, _) => _activeCts?.Cancel();
        DownloadYtDlpButton.Click += async (_, _) => await InstallAsync(async (progress, token, verifying) =>
        {
            if (await YtDlpManager.Update(progress, token, verifying) == null) return L["links.upToDate"];
            _updateSuggested = false;
            return "";
        });
        DownloadRuntimeButton.Click += async (_, _) => await InstallAsync(async (progress, token, verifying) =>
        {
            await JsRuntime.InstallQuickJs(progress, token, onVerifying: verifying);
            return "";
        });
        ConfirmButton.Click += async (_, _) => await SubmitAsync();
        UrlInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !_busy)
            {
                e.Handled = true;
                _ = SubmitAsync();
            }
        };

        UrlInput.TextChanged += (_, _) => { if (!_busy) RefreshYtDlpStatus(); };
        RefreshYtDlpStatus();
        if (!string.IsNullOrEmpty(errorKey)) ShowProblem(errorKey);
        _ = LookForRuntime();
    }

    private async Task LookForRuntime()
    {
        _runtime = await Task.Run(() => JsRuntime.Find());
        _runtimeKnown = true;
        if (!_busy) RefreshYtDlpStatus();
    }

    /// <summary>Shows what went wrong, with the button that can fix it.</summary>
    private void ShowProblem(string key)
    {
        _updateSuggested = key == "url.errorNeedsUpdate";
        RefreshYtDlpStatus();
        ShowError(Loc.Instance[key]);
    }

    private void RefreshYtDlpStatus()
    {
        var L = Loc.Instance;
        _ytDlpPath = YtDlpManager.FindExecutable();
        if (!string.IsNullOrEmpty(_ytDlpPath))
        {
            // Only YouTube needs a runtime, so it is offered only for its links.
            var needsRuntime = _runtimeKnown && _runtime == null && UrlPlayback.IsYouTube(UrlInput.Text);
            YtDlpStatusText.Text = L[needsRuntime ? "links.runtimeNeeded" : "url.ytDlpReady"];
            YtDlpActions.IsVisible = needsRuntime || _updateSuggested;
            DownloadYtDlpButton.IsVisible = _updateSuggested;
            DownloadYtDlpButton.Content = L["links.update"];
            DownloadRuntimeButton.IsVisible = needsRuntime;
            CancelDownloadButton.IsVisible = false;
            DownloadProgress.IsVisible = false;
        }
        else
        {
            YtDlpStatusText.Text = L["url.ytDlpPromptBody"];
            YtDlpActions.IsVisible = true;
            DownloadYtDlpButton.IsVisible = true;
            DownloadYtDlpButton.Content = L["url.downloadYtDlp"];
            DownloadRuntimeButton.IsVisible = false;
            CancelDownloadButton.IsVisible = false;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = !string.IsNullOrEmpty(message);
    }

    private async Task InstallAsync(Func<IProgress<UpdateDownloadProgress>, CancellationToken, Action, Task<string>> install)
    {
        if (_busy) return;
        var L = Loc.Instance;
        var retry = ErrorText.IsVisible;
        var problem = "";
        _busy = true;
        ShowError("");
        ConfirmButton.IsEnabled = false;
        UrlInput.IsEnabled = false;
        YtDlpActions.IsVisible = true;
        DownloadYtDlpButton.IsVisible = DownloadRuntimeButton.IsVisible = false;
        CancelDownloadButton.IsVisible = true;
        DownloadProgress.IsVisible = true;
        DownloadProgress.IsIndeterminate = true;
        YtDlpStatusText.Text = L["links.downloading"];

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeCts != cts) return;
                    if (p.TotalBytes is > 0 and var total)
                    {
                        var pct = Math.Clamp((int)Math.Round(p.BytesReceived * 100d / total), 0, 100);
                        DownloadProgress.IsIndeterminate = false;
                        DownloadProgress.Value = pct;
                        YtDlpStatusText.Text = L.Format("links.downloadingPercent", ("percent", pct));
                    }
                    else
                    {
                        DownloadProgress.IsIndeterminate = true;
                    }
                });
            });

            problem = await install(
                progress,
                cts.Token,
                () => Dispatcher.UIThread.Post(() =>
                {
                    if (_activeCts != cts) return;
                    DownloadProgress.IsIndeterminate = true;
                    YtDlpStatusText.Text = L["links.verifying"];
                }));
        }
        catch (OperationCanceledException) { retry = false; }
        catch (UpdateChecksumException ex) { problem = ex.Message; }
        catch (Exception ex) { problem = L.Format("url.errorToolDownload", ("error", Desktop.ErrorText.DescribeDownload(ex))); }
        finally
        {
            _activeCts = null;
            _busy = false;
            ConfirmButton.IsEnabled = true;
            UrlInput.IsEnabled = true;
            CancelDownloadButton.IsVisible = false;
            DownloadProgress.IsVisible = false;
        }
        await LookForRuntime();
        ShowError(problem);
        // The tool was missing when the link was tried before, so try it again.
        if (retry && problem.Length == 0) await SubmitAsync();
    }

    private async Task SubmitAsync()
    {
        if (_busy) return;
        var L = Loc.Instance;
        ShowError("");

        if (!UrlPlayback.TryNormalizeUrl(UrlInput.Text, out var uri, out var normalized, out var errorKey) || uri == null)
        {
            ShowError(L[errorKey]);
            return;
        }

        if (UrlPlayback.IsDirectMediaUrl(uri))
        {
            Close(new OpenUrlDialogResult(UrlPlayback.BuildDirectMedia(uri), _addToPlaylist));
            return;
        }

        _ytDlpPath = YtDlpManager.FindExecutable();
        if (string.IsNullOrEmpty(_ytDlpPath))
        {
            RefreshYtDlpStatus();
            ShowError(L["url.errorMissingYtDlp"]);
            return;
        }

        _busy = true;
        ConfirmButton.IsEnabled = false;
        UrlInput.IsEnabled = false;
        ResolvePanel.IsVisible = true;
        ResolveStatusText.Text = L["url.resolving"];
        var failed = "";

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var resolved = await YtDlpManager.ResolveStreamAsync(_ytDlpPath, normalized, cts.Token, _maxHeight);
            Close(new OpenUrlDialogResult(resolved, _addToPlaylist));
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user.
        }
        catch (UrlPlaybackException ex)
        {
            failed = ex.MessageKey;
        }
        catch (Exception)
        {
            failed = "url.errorResolveFailed";
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            ConfirmButton.IsEnabled = true;
            UrlInput.IsEnabled = true;
            ResolvePanel.IsVisible = false;
        }
        if (failed.Length > 0) ShowProblem(failed);
    }
}
