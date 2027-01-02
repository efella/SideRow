using Avalonia.Threading;
using LibVLCSharp.Shared;
using System.Text.Json;
using SideRow.Desktop.Localization;
using static SideRow.Desktop.TimelineSync;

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

    private LinkStream? linkStream;
    private volatile float linkCache = 100;
    private long heldSince, stateAt, refilledAt, holdFor = 700;

    private void OpenLinkStream(ResolvedUrlMedia? media)
    {
        linkStream?.Dispose();
        linkCache = 0;
        linkStream = null;
        if (media is not { InPieces: true }) return;
        var maxHeight = prefs.LinkMaxHeight;
        var stream = linkStream = new(LinkAddresses(media), media.UserAgent, media.Referrer, newAddresses: async token =>
            YtDlpManager.FindExecutable() is { Length: > 0 } ytDlp ? LinkAddresses(await YtDlpManager.ResolveStreamAsync(ytDlp, media.CanonicalUrl, token, maxHeight)) : null);
        stream.Failed += refused => Dispatcher.UIThread.Post(() =>
        {
            if (closed || linkStream != stream) return;
            Notice(T(refused ? "url.errorBlocked" : "url.errorNetwork"));
        });
    }

    private static string[] LinkAddresses(ResolvedUrlMedia media) => new[] { media.StreamUrl, media.AudioStreamUrl }.OfType<string>().ToArray();

    /// <summary>Waits longer each time when playback stopped again right after the last wait.</summary>
    private void LinkHeld(bool held)
    {
        if (held) holdFor = refilledAt > 0 && Now - refilledAt < 6000 ? Math.Min(holdFor * 2, 5000) : 700;
        else refilledAt = Now;
    }

    /// <summary>LibVLC has what it needs to go on from the current position.</summary>
    private bool LinkFilled(long now) => now - heldSince > holdFor && linkCache >= 100 && linkStream?.Waiting != true;

    /// <summary>
    /// In a room, a video from the web that has to load stops for everyone and goes on by itself. Each person loads
    /// it from the site, so anyone can be the one who waits.
    /// </summary>
    private void CheckLink(long now)
    {
        if (!IsUrlPlayback || !ready || closed || Duration <= 0 || player.State is VLCState.Error or VLCState.Ended or VLCState.Stopped) return;
        if (holding)
        {
            // Playback starts after a while in any case. If it stops again, the room waits again.
            if ((!LinkFilled(now) && now - heldSince < 20000) || holdRequested && now - requestedAt < 500) return;
            holdRequested = true;
            requestedAt = now;
            Intent("refill");
        }
        else if (running && scheduled == null && now > settle && now - lastProgress > 1200 && (!holdRequested || now - requestedAt > 500))
        {
            holdRequested = true;
            requestedAt = now;
            player.SetPause(true);
            // LibVLC reports the old time until a seek is done.
            var reached = mediaPosition > heldPosition - 3000 && mediaPosition < heldPosition + 3000 + (now - stateAt) * baseRate;
            Intent("hold", reached ? mediaPosition : heldPosition);
        }
    }

    private bool IsUrlPlayback => !string.IsNullOrEmpty(activeUrl);

    private DeepLinkRequest? pendingDeepLink;

    private void SetupUrlPlayback()
    {
        OpenUrlButton.Click += async (_, _) => await PromptOpenUrlAsync();
        WelcomeUrlButton.Click += async (_, _) => await PromptOpenUrlAsync();
        LibOpenUrlButton.Click += async (_, _) => await PromptOpenUrlAsync();
        PlaylistAddUrlButton.Click += async (_, _) => await PromptOpenUrlAsync(addToPlaylist: true);
        Opened += (_, _) =>
        {
            if (pendingDeepLink is not { } req) return;
            pendingDeepLink = null;
            HandleDeepLink(req);
        };
    }

    internal void QueueDeepLink(DeepLinkRequest request)
    {
        if (IsLoaded)
            Dispatcher.UIThread.Post(() => HandleDeepLink(request));
        else
            pendingDeepLink = request;
    }

    internal void HandleDeepLink(DeepLinkRequest request)
    {
        if (closed) return;
        ShowInspector(0);
        if (!string.IsNullOrEmpty(request.RoomCode) && peer == null && !InviteBox.IsReadOnly)
            InviteBox.Text = request.RoomCode;

        if (request.Kind == DeepLinkKind.Play && !string.IsNullOrEmpty(request.Url))
        {
            if (peer != null && !CanControl)
            {
                Notice(Loc.Instance["url.errorHostOnly"]);
                return;
            }
            _ = OpenUrlFromSourceAsync(request.Url, request.Title, broadcastRoom: true);
        }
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

    private OpenUrlDialog? urlDialog;

    /// <param name="follow">The room already plays this address, so opening it changes nothing for the others.</param>
    private async Task PromptOpenUrlAsync(bool addToPlaylist = false, string? initialUrl = null, string? promptMessage = null, string? errorKey = null, bool follow = false)
    {
        if (closed) return;
        if (peer != null && !CanControl && !follow)
        {
            Notice(Loc.Instance["url.errorHostOnly"]);
            return;
        }

        urlDialog?.Close(null);
        var dialog = urlDialog = new OpenUrlDialog(addToPlaylist, initialUrl, promptMessage, errorKey, prefs.LinkMaxHeight);
        var result = await dialog.ShowDialog<OpenUrlDialogResult?>(this);
        if (urlDialog == dialog) urlDialog = null;
        if (closed || result == null) return;

        if (follow)
        {
            // The room can have moved on while the dialog was open, and the person can have typed another address.
            if (pendingRemoteUrl is { } wanted && wanted.Url == initialUrl) ApplyResolvedUrlMedia(result.Media with { CanonicalUrl = wanted.Url }, broadcastRoom: false);
            return;
        }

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
            LoadVideo(media.StreamUrl, [], remoteUrl: media);
            if (media.MissingRuntime && media.Height is > 0 and < 480 && prefs.LinkMaxHeight >= 480) Notice(T("links.lowQuality", ("height", media.Height)));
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
            Notice(ErrorText.Describe(ex));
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

    private async Task OpenUrlFromSourceAsync(string rawUrl, string? fallbackTitle = null, long fallbackDurationMs = 0, bool broadcastRoom = false, bool follow = false)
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
            await PromptOpenUrlAsync(initialUrl: normalized, promptMessage: follow ? T("links.roomNeedsTool") : null, errorKey: "url.errorMissingYtDlp", follow: follow);
            return;
        }

        urlResolveCts?.Cancel();
        using var cts = urlResolveCts = new CancellationTokenSource();
        Notice(Loc.Instance["url.resolving"]);
        try
        {
            var resolved = await YtDlpManager.ResolveStreamAsync(ytDlp, normalized, cts.Token, prefs.LinkMaxHeight);
            if (closed || cts.IsCancellationRequested) return;
            // Everyone in a room uses the host's address, even when the site gives this computer another one.
            ApplyResolvedUrlMedia(follow ? resolved with { CanonicalUrl = normalized } : resolved, broadcastRoom);
        }
        catch (OperationCanceledException) { }
        catch (UrlPlaybackException ex)
        {
            if (closed) return;
            // The dialog has the button that fixes these two.
            if (ex.MessageKey is "url.errorNeedsUpdate" or "url.errorNeedsRuntime")
                await PromptOpenUrlAsync(initialUrl: normalized, errorKey: ex.MessageKey, follow: follow);
            else Notice(Loc.Instance[ex.MessageKey]);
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
        _ = OpenUrlFromSourceAsync(normalized, f.DisplayTitle, f.Duration, broadcastRoom: true);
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
        _ = OpenUrlFromSourceAsync(remote.Url, remote.Title, remote.DurationMs, broadcastRoom: false, follow: true);
    }
}
