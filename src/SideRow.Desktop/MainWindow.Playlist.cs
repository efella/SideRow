using SideRow.Desktop.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private bool customPlaylist;
    private long playlistRevision;
    private string prefetchedNextHash = "";
    private int dragPlaylistFromIndex = -1;
    private bool HasPlaylist => queue.Length > 0 && (IsSeries || customPlaylist);

    private void SetupPlaylist()
    {
        PlaylistAddButton.Click += async (_, _) => await PickPlaylistFilesAsync();
        PlaylistClearButton.Click += (_, _) => ClearPlaylist();

        DragDrop.SetAllowDrop(PlaylistPanel, true);
        PlaylistPanel.AddHandler(DragDrop.DragOverEvent, OnPlaylistDragOver);
        PlaylistPanel.AddHandler(DragDrop.DropEvent, OnPlaylistDrop);
        RefreshPlaylistUi();
    }

    private void OnPlaylistDragOver(object? sender, DragEventArgs e)
    {
        if (e.Handled) return;
        e.DragEffects = CanControl && e.DataTransfer.TryGetFiles() is not null
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnPlaylistDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        if (!CanControl)
        {
            Notice(T("playlist.hostOnlyModify"));
            return;
        }
        var items = e.DataTransfer.TryGetFiles()?.ToArray() ?? [];
        var paths = items.Select(i => i.TryGetLocalPath()).OfType<string>()
            .Where(p => File.Exists(p) && IsMovie(p))
            .ToArray();
        if (paths.Length == 0) return;
        await AddFilesToPlaylistAsync(paths);
    }

    private async Task PickPlaylistFilesAsync()
    {
        if (!CanControl)
        {
            Notice(T("playlist.hostOnlyModify"));
            return;
        }
        var items = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = T("playlist.addVideosTitle"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(T("mediaInfo.video")) { Patterns = MovieExtensions.Select(ext => "*" + ext).ToArray() }]
        });
        if (closed || items.Count == 0) return;
        var paths = items.Select(i => i.TryGetLocalPath()).OfType<string>()
            .Where(p => File.Exists(p) && IsMovie(p))
            .ToArray();
        if (paths.Length > 0) await AddFilesToPlaylistAsync(paths);
    }

    private PlaylistSyncState CurrentPlaylistSyncState() => new(
        playlistRevision,
        currentIndex,
        queue.Take(RoomPlaylistManager.MaxItems)
            .Select(item => new PlaylistItemMeta(item.Id, item.Name, item.DurationMs, item.Hash, item.Size, item.Url))
            .ToArray());

    private void BroadcastPlaylistIfHost()
    {
        if (peer == null || !host || epoch == "") return;
        peer.Send(new { op = "playlist", value = CurrentPlaylistSyncState() });
    }

    private void SendPlaylistOp(string op, string payload = "")
    {
        if (peer == null || host || epoch == "") return;
        Send(new("playlist_op", Hash: identity, PlaylistOp: op, PlaylistPayload: payload));
    }

    private async Task AddFilesToPlaylistAsync(string[] paths)
    {
        if (paths.Length == 0) return;
        if (queue.Length == 0 && loaded && !string.IsNullOrEmpty(movie))
        {
            long curSize = 0;
            try { curSize = new FileInfo(movie).Length; } catch (Exception) { }
            queue =
            [
                new QueueItem(Path.GetFileName(movie), identity, [movie, .. sidecars])
                {
                    DurationMs = Duration,
                    Size = curSize,
                    IsMixedMedia = true
                }
            ];
            currentIndex = 0;
        }

        var existingPaths = new HashSet<string>(
            queue.SelectMany(q => q.Files ?? []).Where(File.Exists),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var additions = new List<(string Path, PlaylistItemMeta Meta)>();
        foreach (var path in paths)
        {
            if (queue.Length + additions.Count >= RoomPlaylistManager.MaxItems) break;
            if (existingPaths.Contains(path)) continue;
            long size = 0;
            try { size = new FileInfo(path).Length; } catch (Exception) { }
            var hash = MediaIdentity.Cached(path);
            additions.Add((path, new PlaylistItemMeta(RoomPlaylistManager.NewItemId(), Path.GetFileName(path), 0, hash, size)));
        }
        if (additions.Count == 0) return;

        if (peer != null && !host)
        {
            // Keep local paths mapped by id/hash when host echoes back the authoritative list.
            var metaJson = RoomPlaylistManager.SerializeItems(additions.Select(a => a.Meta).ToArray());
            foreach (var (p, m) in additions)
                queue = [.. queue, new QueueItem(m.Title, m.FileHash, [p]) { Id = m.Id, Size = m.Size, IsMixedMedia = true }];
            customPlaylist = true;
            SendPlaylistOp("add", metaJson);
            RefreshPlaylistUi();
            _ = HashAddedPlaylistItemsAsync(additions);
            return;
        }

        var nextState = RoomPlaylistManager.AddItems(CurrentPlaylistSyncState(), additions.Select(a => a.Meta));
        playlistRevision = nextState.Revision;
        var itemsList = queue.ToList();
        foreach (var (p, m) in additions)
            itemsList.Add(new QueueItem(m.Title, m.FileHash, [p]) { Id = m.Id, Size = m.Size, IsMixedMedia = true });
        queue = itemsList.ToArray();
        customPlaylist = true;
        scopes = null;
        nextBeat = 0;
        BroadcastPlaylistIfHost();
        UpdateSeriesUi();
        RefreshPlaylistUi();
        _ = HashAddedPlaylistItemsAsync(additions);
    }

    private async Task HashAddedPlaylistItemsAsync(List<(string Path, PlaylistItemMeta Meta)> additions)
    {
        var changed = false;
        foreach (var (path, meta) in additions)
        {
            if (closed) return;
            try
            {
                var hash = await MediaIdentity.ComputeAsync(path, indexCancel.Token);
                var entry = Array.Find(queue, q => q.Id == meta.Id || q.Files?.FirstOrDefault() == path);
                if (entry != null && entry.Hash != hash)
                {
                    entry.Hash = hash;
                    changed = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        }
        if (changed && !closed)
        {
            playlistRevision++;
            nextBeat = 0;
            BroadcastPlaylistIfHost();
            RefreshPlaylistUi();
        }
    }

    private void MovePlaylistItem(int fromIndex, int toIndex)
    {
        if (!CanControl || (uint)fromIndex >= queue.Length || (uint)toIndex >= queue.Length || fromIndex == toIndex) return;
        if (peer != null && !host)
        {
            SendPlaylistOp("move", $"{fromIndex}:{toIndex}");
            return;
        }
        var nextState = RoomPlaylistManager.Move(CurrentPlaylistSyncState(), fromIndex, toIndex);
        var list = queue.ToList();
        var moving = list[fromIndex];
        list.RemoveAt(fromIndex);
        list.Insert(toIndex, moving);
        queue = list.ToArray();
        currentIndex = nextState.ActiveIndex;
        playlistRevision = nextState.Revision;
        customPlaylist = true;
        scopes = null;
        nextBeat = 0;
        BroadcastPlaylistIfHost();
        UpdateSeriesUi();
        RefreshPlaylistUi();
    }

    private void RemovePlaylistItem(int index)
    {
        if (!CanControl || (uint)index >= queue.Length) return;
        if (peer != null && !host)
        {
            SendPlaylistOp("remove", index.ToString());
            return;
        }
        var nextState = RoomPlaylistManager.RemoveAt(CurrentPlaylistSyncState(), index);
        var list = queue.ToList();
        list.RemoveAt(index);
        queue = list.ToArray();
        currentIndex = nextState.ActiveIndex;
        playlistRevision = nextState.Revision;
        if (queue.Length == 0) customPlaylist = false;
        scopes = null;
        nextBeat = 0;
        BroadcastPlaylistIfHost();
        UpdateSeriesUi();
        RefreshPlaylistUi();
    }

    private void ClearPlaylist()
    {
        if (!CanControl || queue.Length == 0) return;
        if (peer != null && !host)
        {
            SendPlaylistOp("clear");
            return;
        }
        queue = [];
        currentIndex = -1;
        customPlaylist = false;
        queueId = "";
        prefetchedNextHash = "";
        playlistRevision++;
        scopes = null;
        nextBeat = 0;
        ResetNext();
        BroadcastPlaylistIfHost();
        UpdateSeriesUi();
        RefreshPlaylistUi();
    }

    private void HandlePlaylistOp(Frame f)
    {
        if (!host || (hostOnly && f.Origin == "guest")) return;
        switch (f.PlaylistOp)
        {
            case "add":
                var items = RoomPlaylistManager.DeserializeItems(f.PlaylistPayload);
                if (items == null || items.Length == 0) return;
                var nextAdd = RoomPlaylistManager.AddItems(CurrentPlaylistSyncState(), items);
                playlistRevision = nextAdd.Revision;
                queue = [.. queue, .. items.Select(m =>
                {
                    var isUrl = !string.IsNullOrEmpty(m.Url);
                    var local = !isUrl && m.FileHash.Length == 64 ? episodeLookup.Find(new LocalEpisodeQuery(m.FileHash, "", m.Title, m.Size)) : null;
                    return new QueueItem(m.Title, isUrl ? UrlPlayback.ComputeUrlIdentity(m.Url) : m.FileHash, local != null ? [local] : null)
                    {
                        Id = m.Id,
                        DurationMs = m.DurationMs,
                        Size = m.Size,
                        Url = m.Url,
                        FromOthers = isUrl,
                        IsMixedMedia = true
                    };
                })];
                customPlaylist = true;
                break;

            case "move":
                var parts = f.PlaylistPayload.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out var from) && int.TryParse(parts[1], out var to))
                {
                    MovePlaylistItem(from, to);
                    return;
                }
                return;

            case "remove":
                if (int.TryParse(f.PlaylistPayload, out var rmIdx))
                {
                    RemovePlaylistItem(rmIdx);
                    return;
                }
                return;

            case "clear":
                ClearPlaylist();
                return;

            default:
                return;
        }
        scopes = null;
        nextBeat = 0;
        BroadcastPlaylistIfHost();
        UpdateSeriesUi();
        RefreshPlaylistUi();
    }

    private void ApplyRemotePlaylist(PlaylistSyncState remote)
    {
        if (host) return;
        var existingById = queue.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var existingByHash = new Dictionary<string, QueueItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in queue)
            if (q.Hash.Length == 64) existingByHash.TryAdd(q.Hash, q);

        var updated = new QueueItem[remote.Items.Length];
        for (var i = 0; i < remote.Items.Length; i++)
        {
            var meta = remote.Items[i];
            QueueItem? existing = existingById.GetValueOrDefault(meta.Id);
            if (existing == null && meta.FileHash.Length == 64)
                existing = existingByHash.GetValueOrDefault(meta.FileHash);

            var isUrl = !string.IsNullOrEmpty(meta.Url);
            string[]? files = isUrl ? null : existing?.Files;
            if (!isUrl && files == null && meta.FileHash.Length == 64)
            {
                var found = episodeLookup.Find(new LocalEpisodeQuery(meta.FileHash, "", meta.Title, meta.Size));
                if (found != null) files = [found];
            }
            if (!isUrl && files == null && loaded && meta.FileHash.Length == 64 && meta.FileHash.Equals(identity, StringComparison.OrdinalIgnoreCase))
                files = [movie, .. sidecars];

            updated[i] = new QueueItem(meta.Title, isUrl ? UrlPlayback.ComputeUrlIdentity(meta.Url) : meta.FileHash, files)
            {
                Id = meta.Id,
                DurationMs = meta.DurationMs,
                Size = meta.Size,
                Url = meta.Url,
                // The id comes from the host, so it only counts together with the same address.
                FromOthers = isUrl && !(existing is { FromOthers: false } && existing.Url == meta.Url),
                IsMixedMedia = true,
                Early = existing?.Early,
                AdditionId = existing?.AdditionId ?? "",
                AdditionManifest = existing?.AdditionManifest ?? ""
            };
        }

        playlistRevision = remote.Revision;
        queue = updated;
        customPlaylist = updated.Length > 0;
        if (remote.ActiveIndex >= 0 && remote.ActiveIndex < updated.Length && !loaded)
            currentIndex = remote.ActiveIndex;
        else if (loaded)
        {
            var matchIdx = Array.FindIndex(updated, q =>
                (q.Files?.FirstOrDefault() == movie && movie != "") ||
                (q.Hash.Length == 64 && q.Hash.Equals(identity, StringComparison.OrdinalIgnoreCase)));
            if (matchIdx >= 0) currentIndex = matchIdx;
            else if (remote.ActiveIndex >= 0 && remote.ActiveIndex < updated.Length) currentIndex = remote.ActiveIndex;
        }
        scopes = null;
        nextBeat = 0;
        UpdateSeriesUi();
        RefreshPlaylistUi();
    }

    private void SendPlaylistItemToMissing(int index)
    {
        if ((uint)index >= queue.Length) return;
        var item = queue[index];
        if (item.Files is not { Length: > 0 } files || !File.Exists(files[0]))
        {
            Notice(T("errors.fileGone"));
            return;
        }
        if (epoch == "" || transfer.State is not ("idle" or "sent" or "received"))
        {
            Notice(T("transfer.finishFirst"));
            return;
        }
        if (transfer.State == "received") ShowTransfer(new());
        var targets = host && Group
            ? guests.Where(x => !HasEpisode(x.Value, index)).Select(x => x.Key).ToArray()
            : null;
        if (targets is { Length: 0 })
        {
            Notice(T("transfer.summaryEveryoneHasIt"));
            return;
        }
        _ = StartUpload([files[0]], 0, true, prefs.PreferredOnly, targets, upNext: item.Hash.Length == 64 ? item.Hash : null);
    }

    private void RefreshPlaylistUi()
    {
        if (closed) return;
        var show = HasPlaylist || InRoom;
        PlaylistPanel.IsVisible = show;
        if (!show) return;

        PlaylistPanel.Header = queue.Length > 0
            ? Localization.Loc.Instance.Format("playlist.titleCount", ("count", queue.Length))
            : Localization.Loc.Instance["playlist.title"];
        PlaylistAddButton.IsEnabled = CanControl && queue.Length < RoomPlaylistManager.MaxItems;
        PlaylistClearButton.IsVisible = queue.Length > 0;
        PlaylistClearButton.IsEnabled = CanControl;
        PlaylistEmpty.IsVisible = queue.Length == 0;
        PlaylistRows.Children.Clear();

        for (var i = 0; i < queue.Length; i++)
        {
            var idx = i;
            var item = queue[i];
            var isCurrent = i == currentIndex;
            var isUrlItem = !string.IsNullOrEmpty(item.Url);
            var status = isUrlItem
                ? "URL"
                : peer == null
                    ? T(item.Available ? "playlist.ready" : "playlist.missing")
                    : EpisodeStatus(i);
            var canSend = !isUrlItem && peer != null && epoch != "" && item.Files is { Length: > 0 } && (!Group || host) &&
                          Flow(i).CanSend && transfer.State is "idle" or "sent" or "received";

            var titleBtn = new Button
            {
                Content = new TextBlock
                {
                    Text = Display(item.Name),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                    FontSize = 12,
                    Foreground = isCurrent ? amberBrush : Brushes.WhiteSmoke
                },
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 1),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = false,
                IsEnabled = CanControl
            };
            ToolTip.SetTip(titleBtn, item.Name);
            titleBtn.Click += (_, _) => SelectEpisode(idx);

            var metaParts = new List<string>();
            if (item.DurationMs > 0) metaParts.Add(Clock(item.DurationMs, item.DurationMs >= 3600000));
            if (item.Size > 0) metaParts.Add(Bytes(item.Size));
            if (!string.IsNullOrEmpty(status)) metaParts.Add(status);
            var metaText = new TextBlock
            {
                Text = Loc.Instance.Mark(string.Join(" · ", metaParts)),
                FontSize = 10,
                Foreground = !isUrlItem && (peer == null ? item.Available : PartnerHas(i))
                    ? Brushes.MediumSeaGreen
                    : !isUrlItem && (peer == null || OffersEpisode(i))
                        ? Brushes.IndianRed
                        : Brushes.LightGray,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var textStack = new StackPanel { Spacing = 1, Children = { titleBtn, metaText } };

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            if (canSend)
            {
                var sendBtn = new Button { Content = T("playlist.send"), Padding = new Thickness(5, 1), FontSize = 10, Focusable = false };
                sendBtn.Classes.Add("drawer-send");
                sendBtn.Click += (_, _) => SendPlaylistItemToMissing(idx);
                actions.Children.Add(sendBtn);
            }
            var upBtn = new Button { Content = "↑", Padding = new Thickness(4, 1), FontSize = 10, Focusable = false, IsEnabled = CanControl && i > 0 };
            upBtn.Classes.Add("flat");
            upBtn.Click += (_, _) => MovePlaylistItem(idx, idx - 1);
            var downBtn = new Button { Content = "↓", Padding = new Thickness(4, 1), FontSize = 10, Focusable = false, IsEnabled = CanControl && i < queue.Length - 1 };
            downBtn.Classes.Add("flat");
            downBtn.Click += (_, _) => MovePlaylistItem(idx, idx + 1);
            var rmBtn = new Button { Content = "✕", Padding = new Thickness(4, 1), FontSize = 10, Focusable = false, IsEnabled = CanControl };
            rmBtn.Classes.Add("flat");
            rmBtn.Click += (_, _) => RemovePlaylistItem(idx);
            actions.Children.Add(upBtn);
            actions.Children.Add(downBtn);
            actions.Children.Add(rmBtn);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
            grid.Children.Add(textStack);
            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            var rowBorder = new Border
            {
                Background = isCurrent ? currentEpisodeBrush : episodeBrush,
                BorderBrush = isCurrent ? currentEpisodeBorderBrush : episodeBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 4),
                Tag = idx,
                Child = grid
            };
            if (Group)
                ToolTip.SetTip(rowBorder, string.Join("\n", members.Where(m => m.PeerId != selfId)
                    .Select(m => $"{m.Name} · {(HasEpisode(m, idx) ? "Ready" : "Missing")}")));

            // Pointer drag-reorder support.
            rowBorder.PointerPressed += (_, e) =>
            {
                if (CanControl && e.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed && e.Source == rowBorder)
                    dragPlaylistFromIndex = idx;
            };
            rowBorder.PointerReleased += (_, _) =>
            {
                if (dragPlaylistFromIndex >= 0 && dragPlaylistFromIndex != idx && CanControl)
                    MovePlaylistItem(dragPlaylistFromIndex, idx);
                dragPlaylistFromIndex = -1;
            };

            PlaylistRows.Children.Add(rowBorder);
        }
    }
}
