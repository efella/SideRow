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

    public OpenUrlDialog() : this(false, null, null) { }

    internal OpenUrlDialog(bool addToPlaylist, string? initialUrl = null, string? promptMessage = null)
    {
        InitializeComponent();
        _addToPlaylist = addToPlaylist;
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
        DownloadYtDlpButton.Click += async (_, _) => await DownloadYtDlpAsync();
        ConfirmButton.Click += async (_, _) => await SubmitAsync();
        UrlInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !_busy)
            {
                e.Handled = true;
                _ = SubmitAsync();
            }
        };

        RefreshYtDlpStatus();
    }

    private void RefreshYtDlpStatus()
    {
        var L = Loc.Instance;
        _ytDlpPath = YtDlpManager.FindExecutable();
        if (!string.IsNullOrEmpty(_ytDlpPath))
        {
            YtDlpStatusText.Text = L["url.ytDlpReady"];
            YtDlpActions.IsVisible = false;
            DownloadProgress.IsVisible = false;
        }
        else
        {
            YtDlpStatusText.Text = L["url.ytDlpPromptBody"];
            YtDlpActions.IsVisible = true;
            DownloadYtDlpButton.IsVisible = true;
            CancelDownloadButton.IsVisible = false;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = !string.IsNullOrEmpty(message);
    }

    private async Task DownloadYtDlpAsync()
    {
        if (_busy) return;
        var L = Loc.Instance;
        _busy = true;
        ShowError("");
        ConfirmButton.IsEnabled = false;
        UrlInput.IsEnabled = false;
        DownloadYtDlpButton.IsEnabled = false;
        CancelDownloadButton.IsVisible = true;
        DownloadProgress.IsVisible = true;
        DownloadProgress.IsIndeterminate = true;
        YtDlpStatusText.Text = L["url.ytDlpDownloading"];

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
                        YtDlpStatusText.Text = L.Format("url.ytDlpDownloadingProgress", ("percent", pct));
                    }
                    else
                    {
                        DownloadProgress.IsIndeterminate = true;
                    }
                });
            });

            _ytDlpPath = await YtDlpManager.DownloadAndVerifyAsync(
                progress,
                cts.Token,
                onVerifying: () => Dispatcher.UIThread.Post(() =>
                {
                    if (_activeCts != cts) return;
                    DownloadProgress.IsIndeterminate = true;
                    YtDlpStatusText.Text = L["url.ytDlpVerifying"];
                }));

            RefreshYtDlpStatus();
        }
        catch (OperationCanceledException)
        {
            RefreshYtDlpStatus();
        }
        catch (UpdateChecksumException)
        {
            RefreshYtDlpStatus();
            ShowError(L["url.errorChecksum"]);
        }
        catch (Exception ex)
        {
            RefreshYtDlpStatus();
            ShowError(L.Format("url.errorDownloadFailed", ("error", ex.Message)));
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            ConfirmButton.IsEnabled = true;
            UrlInput.IsEnabled = true;
            DownloadYtDlpButton.IsEnabled = true;
            CancelDownloadButton.IsVisible = false;
            DownloadProgress.IsVisible = false;
        }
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

        _ytDlpPath ??= YtDlpManager.FindExecutable();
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

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var resolved = await YtDlpManager.ResolveStreamAsync(_ytDlpPath, normalized, cts.Token);
            Close(new OpenUrlDialogResult(resolved, _addToPlaylist));
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user.
        }
        catch (UrlPlaybackException ex)
        {
            ShowError(L[ex.MessageKey]);
        }
        catch (Exception)
        {
            ShowError(L["url.errorResolveFailed"]);
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            ConfirmButton.IsEnabled = true;
            UrlInput.IsEnabled = true;
            ResolvePanel.IsVisible = false;
        }
    }
}
