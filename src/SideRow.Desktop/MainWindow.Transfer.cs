using SideRow.Desktop.Localization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record TransferStatus(string State = "idle", string Detail = "", string Id = "",
        string Title = "", bool Sender = false, int Subs = 0, long Total = 0, long Done = 0,
        long Speed = 0, string Route = "", bool CanRelay = false, string[]? Files = null, int Threshold = 0,int Count=0,int Current=-1,int EpisodePercent=0,int Downloads=0,long? RelayBytes=null,string VideoHash="",
        bool SubOnly = false, string FromPeerId = "", string Reason = "", string File = "", string[]? Partials = null);

    private TransferStatus transfer = new();
    private bool enablingEarly;
    private bool subtitleTransferActive;
    private double? savedTransferScrollY;
    // The download to delete as soon as the engine has stopped it.
    private string deletePartialOf = "";

    private bool CanShareSubtitle =>
        epoch != "" && !subtitleTransferActive && !operations.Busy && !replacing &&
        embedQueue == null && transfer.State is "idle" or "sent" or "received" &&
        (!host || guests.Count > 0);

    private void SetupSubtitleSharing()
    {
        ShareSubtitleButton.Click += async (_, _) => { await ShareSubtitleAsync(pickFile: false); RestoreFocus(); };
        ShareSubMenu.Click += async (_, _) => await ShareSubtitleAsync(pickFile: false);
        ShareSubFileMenu.Click += async (_, _) => await ShareSubtitleAsync(pickFile: true);
        UpdateShareSubtitleUi();
    }

    private void UpdateShareSubtitleUi()
    {
        var connected = InRoom;
        var allowed = CanShareSubtitle;
        ShareSubtitleButton.IsVisible = connected;
        ShareSubtitleButton.IsEnabled = allowed;
        ShareSubMenu.IsEnabled = allowed;
        ShareSubFileMenu.IsEnabled = allowed;
        RoomActionRow.IsVisible = connected && (ReadyCheckButton.IsVisible || ShareSubtitleButton.IsVisible);
    }

    private async Task ShareSubtitleAsync(bool pickFile)
    {
        if (!CanShareSubtitle)
        {
            Notice(T("errors.shareSubtitleBusy"));
            return;
        }

        string? filePath = null;
        if (!pickFile)
        {
            filePath = sidecars.LastOrDefault(p => File.Exists(p) && SubtitleShare.IsAllowedExtension(p));
        }

        if (string.IsNullOrEmpty(filePath))
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = T("menu.shareSubtitleFile"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(T("mediaInfo.subtitles"))
                {
                    Patterns = SubtitleShare.AllowedExtensions.Select(ext => "*" + ext).ToArray()
                }]
            });
            filePath = picked.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrEmpty(filePath) || closed) return;
        }

        SendSubtitleFile(filePath, excludePeerId: null);
    }

    private void SendSubtitleFile(string filePath, string? excludePeerId)
    {
        if (peer == null || epoch == "") return;
        if (!SubtitleShare.TryValidateFileForSend(filePath, out var error))
        {
            if (!string.IsNullOrEmpty(error)) Notice(error);
            return;
        }

        var rawName = Path.GetFileName(filePath);
        if (!SubtitleShare.TrySanitizeFileName(rawName, out var shareName))
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            shareName = "shared" + (SubtitleShare.IsAllowedExtension(ext) ? ext : ".srt");
        }

        string[]? targets = null;
        if (host && excludePeerId != null)
        {
            targets = guests.Keys.Where(id => id != excludePeerId).ToArray();
            if (targets.Length == 0) return;
        }

        subtitleTransferActive = true;
        UpdateShareSubtitleUi();
        peer.Send(new
        {
            op = "transfer",
            action = "offer",
            subOnly = true,
            paths = new[] { TimedSubtitle(filePath) },
            names = new[] { shareName },
            targets,
            cap = UploadLimit.Value ?? 0,
            capMbps = prefs.UploadLimitMbps
        });
        if (excludePeerId == null)
            Notice(T("room.sharingSubtitle", ("name", shareName)));
    }

    private void HandleSubtitleTransfer(TransferStatus next)
    {
        switch (next.State)
        {
            case "incoming":
                if (!SubtitleShare.TrySanitizeFileName(next.Title, out _) || !SubtitleShare.IsValidSize(next.Total))
                {
                    peer?.Send(new { op = "transfer", action = "cancel", peerId = next.FromPeerId });
                    Notice(T("errors.rejectedSubtitle"));
                    return;
                }
                var subDir = SubtitleShare.GetReceivedSubtitlesDirectory(testStorage ?? ToolPlatform.DataRoot);
                try
                {
                    Directory.CreateDirectory(subDir);
                }
                catch (Exception)
                {
                    peer?.Send(new { op = "transfer", action = "cancel", peerId = next.FromPeerId });
                    Notice(T("errors.sharedSubtitleSave"));
                    return;
                }
                subtitleTransferActive = true;
                UpdateShareSubtitleUi();
                peer?.Send(new
                {
                    op = "transfer",
                    action = "save",
                    peerId = next.FromPeerId,
                    directory = subDir,
                    id = next.Id,
                    include = false,
                    threshold = 0
                });
                break;

            case "sent":
                subtitleTransferActive = false;
                UpdateShareSubtitleUi();
                Notice(T("room.sharedSubtitle"));
                break;

            case "received":
                subtitleTransferActive = false;
                UpdateShareSubtitleUi();
                var dir = SubtitleShare.GetReceivedSubtitlesDirectory(testStorage ?? ToolPlatform.DataRoot);
                var receivedFile = next.Files?.FirstOrDefault();
                if (!SubtitleShare.TryValidateReceivedFile(receivedFile, dir, out var safePath))
                {
                    Notice(T("errors.subtitleValidationFailed"));
                    return;
                }
                var senderName = members.FirstOrDefault(m => m.PeerId == next.FromPeerId)?.Name
                    ?? T(host ? "room.guest" : "room.host");
                if (loaded && !closed)
                {
                    if (!sidecars.Contains(safePath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                    {
                        if (player.AddSlave(LibVLCSharp.Shared.MediaSlaveType.Subtitle, new Uri(PlaybackPath(safePath)).AbsoluteUri, true))
                        {
                            chooseSubs = false;
                            sidecars.Add(safePath);
                            Notice(T("room.loadedSubtitleFrom", ("name", senderName)));
                        }
                        else
                        {
                            Notice(T("errors.sharedSubtitleSave"));
                        }
                    }
                    else
                    {
                        Notice(T("room.loadedSubtitleFrom", ("name", senderName)));
                    }
                }
                else
                {
                    Notice(T("room.receivedSubtitleFrom", ("name", senderName)));
                }
                if (host && guests.Count > 1 && !string.IsNullOrEmpty(next.FromPeerId))
                    SendSubtitleFile(safePath, excludePeerId: next.FromPeerId);
                break;

            case "idle":
                subtitleTransferActive = false;
                UpdateShareSubtitleUi();
                if (!string.IsNullOrWhiteSpace(next.Detail))
                    Notice(next.Detail);
                break;

            default:
                subtitleTransferActive = true;
                UpdateShareSubtitleUi();
                break;
        }
    }

    private void SetupTransfers()
    {
        SetupTransferSection();
        DownloadButton.Click += async (_, _) =>
        {
            var id = transfer.Id;
            var target = peer;
            try
            {
                if (Directory.Exists(prefs.Folder))
                {
                    var root = DownloadOrganizer.EnsureManagedRoot(prefs.Folder);
                    RegisterDownloadRoot(root, setAsDefault: false);
                    SaveMovie(root);
                    return;
                }
                await PickDownloadDestinationAsync(target, id);
            }
            catch (Exception) { TransferInfo.Text = T("prefs.pickFolderFailed"); }
        };
        ChangeFolderButton.Click += async (_, _) =>
        {
            try { await PickDownloadDestinationAsync(peer, transfer.Id); }
            catch (Exception) { TransferInfo.Text = T("prefs.pickFolderFailed"); }
        };
        CancelTransferButton.Click += (_, _) =>
        {
            if(embedQueue!=null && transfer.State=="preparing" && transfer.Id=="")
            {
                peer?.Send(new {op="transfer",action="cancel"});
                ShowTransfer(new("idle",T("transfer.preparationCancelled")));
            }
            else if (transfer.State == "received") ShowTransfer(new());
            else peer?.Send(new { op="transfer", action="cancel" });
        };
        DeletePartialButton.Click += async (_, _) => await AskToDeletePartial();
        PauseTransferButton.Click += (_, _) => peer?.Send(new
            {op="transfer",action="pause",paused=transfer.State!="paused"});
        UploadLimit.ValueChanged += (_, _) =>
        {
            if (transfer.Sender && prefs.UploadLimitMbps == 0) peer?.Send(new {op="transfer",action="limit",cap=UploadLimit.Value??0});
        };
        RelayButton.Click += (_, _) =>
        {
            if (transfer.CanRelay) peer?.Send(new {op="transfer",action="relay",id=transfer.Id});
        };
        AlwaysRelayButton.Click += (_, _) =>
        {
            if (transfer.CanRelay) SaveSettings(prefs with {AutoAllowRelayTransfers=true});
        };
        OpenTransferButton.Click += async (_, _) => await OpenDownload();
        EnableEarlyButton.Click += (_, _) =>
        {
            if (!transfer.Sender && transfer.State=="moving" && requestedThreshold==0)
            {
                enablingEarly=true;
                EarlyStart.IsChecked=true;
                peer?.Send(new {op="transfer", action="early", id=transfer.Id,threshold=Math.Min(99,prefs.Threshold)});
            }
        };
        StartMovieButton.Click += (_, _) =>
        {
            if (CanStartMovie) Intent("play");
        };
    }

    private bool CanDeletePartial => !transfer.Sender &&
        (transfer.State is "moving" or "paused" or "checking" or "waiting" || transfer is { State: "idle", Partials.Length: > 0 });

    private async Task AskToDeletePartial()
    {
        var id = transfer.Id;
        if (!CanDeletePartial || !await ConfirmWindow.AskAsync(this, new(T("transfer.deletePartialQuestion"),
            T("transfer.deletePartialBody"), T("transfer.deletePartial")))) return;
        // The download may have finished or changed while the question was open.
        if (closed || transfer.Id != id || !CanDeletePartial) return;
        if (transfer.State == "idle") await DeletePartial(transfer.Partials!);
        else
        {
            deletePartialOf = id;
            peer?.Send(new { op = "transfer", action = "cancel", peerId = transfer.FromPeerId });
        }
    }

    private async Task DeletePartial(string[] files)
    {
        var shown = transfer;
        DeletePartialButton.IsEnabled = false;
        var result = await PartialDownloads.DeleteAsync(files);
        if (closed) return;
        DeletePartialButton.IsEnabled = true;
        if (transfer == shown)
        {
            transfer = transfer with { Partials = files.Where(File.Exists).ToArray() };
            DeletePartialButton.IsVisible = CanDeletePartial;
            TransferInfo.Text = result;
            TransferInfo.IsVisible = true;
        }
        else Notice(result);
    }

    private bool CanStartMovie => transfer.State is "moving" or "paused" &&
        ready && BothReady && !running && !holding && !holdRequested &&
        (transfer.Sender || preview?.Id == transfer.Id);

    private void UpdateEarlyNotice()
    {
        var active = transfer.State is "moving" or "paused";
        int threshold = transfer.Sender ? transfer.Threshold : requestedThreshold;
        bool early = threshold is >0 and <100;
        EnableEarlyButton.IsVisible = active && !transfer.Sender && requestedThreshold==0;
        EnableEarlyButton.IsEnabled = transfer.State=="moving";
        EnableEarlyButton.Content=T("transfer.enableEarlyStart", ("percent", Math.Min(99,prefs.Threshold)));
        EarlyNotice.IsVisible = active;
        StartMovieButton.IsVisible = active && early && !running;
        StartMovieButton.IsEnabled = CanStartMovie;
        EarlyHint.Text=!early?"":holding?T("player.buffering"):running?T("transfer.playingDuringDownload"):
            CanStartMovie?T("transfer.readyToPlay"):T("transfer.waitingThreshold", ("percent", threshold));
        EarlyHint.IsVisible=EarlyHint.Text!="";
    }

    private void ClearTransfers()
    {
        EndUpload();
        sentVideos.Clear();
        pendingPreview = null;
        TransferCard.IsVisible = TransferPanel.IsVisible = false;
        transfer = new();
        transferChoice = null;
        RefreshTransferContext();
    }

    private void OfferMovie()
    {
        if (IsSeries && !Flow(currentIndex).CanSend) return;
        if (!loaded || epoch == "" || movie.Length == 0)
        {
            TransferInfo.Text = T("transfer.connectFirst");
            return;
        }
        _=StartUpload([movie],0,false,prefs.PreferredOnly,host && Group?guests.Where(x=>!Matched(x.Value)).Select(x=>x.Key).ToArray():null);
    }

    private void RegisterDownloadRoot(string managedRoot, bool setAsDefault)
    {
        var updatedRoots = DownloadOrganizer.MergeRoot(prefs.DownloadRoots, managedRoot);
        var updated = setAsDefault
            ? prefs with { Folder = managedRoot, DownloadRoots = updatedRoots }
            : prefs with { DownloadRoots = updatedRoots };
        if (setAsDefault || !Enumerable.SequenceEqual(prefs.DownloadRoots ?? [], updatedRoots))
            SaveSettings(updated);
    }

    private async Task PickDownloadDestinationAsync(RoomPeer? target, string id)
    {
        var initial = Directory.Exists(prefs.Folder)
            ? prefs.Folder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var dialog = new DownloadDestinationDialog(
            transfer.Title,
            Bytes(transfer.Total),
            transfer.Count > 0,
            initial,
            defaultChecked: string.IsNullOrWhiteSpace(prefs.Folder));
        if (await dialog.ShowDialog<DownloadDestinationResult?>(this) is not { } result)
            return;
        if (closed || peer != target || id != transfer.Id) return;
        var managedRoot = DownloadOrganizer.EnsureManagedRoot(result.ChosenPath);
        RegisterDownloadRoot(managedRoot, result.SetAsDefault);
        SaveMovie(managedRoot);
    }

    private void SaveMovie(string directory)
    {
        if (transfer.State == "incoming" && epoch.Length > 0)
        {
            requestedThreshold = EarlyStart.IsChecked==true ? Math.Clamp((int)(EarlyPercent.Value??25),1,100) : 0;
            peer?.Send(new {op="transfer",action="save",directory,id=transfer.Id,include=IncludeSubs.IsChecked==true,
                threshold=requestedThreshold});
        }
    }

    private async Task OpenDownload()
    {
        var current = transfer;
        if (current.Files is not {Length:>0} paths) return;
        try
        {
            var files = new List<IStorageItem>();
            foreach (var file in paths)
                files.Add(await StorageProvider.TryGetFileFromPathAsync(file) ?? throw new FileNotFoundException());
            if (closed || transfer!=current) return;
            OpenFiles(files);
            ShowTransfer(new());
            RefreshTransferSection();
        }
        catch (Exception) { TransferInfo.Text = T("errors.savedFilesUnreadable"); }
    }

    private static string Bytes(long n) => n switch
    {
        >= 1073741824 => $"{n/1073741824d:0.00} GiB",
        >= 1048576 => $"{n/1048576d:0.0} MiB",
        >= 1024 => $"{n/1024d:0.0} KiB",
        _ => $"{n} B"
    };

    private void RefreshTransferContext()
    {
        bool allowSeries=!loaded || IsSeries;
        browser.AllowSeasonSelection=allowSeries;
        bool show=allowSeries && transfer.Count>0 && transfer.State is not ("idle" or "sent");
        SeasonStatus.IsVisible=show;
        SeasonStatus.Text=!show ? "" : transfer.Current>=0
            ? T("transfer.episodeOf",("number",transfer.Current+1),("total",transfer.Count))
            : transfer.Count==1 ? T("library.oneEpisode") : T("library.episodes",("count",transfer.Count));
        if (show && transfer.Current >= 0)
        {
            var index = Addition(transfer.Id, transfer.Current) is {} addition ?
                Array.IndexOf(queue, addition) : queueId == transfer.Id ? transfer.Current : -1;
            if ((uint)index < queue.Length)
                SeasonStatus.Text += $" · {Episode.Parse(queue[index].Name).Token} · {EpisodeStatus(index)}";
        }
    }

    private void ShowTransfer(TransferStatus next)
    {
        if (next.SubOnly)
        {
            HandleSubtitleTransfer(next);
            return;
        }
        var prevState = transfer.State;
        bool enteringPrep = prevState is "idle" or "sent" && next.State == "preparing" && next.Sender;
        bool leavingPrepToIdle = prevState is "preparing" or "offered" && next.State == "idle";
        bool offerHadFocus = OfferButton.IsFocused;
        bool cancelHadFocus = CancelTransferButton.IsFocused;
        if (enteringPrep)
            savedTransferScrollY = RoomInspectorScroll.Offset.Y;
        if (next.State=="incoming" && transfer.State!="incoming")
        {
            ShowInspector(0);
            RoomPanel.IsVisible = approvalId!="";
            requestedThreshold = 0;
        }
        if (next.Id != transfer.Id || next.State=="incoming") enablingEarly=false;
        if(next.State=="idle" && transfer.Count>0 && transfer.Id==queueId)
        {
            foreach(var entry in queue) entry.Early=null;
            if(transfer.State!="received" && transfer.State!="sent") queueId="";
        }
        if (next.State == "idle" && Addition(transfer.Id, 0) is {} cancelled)
        {
            cancelled.Early = null;
            nextBeat = 0;
        }
        if (next.State == "sent" && !Group) sentVideos.UnionWith(pendingVideos);
        if (next.State != "moving" && next.State != "paused") pendingPreview = null;
        if(next.State is "idle" or "sent" or "incoming") EndUpload();
        transfer=next;
        BandwidthTip.IsVisible=next.Downloads>=4;
        RefreshTransferContext();
        var state=next.State;
        if (enablingEarly && !next.Sender && next.Threshold is >0 and <100)
        {
            enablingEarly=false;
            requestedThreshold=next.Threshold;
        }
        EarlyOptions.IsVisible=state is "incoming" or "idle" or "sent";
        if (state=="idle" && preview != null && !previewComplete) EndPreview();
        if (state=="received" && next.Count==0 && preview?.Id==next.Id && next.Files is {Length:>0})
        {
            previewComplete=true;
            movie=next.Files[0];
            OfferButton.IsEnabled=true;
        }
        bool idle=state is "idle" or "sent", incoming=state=="incoming";
        OfferButton.IsVisible=idle && (!Group || host);
        OfferButton.IsEnabled=loaded && movie.Length>0;
        MakeProxyButton.IsVisible=idle && loaded && !string.IsNullOrEmpty(movie);
        DownloadButton.IsVisible=incoming;
        ChangeFolderButton.IsVisible=incoming && Directory.Exists(prefs.Folder);
        DownloadButton.Content=Directory.Exists(prefs.Folder)?T("transfer.saveHere"):T("transfer.saveTo");
        ToolTip.SetTip(DownloadButton,Directory.Exists(prefs.Folder)?DownloadOrganizer.ResolveManagedRoot(prefs.Folder):T("transfer.chooseDownloadDir"));
        PreferredSubs.IsVisible=idle;
        Options.IsVisible=idle || incoming || (next.Sender && !next.CanRelay);
        PauseTransferButton.IsVisible=state is "moving" or "paused";
        PauseTransferButton.Content=T(state=="paused"?"transfer.resume":"player.pause");
        CancelTransferButton.IsVisible=!idle;
        DeletePartialButton.IsVisible=CanDeletePartial;
        CancelTransferButton.Content=T(state switch {"received"=>"app.done","incoming"=>"room.decline",_=>"app.cancel"});
        RelayButton.IsVisible=AlwaysRelayButton.IsVisible=next.CanRelay && !prefs.AutoAllowRelayTransfers;
        RouteBadge.IsVisible=!idle && state!="received" && next.Route is "Direct" or "Relay" or "Direct + Relay";
        RouteLabel.Text=RouteName(next.Route);
        OpenTransferButton.IsVisible=state=="received" && next.Count==0 && preview?.Id!=next.Id;
        IncludeSubs.IsVisible=idle || (incoming && next.Subs>0);
        IncludeSubs.Content=incoming ? T("transfer.receiveSubs", ("count", next.Subs)) : T("transfer.includeSubs");
        UploadLimit.IsVisible=LimitLabel.IsVisible=idle || (next.Sender && !next.CanRelay);
        var pct=next.Total>0 ? 100d*next.Done/next.Total : 0;
        TransferProgress.IsIndeterminate=state is "preparing" or "checking" or "connecting";
        TransferProgress.Value=pct;
        TransferProgress.IsVisible=!idle && !incoming;
        var name=idle?MediaName:next.Title??"";
        TransferTitle.Text=string.IsNullOrEmpty(name)?(idle?T("transfer.openVideo"):T("transfer.preparing")):Display(name);
        ToolTip.SetTip(TransferTitle,name);
        ScopePanel.IsVisible=idle && IsSeries && queue.Length>1;
        if(idle) ScopeLabel();
        var eta=next.Speed>0 ? TimeSpan.FromSeconds(Math.Min(31536000,(next.Total-next.Done)/(double)next.Speed)) : TimeSpan.Zero;
        var estimate=next.Speed>0 ? T("transfer.speedLeft",("speed",Bytes(next.Speed)+"/s"),("time",$"{(int)eta.TotalHours:D2}:{eta.Minutes:D2}:{eta.Seconds:D2}")) : T("transfer.estimatingSpeed");
        var problem=EngineText.SourceProblem(next.Reason,next.File,next.Sender);
        TransferInfo.Text=problem!="" ? problem : next.CanRelay ?
            T("transfer.relayPrompt",("size",$"{Math.Max(0,next.RelayBytes ?? (next.Total-next.Done))/1048576d:0.##}")) :
            state=="moving" ? Loc.Instance.Mark($"{Bytes(next.Done)} · {pct:0.0}% · {estimate}") :
            incoming?Bytes(next.Total):state=="sent"?(Group?T("transfer.groupComplete"):T("transfer.complete")):EngineText.Translate(next.Detail);
        TransferInfo.IsVisible=!string.IsNullOrWhiteSpace(TransferInfo.Text);
        if (offerHadFocus && !OfferButton.IsVisible)
        {
            if (CancelTransferButton.IsVisible && CancelTransferButton.IsEnabled) CancelTransferButton.Focus();
            else RestoreFocus();
        }
        else if (cancelHadFocus && !CancelTransferButton.IsVisible)
        {
            if (OfferButton.IsVisible && OfferButton.IsEnabled) OfferButton.Focus();
            else RestoreFocus();
        }
        if (leavingPrepToIdle && savedTransferScrollY is double targetY)
        {
            savedTransferScrollY = null;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!closed)
                {
                    var maxY = Math.Max(0, RoomInspectorScroll.Extent.Height - RoomInspectorScroll.Viewport.Height);
                    RoomInspectorScroll.Offset = new Avalonia.Vector(RoomInspectorScroll.Offset.X, Math.Min(targetY, maxY));
                }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        else if (next.State is "moving" or "received" or "sent" or "incoming")
        {
            savedTransferScrollY = null;
        }
        UpdateEarlyNotice();
        UpdateShareSubtitleUi();
        RefreshTransferSection();
        if (state=="idle" && prevState is not ("idle" or "received"))
        {
            // The section folds when nothing is running, which would hide why it stopped.
            if (problem!="" || next.Partials is {Length:>0}) OpenTransferSection();
            if (problem!="") Notice(problem);
            if (next.Id==deletePartialOf && next.Partials is {Length:>0} files) _=DeletePartial(files);
            deletePartialOf="";
        }
    }
}
