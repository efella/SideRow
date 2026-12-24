using System.Text.Json;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private string activeUrl = "";
    private string activeUrlTitle = "";
    private long activeUrlDurationMs;
    private ResolvedUrlMedia? activeResolvedUrl;
    private long roomUrlRevision;
    private CancellationTokenSource? urlResolveCts;
    private RoomUrlState? pendingRemoteUrl;

    private bool IsUrlPlayback => !string.IsNullOrEmpty(activeUrl);

    private void SetupUrlPlayback()
    {
        OpenUrlButton.Click += async (_, _) => await PromptOpenUrlAsync();
        WelcomeUrlButton.Click += async (_, _) => await PromptOpenUrlAsync();
        LibOpenUrlButton.Click += async (_, _) => await PromptOpenUrlAsync();
        PlaylistAddUrlButton.Click += async (_, _) => await PromptOpenUrlAsync(addToPlaylist: true);
    }

    private void ClearActiveUrl(bool broadcastIfHost = false)
    {
        urlResolveCts?.Cancel();
        activeUrl = "";
        activeUrlTitle = "";
        activeUrlDurationMs = 0;
        activeResolvedUrl = null;
        pendingRemoteUrl = null;
        if (broadcastIfHost && host && peer != null)
            peer.Send(new { op = "roomUrl", value = (object?)null });
    }

    private void BroadcastRoomUrlIfHost(string canonicalUrl, string title, long durationMs)
    {
        if (!host || peer == null || TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(timelineOnly)) return;
        roomUrlRevision++;
        peer.Send(new
        {
            op = "roomUrl",
            value = new { url = canonicalUrl, title, durationMs = Math.Max(0, durationMs), revision = roomUrlRevision }
        });
    }

    private async Task PromptOpenUrlAsync(bool addToPlaylist = false, string? initialUrl = null, string? promptMessage = null)
    {
        if (closed) return;
        if (peer != null && !CanControl)
        {
            Notice(Loc.Instance["url.errorHostOnly"]);
            return;
        }

        var dialog = new OpenUrlDialog(addToPlaylist, initialUrl, promptMessage);
        var result = await dialog.ShowDialog<OpenUrlDialogResult?>(this);
        if (closed || result == null) return;

        if (result.AddToPlaylist)
        {
            AddUrlToPlaylist(result.Media);
            return;
        }

        ApplyResolvedUrlMedia(result.Media, broadcastRoom: true);
    }

    private void ApplyResolvedUrlMedia(ResolvedUrlMedia media, bool broadcastRoom)
    {
        if (closed) return;
        try
        {
            ReleasePreview();
            openedFromLibrary = false;
            LoadVideo(media.StreamUrl, [], remoteUrl: media);
            if (!broadcastRoom) return;

            if (peer != null && host)
            {
                BroadcastRoomUrlIfHost(media.CanonicalUrl, media.Title, media.DurationMs);
            }
            else if (peer != null && !host && CanControl && epoch != "")
            {
                Send(new("url_load", Url: media.CanonicalUrl, DisplayTitle: media.Title, Duration: media.DurationMs));
            }
        }
        catch (Exception ex)
        {
            Notice(ex.Message);
        }
    }

    private void AddUrlToPlaylist(ResolvedUrlMedia media)
    {
        if (peer != null && !CanControl)
        {
            Notice(Loc.Instance["url.errorHostOnly"]);
            return;
        }
        if (queue.Length >= RoomPlaylistManager.MaxItems) return;

        var hash = UrlPlayback.ComputeUrlIdentity(media.CanonicalUrl);
        var meta = new PlaylistItemMeta(
            RoomPlaylistManager.NewItemId(),
            media.Title,
            media.DurationMs,
            hash,
            0,
            media.CanonicalUrl);

        if (peer != null && !host)
        {
            var metaJson = RoomPlaylistManager.SerializeItems([meta]);
            queue =
            [
                .. queue,
                new QueueItem(meta.Title, meta.FileHash, null)
                {
                    Id = meta.Id,
                    DurationMs = meta.DurationMs,
                    Url = meta.Url,
                    IsMixedMedia = true
                }
            ];
            customPlaylist = true;
            SendPlaylistOp("add", metaJson);
            RefreshPlaylistUi();
            return;
        }

        var nextState = RoomPlaylistManager.AddItems(CurrentPlaylistSyncState(), [meta]);
        playlistRevision = nextState.Revision;
        queue =
        [
            .. queue,
            new QueueItem(meta.Title, meta.FileHash, null)
            {
                Id = meta.Id,
                DurationMs = meta.DurationMs,
                Url = meta.Url,
                IsMixedMedia = true
            }
        ];
        customPlaylist = true;
        scopes = null;
        nextBeat = 0;
        BroadcastPlaylistIfHost();
        UpdateSeriesUi();
        RefreshPlaylistUi();
    }

    private async Task OpenUrlFromSourceAsync(string rawUrl, string? fallbackTitle = null, long fallbackDurationMs = 0, bool broadcastRoom = false, bool promptIfMissingYtDlp = true)
    {
        if (closed) return;
        if (!UrlPlayback.TryNormalizeUrl(rawUrl, out var uri, out var normalized, out var errorKey) || uri == null)
        {
            Notice(Loc.Instance[errorKey]);
            return;
        }

        if (UrlPlayback.IsDirectMediaUrl(uri))
        {
            ApplyResolvedUrlMedia(UrlPlayback.BuildDirectMedia(uri, fallbackTitle, fallbackDurationMs), broadcastRoom);
            return;
        }

        var ytDlp = YtDlpManager.FindExecutable();
        if (string.IsNullOrEmpty(ytDlp))
        {
            if (promptIfMissingYtDlp)
                await PromptOpenUrlAsync(addToPlaylist: false, initialUrl: normalized, promptMessage: Loc.Instance["url.ytDlpPromptBody"]);
            else
                Notice(Loc.Instance["url.errorMissingYtDlp"]);
            return;
        }

        urlResolveCts?.Cancel();
        using var cts = urlResolveCts = new CancellationTokenSource();
        Notice(Loc.Instance["url.resolving"]);
        try
        {
            var resolved = await YtDlpManager.ResolveStreamAsync(ytDlp, normalized, cts.Token);
            if (closed || cts.IsCancellationRequested) return;
            ApplyResolvedUrlMedia(resolved, broadcastRoom);
        }
        catch (OperationCanceledException) { }
        catch (UrlPlaybackException ex)
        {
            if (!closed) Notice(Loc.Instance[ex.MessageKey]);
        }
        catch (Exception)
        {
            if (!closed) Notice(Loc.Instance["url.errorResolveFailed"]);
        }
        finally
        {
            if (urlResolveCts == cts) urlResolveCts = null;
        }
    }

    private void HandleUrlLoadFrame(Frame f)
    {
        if (!host || TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(timelineOnly) || (hostOnly && f.Origin == "guest")) return;
        if (!UrlPlayback.TryNormalizeUrl(f.Url, out _, out var normalized, out _)) return;
        _ = OpenUrlFromSourceAsync(normalized, f.DisplayTitle, f.Duration, broadcastRoom: true, promptIfMissingYtDlp: true);
    }

    private void ApplyRemoteRoomUrl(JsonElement value)
    {
        if (host || TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(timelineOnly)) return;
        if (value.ValueKind == JsonValueKind.Null)
        {
            pendingRemoteUrl = null;
            return;
        }

        var remote = UrlPlayback.FromRoomJsonElement(value);
        if (remote == null) return;
        if (string.Equals(remote.Url, activeUrl, StringComparison.Ordinal)) return;

        pendingRemoteUrl = remote;
        _ = OpenUrlFromSourceAsync(remote.Url, remote.Title, remote.DurationMs, broadcastRoom: false, promptIfMissingYtDlp: true);
    }
}
