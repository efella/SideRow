using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private RoomPeer? peer;
    private TimelineSync clock = new();
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool host, ready, running, correction, hashFailed, roomLocal, roomLocked, timelineOnly, syncingRoomOptions;
    private string epoch = "", identity = "", remoteHash = "", path = "", movie = "";
    private string activeShortCode = "", directInviteCode = "", dhtStatus = "";
    private string securityAlertKind = "";
    private int securityAlertSeconds;
    private readonly List<string> sidecars = [];
    private long outSeq, inSeq, revision, remoteDuration, lastHeard, nextPing, nextBeat, settle, correctingSince;
    private double baseRate = 1;
    private long sampleTime = -1, sampleAt, lastCorrection, lastProgress;
    private long mediaPosition;
    private int driftDirection;
    private long pausedSeekTarget=-1, pausedSeekBias;
    private bool stalled;
    private Frame? scheduled;
    private CancellationTokenSource? hashing;
    private string Role => host ? "host" : "guest";

    void UpdateRoomPill()=>RoomButton.Classes.Set("active",Inspector.IsVisible && Pages.SelectedIndex==0);

    private void SetupRooms()
    {
        RoomHelp.Text="";
        SetupTransfers();
        SetupMatching();
        SetupRoomChat();
        SetupReadyCheck();
        SetupSubtitleSharing();
        RoomButton.Click += (_, _) => {if(Inspector.IsVisible && Pages.SelectedIndex==0) ToggleInspector(); else ShowInspector(0);};
        LandingRoom.Click+=(_,_)=>ShowInspector(0);
        Pages.SelectionChanged+=(_,_)=>UpdateRoomPill();
        CreateRoomButton.Click += (_, _) => StartRoom(true);
        JoinRoomButton.Click += (_, _) => StartRoom(false);
        AutoPortButton.Click += (_, _) => StartRoom(true, overrideAutoPort: true);
        LeaveRoomButton.Click += (_, _) => { AutoPortButton.IsVisible = false; LeaveRoom("Room closed."); };
        AcceptButton.Click += (_, _) => Decide("accept");
        DeclineButton.Click+=(_,_)=>Decide("decline");
        Permissions.Click+=(_,_)=>{
            if(host && peer!=null) peer.Send(new {op="permissions",hostOnly=Permissions.IsChecked==true});
        };
        KnockToJoinToggle.Click += (_, _) =>
        {
            if (syncingRoomOptions) return;
            var knock = KnockToJoinToggle.IsChecked == true;
            SaveSettings(prefs with { KnockToJoin = knock });
            if (host && peer != null) peer.SetSecurity(knockToJoin: knock);
        };
        TimelineOnlyToggle.Click += (_, _) =>
        {
            if (syncingRoomOptions) return;
            var enabled = TimelineOnlyToggle.IsChecked == true;
            timelineOnly = enabled;
            SaveSettings(prefs with { TimelineOnly = enabled });
            if (host && peer != null) peer.SetTimelineOnly(enabled);
            TimelineOnlyBadge.IsVisible = enabled;
            nextBeat = 0;
        };
        RotateCodeButton.Click += (_, _) =>
        {
            if (!host || peer == null) return;
            peer.RotateCode();
            Notice(Localization.Loc.Instance["room.codeRotated"]);
        };
        LockRoomButton.Click += (_, _) =>
        {
            if (!host || peer == null) return;
            roomLocked = !roomLocked;
            peer.SetSecurity(roomLocked: roomLocked);
            RefreshSecurityControlsUi();
            var L = Localization.Loc.Instance;
            Notice(roomLocked ? L["room.roomLockedNotice"] : L["room.roomUnlockedNotice"]);
        };
        CopyDirectCodeButton.Click += async (_, _) =>
        {
            if (Clipboard == null || string.IsNullOrEmpty(directInviteCode)) return;
            try
            {
                await Clipboard.SetTextAsync(directInviteCode);
                RoomHelp.Text = Localization.Loc.Instance["room.directCodeCopied"];
            }
            catch { RoomHelp.Text = "Select the code and copy it manually."; }
        };
        SetupRoomPresets();
        SyncRoomOptionsUi();
        SyncButton.Click += (_, _) => Intent("sync");
        CopyInviteButton.Click += async (_, _) =>
        {
            if (Clipboard == null || string.IsNullOrEmpty(InviteBox.Text)) return;
            try
            {
                await Clipboard.SetTextAsync(InviteBox.Text);
                RoomHelp.Text = "Invite copied · share privately";
            }
            catch { RoomHelp.Text = "Select the code and copy it manually."; }
        };
        pulse.Tick += (_, _) => Pulse();
    }

    private void SyncRoomOptionsUi()
    {
        syncingRoomOptions = true;
        KnockToJoinToggle.IsChecked = prefs.KnockToJoin;
        TimelineOnlyToggle.IsChecked = peer != null ? timelineOnly : prefs.TimelineOnly;
        TimelineOnlyToggle.IsEnabled = peer == null || host;
        TimelineOnlyBadge.IsVisible = peer != null && timelineOnly;
        syncingRoomOptions = false;
    }

    private void RefreshDhtStatusText()
    {
        if (peer == null || !host)
        {
            DhtStatusText.IsVisible = false;
            DhtStatusText.Text = "";
            return;
        }
        var L = Localization.Loc.Instance;
        DhtStatusText.Text = dhtStatus switch
        {
            "publishing" => L["room.dhtPublishing"],
            "published" => L["room.dhtPublished"],
            "unavailable" => L["room.dhtUnavailable"],
            _ => ""
        };
        DhtStatusText.Foreground = dhtStatus switch
        {
            "published" => Avalonia.Media.Brushes.MediumSeaGreen,
            "unavailable" => Avalonia.Media.Brushes.Goldenrod,
            _ => Avalonia.Media.Brushes.LightGray
        };
        DhtStatusText.IsVisible = !string.IsNullOrEmpty(DhtStatusText.Text);
    }

    private void RefreshSecurityControlsUi()
    {
        var hosting = peer != null && host;
        RotateCodeButton.IsVisible = hosting;
        LockRoomButton.IsVisible = hosting;
        DirectFallbackExpander.IsVisible = hosting && !roomLocal && !string.IsNullOrEmpty(directInviteCode);
        var L = Localization.Loc.Instance;
        LockRoomButton.Content = roomLocked ? L["room.unlockRoom"] : L["room.lockRoom"];
        if (string.IsNullOrEmpty(securityAlertKind))
        {
            SecurityAlertBanner.IsVisible = false;
            SecurityAlertText.Text = "";
        }
        else
        {
            SecurityAlertText.Text = securityAlertKind switch
            {
                "circuitBreaker" => L.Format("room.alertCircuitBreaker", ("seconds", securityAlertSeconds)),
                "peerBanned" => L["room.alertPeerBanned"],
                _ => ""
            };
            SecurityAlertBanner.IsVisible = !string.IsNullOrEmpty(SecurityAlertText.Text);
        }
    }

    private bool syncingPresets;
    private void SetupRoomPresets()
    {
        RefreshRoomPresetPicker();
        RoomPresetPicker.SelectionChanged += (_, _) =>
        {
            if (syncingPresets || RoomPresetPicker.SelectedIndex <= 0)
            {
                DeletePresetButton.IsEnabled = false;
                return;
            }
            var presetIdx = RoomPresetPicker.SelectedIndex - 1;
            var presets = prefs.RoomPresets ?? [];
            if ((uint)presetIdx >= presets.Length)
            {
                DeletePresetButton.IsEnabled = false;
                return;
            }
            var preset = presets[presetIdx];
            DeletePresetButton.IsEnabled = true;
            var updated = PreferencesStore.ApplyRoomPreset(prefs, preset);
            SaveSettings(updated);
            ApplyOptions();
            timelineOnly = updated.TimelineOnly;
            SyncRoomOptionsUi();
            if (host && peer != null)
            {
                peer.Send(new { op = "permissions", hostOnly = updated.HostOnly, timelineOnly = updated.TimelineOnly });
                peer.SetSecurity(knockToJoin: updated.KnockToJoin);
                peer.SetUploadLimitMbps(updated.UploadLimitMbps);
            }
            Notice(Localization.Loc.Instance.Format("room.presetApplied", ("name", preset.Name)));
        };
        SavePresetButton.Click += (_, _) =>
        {
            PresetNameBox.Text = "";
            PresetNameRow.IsVisible = true;
            PresetNameBox.Focus();
        };
        CancelPresetSaveButton.Click += (_, _) =>
        {
            PresetNameRow.IsVisible = false;
            PresetNameBox.Text = "";
        };
        ConfirmPresetSaveButton.Click += (_, _) =>
        {
            var name = RoomPresetStore.SanitizeName(PresetNameBox.Text);
            if (name.Length == 0)
            {
                PresetNameBox.Focus();
                return;
            }
            var preset = new RoomPreset(
                Id: Guid.NewGuid().ToString("N")[..12],
                Name: name,
                HostOnly: host ? hostOnly : prefs.HostOnly,
                KnockToJoin: KnockToJoinToggle.IsChecked == true,
                TimelineOnly: TimelineOnlyToggle.IsChecked == true,
                UploadLimitMbps: prefs.UploadLimitMbps,
                ShowFloatingReactions: prefs.ShowFloatingReactions);
            SaveSettings(PreferencesStore.UpsertRoomPreset(prefs, preset));
            PresetNameRow.IsVisible = false;
            PresetNameBox.Text = "";
            RefreshRoomPresetPicker(selectName: name);
            Notice(Localization.Loc.Instance.Format("room.presetSaved", ("name", name)));
        };
        DeletePresetButton.Click += (_, _) =>
        {
            var presetIdx = RoomPresetPicker.SelectedIndex - 1;
            var presets = prefs.RoomPresets ?? [];
            if ((uint)presetIdx >= presets.Length) return;
            var target = presets[presetIdx];
            SaveSettings(PreferencesStore.DeleteRoomPreset(prefs, target.Id));
            RefreshRoomPresetPicker();
            Notice(Localization.Loc.Instance.Format("room.presetDeleted", ("name", target.Name)));
        };
    }

    private void RefreshRoomPresetPicker(string? selectName = null)
    {
        syncingPresets = true;
        var presets = prefs.RoomPresets ?? [];
        var items = new List<string>(presets.Length + 1) { Localization.Loc.Instance["room.presetsPlaceholder"] };
        foreach (var p in presets) items.Add(p.Name);
        RoomPresetPicker.ItemsSource = items;
        var selectIdx = 0;
        if (!string.IsNullOrEmpty(selectName))
        {
            var found = Array.FindIndex(presets, p => string.Equals(p.Name, selectName, StringComparison.OrdinalIgnoreCase));
            if (found >= 0) selectIdx = found + 1;
        }
        RoomPresetPicker.SelectedIndex = selectIdx;
        DeletePresetButton.IsEnabled = selectIdx > 0;
        syncingPresets = false;
    }

    private void StartRoom(bool hosting, bool local = false, bool overrideAutoPort = false, string? overrideCode = null)
    {
        if (peer != null) return;
        AutoPortButton.IsVisible = false;
        var code = (overrideCode ?? InviteBox.Text)?.Trim() ?? "";
        DiscordValidatedInvite? parsedInvite = null;
        if (!hosting)
        {
            if (DiscordInviteCodec.TryNormalizeShortCode(code, out var formattedShort, out _))
            {
                code = formattedShort;
            }
            else
            {
                var validPrefix =
                    code.StartsWith(DiscordInviteCodec.Sr1Prefix, StringComparison.Ordinal) &&
                    code.Length <= DiscordInviteCodec.MaxFullLength;
                if (!validPrefix)
                { RoomHelp.Text = Localization.Loc.Instance["room.invalidCode"]; return; }
                DiscordInviteCodec.TryValidate(code, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out parsedInvite);
            }
        }
        if (!NetworkConfig.TryNormalizeRelayUrl(prefs.Relay, out var relay, out var relayError))
        { RoomHelp.Text = relayError; return; }
        if (hosting && !overrideAutoPort && !NetworkConfig.IsValidHostPort(prefs.HostUdpPort))
        { RoomHelp.Text = "Host UDP port must be 0 (automatic) or between 1024 and 65535."; return; }
        host = hosting;
        roomLocal = local;
        roomLocked = false;
        timelineOnly = hosting && prefs.TimelineOnly;
        activeShortCode = directInviteCode = dhtStatus = securityAlertKind = "";
        securityAlertSeconds = 0;
        DirectCodeBox.Text = "";
        PresetNameRow.IsVisible = false;
        try { peer = new RoomPeer(host, code, relay, local, prefs, Receive, overrideAutoPort); }
        catch (Exception) { roomLocal = false; RoomHelp.Text = "Unable to start networking. Keep the peer folder beside the app."; return; }
        ClearDiscordRoomState();
        if (!hosting && parsedInvite != null)
            SetDiscordGuestRoom(parsedInvite.RoomId);
        RoomStatus.Text = hosting ? "Creating room…" : "Joining…";
        RoomHelp.Text = "Connecting securely…";
        InviteBox.Text = "";
        InviteBox.IsReadOnly = LeaveRoomButton.IsVisible = true;
        CreateRoomButton.IsVisible = JoinRoomButton.IsVisible = RoomOptionsPanel.IsVisible = false;
        RefreshDhtStatusText();
        RefreshSecurityControlsUi();
        SyncRoomOptionsUi();
        UpdateLibraryButtonVisibility();
        PauseRoom();
        Identify();
        pulse.Start();
        NotifyDiscordPresence(immediate: true);
    }

    private void LeaveRoom(string message)
    {
        if (peer == null) return;
        pulse.Stop();
        if(preview!=null) EndPreview();
        PauseRoom();
        hashing?.Cancel();
        peer.Dispose();
        peer = null;
        roomLocal = false;
        roomLocked = false;
        timelineOnly = false;
        activeShortCode = directInviteCode = dhtStatus = securityAlertKind = "";
        securityAlertSeconds = 0;
        DirectCodeBox.Text = "";
        PresetNameRow.IsVisible = false;
        ClearDiscordRoomState();
        guests.Clear(); members=[]; selfId=approvalId="";hostOnly=false;
        Participants.IsVisible=DeclineButton.IsVisible=BandwidthTip.IsVisible=false;
        RefreshDhtStatusText();
        RefreshSecurityControlsUi();
        SyncRoomOptionsUi();
        OptionsLabel();
        ResetMatch();
        ResetNext(preserveDismissal:true);
        if(queueId!="") { queue=[]; queueId=""; currentIndex=-1; customPlaylist=false; }
        ClearTransfers();
        EnableTransport();
        resumeReplacement="";
        pauseAck?.TrySetResult(false);
        epoch = remoteHash = identity = "";
        ClearRoomChat();
        StopReactions();
        reactionRateLimiter.Clear();
        prefetchedNextHash = "";
        playlistRevision = 0;
        pendingRemoteUrl = null;
        RefreshPlaylistUi();
        RefreshReactionStripVisibility();
        ResetReadyCheckState(broadcastCancel: false);
        subtitleTransferActive = false;
        manualOffsetExpanded = false;
        UpdateShareSubtitleUi();
        RoomStatus.IsVisible=true;
        RoomStatus.Text = "Private room";
        InviteBox.Text = "";
        InviteBox.IsReadOnly = LeaveRoomButton.IsVisible =
            CopyInviteButton.IsVisible = AcceptButton.IsVisible = false;
        CreateRoomButton.IsVisible = JoinRoomButton.IsVisible = RoomOptionsPanel.IsVisible = true;
        UpdateLibraryButtonVisibility();
        RoomHelp.Text = message;
        RoomPanel.IsVisible = true;
        ShowInspector(0);
        Banner("");
        NotifyDiscordPresence(immediate: true);
    }

    private bool finishingEpisode;

    private void PauseRoom(bool finishCurrent = false, bool notifyGroup = true)
    {
        // Keep matched viewers paused if another participant changes media.
        if(notifyGroup && host && Group && running && epoch!="" && loaded && !closed && Duration>0)
        {
            revision++;
            Send(Snapshot("state") with { Playing=false,Action="waiting" });
        }
        holding=holdRequested=false;
        foreach(var g in guests.Values) g.Buffering=false;
        driftMs=null;
        activeCatchUpRate = 1.0;
        ready = running = correction = SyncButton.IsVisible = false;
        Speed.IsEnabled = false;
        scheduled = null;
        stalled = false;
        if (!loaded || closed) return;
        finishingEpisode = finishCurrent;
        if (!finishCurrent && player.IsPlaying) player.SetPause(true);
        player.SetRate((float)baseRate);
        NotifyDiscordPresence();
    }

    private async void Identify()
    {
        hashing?.Cancel();
        if (peer == null) { if(loaded && movie!="") IndexLibrary([movie]); return; }
        PauseRoom();
        hashFailed = false;
        identity = "";
        Send(new("media"));
        nextBeat = 0;
        if (!loaded || movie == "") return;
        using var cts = new CancellationTokenSource();
        hashing = cts;
        try
        {
            var hash = await MediaIdentity.ComputeAsync(movie, cts.Token);
            if (!cts.IsCancellationRequested) { identity = hash; nextBeat = 0; }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!cts.IsCancellationRequested) hashFailed = true; }
        finally { if (hashing == cts) hashing = null; }
    }

    private void Receive(string name, JsonElement value)
    {
        if (closed || peer == null) return;
        string text = value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        switch (name)
        {
            case "error":
                ShowAction("offline");
                LeaveRoom(text);
                break;
            case "portInUse":
                AutoPortButton.IsVisible = true;
                break;
            case "invite":
                directInviteCode = text;
                DirectCodeBox.Text = text;
                if (roomLocal || string.IsNullOrEmpty(activeShortCode))
                {
                    InviteBox.Text = text;
                    CopyInviteButton.IsVisible = true;
                }
                RefreshSecurityControlsUi();
                if (epoch == "")
                {
                    RoomStatus.Text = "Waiting for guests";
                    RoomHelp.Text = roomLocal ? "Private invite · expires in 10 min" : Localization.Loc.Instance["room.shortCodeShareHint"];
                }
                OnDiscordRoomInvite(text);
                break;
            case "shortCode":
                activeShortCode = text;
                if (!roomLocal && !string.IsNullOrEmpty(text))
                {
                    InviteBox.Text = text;
                    CopyInviteButton.IsVisible = true;
                    CopyInviteButton.Content = Localization.Loc.Instance["room.copyCode"];
                }
                RefreshSecurityControlsUi();
                break;
            case "dhtStatus":
                dhtStatus = text;
                RefreshDhtStatusText();
                break;
            case "resolving":
                RoomStatus.Text = Localization.Loc.Instance["room.resolvingCode"];
                RoomHelp.Text = Localization.Loc.Instance["room.resolvingCodeHint"];
                break;
            case "security":
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("kind", out var kindEl))
                {
                    securityAlertKind = kindEl.GetString() ?? "";
                    securityAlertSeconds = value.TryGetProperty("cooldownSeconds", out var secEl) && secEl.TryGetInt32(out var secs) ? secs : 120;
                    RefreshSecurityControlsUi();
                    if (!string.IsNullOrEmpty(SecurityAlertText.Text)) Notice(SecurityAlertText.Text);
                }
                break;
            case "securityState":
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("roomLocked", out var lockEl))
                {
                    roomLocked = lockEl.GetBoolean();
                    RefreshSecurityControlsUi();
                }
                break;
            case "offline": RoomHelp.Text = "Relay unavailable. Direct connections may still work. Check your network."; break;
            case "waiting": RoomHelp.Text = "Waiting for host approval. Your joining ID is " + text; break;
            case "self": selfId=text;break;
            case "approval":
                approvalId=value.GetProperty("peerId").GetString()!;
                approvalName=value.GetProperty("name").GetString()!;
                break;
            case "roster": ShowMembers(value);break;
            case "playlist":
                if (RoomPlaylistManager.FromJsonElement(value) is { } pl) ApplyRemotePlaylist(pl);
                break;
            case "roomUrl":
                ApplyRemoteRoomUrl(value);
                break;
            case "kicked": LeaveRoom("The host removed you from the room.");break;
            case "left": Depart(text);break;
            case "quiesced": drained?.TrySetResult(true);break;
            case "consumers": embedQueue?.SetConsumers(value.Deserialize<string[]>()!);break;
            case "releaseConsumer": embedQueue?.ReleaseConsumer(text);break;
            case "joined":
                if(host)
                {
                    var id=value.GetProperty("peerId").GetString()!;
                    guests[id]=new Guest{Clock=guests.Count==0?clock:new(),Admitted=!ready};
                    SendSnapshot(id);
                    nextBeat=nextPing=0;
                }
                break;
            case "request":
                ShowInspector(0);
                RoomPanel.IsVisible = AcceptButton.IsVisible = DeclineButton.IsVisible = true;
                RoomHelp.Text = $"Confirm {approvalName}’s joining ID · {text}";
                break;
            case "dismiss": approvalId=""; DeclineButton.IsVisible=AcceptButton.IsVisible=false; RoomPanel.IsVisible=epoch==""; break;
            case "connected":
                AutoPortButton.IsVisible = false;
                TransferButton.IsVisible = true;
                TransferPanel.IsVisible=true;
                ShowTransfer(transfer);
                PauseRoom();
                epoch = text;
                ForgetRemote();
                inSeq = outSeq = revision = nextBeat = nextPing = 0;
                remoteHash = "";
                path = "Connected";
                clock = new();
                lastHeard = Now;
                CopyInviteButton.IsVisible=host;
                RoomChatPanel.IsVisible = true;
                UpdateReadyCheckUi();
                UpdateShareSubtitleUi();
                RefreshChatOverlay();
                RefreshPlaylistUi();
                RefreshReactionStripVisibility();
                RefreshSecurityControlsUi();
                RefreshDhtStatusText();
                SyncRoomOptionsUi();
                OptionsLabel();
                if (host && HasPlaylist) BroadcastPlaylistIfHost();
                if(approvalId=="") {RoomPanel.IsVisible=false;RoomHelp.Text="";}
                if (useHistory) RefreshLibrary();
                NotifyDiscordPresence();
                break;
            case "saved":
                if(settingsEnabled && PlatformFiles.Supported)
                {
                    try {storage.Register(value.GetProperty("files")[0].GetString()!,value.GetProperty("created").Deserialize<ReceivedStorage.Created[]>(JsonSerializerOptions.Web)!);}
                    catch(Exception) {Notice("Saved files could not be registered for cleanup.");}
                }
                if (useHistory) RefreshLibrary();
                break;
            case "manifest":
                _=AssociateManifest(value.GetProperty("source").GetString()!,value.GetProperty("hash").GetString()!);
                break;
            case "prepareEpisode": _=PrepareEpisode(value.GetProperty("id").GetString()!,value.GetProperty("index").GetInt32()); break;
            case "episodeManifest": EpisodeManifest(value); break;
            case "season": SetSeason(value.Deserialize<Plan>(JsonSerializerOptions.Web)!); break;
            case "episode": Delivered(value.Deserialize<Delivery>(JsonSerializerOptions.Web)!); break;
            case "preview":
                PreviewChanged(value.Deserialize<PreviewInfo>(JsonSerializerOptions.Web)!);
                break;
            case "transfer":
                ShowTransfer(value.Deserialize<TransferStatus>(JsonSerializerOptions.Web)!);
                break;
            case "path": path = text; break;
            case "lost":
                resumeReplacement="";
                pauseAck?.TrySetResult(false);
                startAfter=remoteNext="";
                if (loaded) ShowAction("lost");
                PauseRoom();
                epoch = "";
                CloseChatInput(restoreFocus: false);
                ResetReadyCheckState(broadcastCancel: false);
                subtitleTransferActive = false;
                UpdateShareSubtitleUi();
                RefreshChatOverlay();
                RoomStatus.IsVisible=true;
                RoomStatus.Text = "Reconnecting…";
                Banner("Paused while reconnecting.");
                NotifyDiscordPresence();
                break;
            case "message":
                try
                {
                    if (value.Deserialize<Frame>(JsonSerializerOptions.Web) is Frame f) Handle(f);
                }
                catch (JsonException) { if(!host) LeaveRoom("Invalid room message."); }
                break;
        }
    }

    private void Send(Frame frame,string? to=null)
    {
        if (epoch.Length == 0) return;
        if(host && frame.Type=="media" && to==null && guests.Count>0)
        {
            foreach(var id in guests.Keys) Send(frame,id);
            return;
        }
        if(host && frame.Type=="media" && to!=null && guests.TryGetValue(to,out var guest))
        {
            if(guests.Count==1) guest.Offset=offsetMs;
            frame=frame with {Target=guest.Media?.Hash??"",Offset=guest.Offset};
        }
        peer?.Send(new {op="send", to, value=frame with {Epoch=epoch, Seq=++outSeq, Rev=revision,
            Actor=frame.Actor==""?selfId:frame.Actor,Origin=frame.Origin == "" ? Role : frame.Origin}});
    }

    private long Duration => loaded && (player.IsSeekable || player.State == VLCState.Ended)
        ? Math.Max(0,player.Length) : 0;
    // LibVLC 3 advances Time in coarse steps. Extrapolate only between fresh samples.
    private void Sample(long now)
    {
        var value = Math.Max(0, player.Time);
        if (sampleTime != value)
        {
            sampleTime = value;
            sampleAt = lastProgress = now;
        }
        mediaPosition = value;
        if (running && scheduled == null && player.IsPlaying)
            mediaPosition += (long)(Math.Clamp(now-sampleAt, 0, 400) * player.Rate);
    }

    private bool BothReady
    {
        get
        {
            var standard = host && guests.Count > 1
                ? guests.Values.Any(Matched) && guests.Values.Where(g => g.Admitted).All(Matched)
                : identity.Length == 64 && remoteHash.Length == 64 && Duration > 0 && remoteDuration > 0 &&
                  (MatchKind is "Exact Match" or "Compatible" || localOverride && remoteOverride);
            if (!timelineOnly) return standard;
            if (host && guests.Count > 1)
                return loaded && Duration > 0 && guests.Values.Any(g => g.Media is { Duration: > 0 });
            return TimelineOnlySyncPolicy.IsReadyToSync(true, loaded, Duration, remoteDuration, standard);
        }
    }
    private void Pulse()
    {
        if (peer == null || closed) return;
        var now = Now;
        if (!ready && loaded && player.IsPlaying && !finishingEpisode) player.SetPause(true);
        if (epoch == "") return;
        if(operations.Busy)
        {
            if(now>=nextPing) {Send(new("ping",T0:now));nextPing=now+750;}
            return;
        }
        if (finishingEpisode && player.State is VLCState.Ended or VLCState.Stopped or VLCState.Error)
            finishingEpisode = false;
        TryOpenTarget();
        if (loaded) Sample(now);
        CheckBuffer(now);
        if (ready && running && !holding && !holdRequested && scheduled == null && now > settle && now - lastProgress > 1500 && !stalled)
        {
            stalled = true;
            Intent("stall");
        }
        if(host)
            foreach(var (id,g) in guests)
                if(now-g.Heard>5000) {peer.Send(new {op="drop",peerId=id});g.Heard=now;}
        if (!host && now - lastHeard > 3500)
        {
            ShowAction("lost");
            PauseRoom();
            epoch = "";
            RoomStatus.IsVisible=true;
            RoomStatus.Text = "Reconnecting…";
            peer.Send(new {op="drop"});
            return;
        }
        if (now >= nextPing)
        {
            Send(new("ping", T0:now));
            nextPing = now + (outSeq < 12 ? 250 : 2500);
        }
        if (now >= nextBeat)
        {
            Send(MediaFrame());
            PublishStats();
            nextBeat = now + 1000;
            if (host && ready && !holding && scheduled == null && now > settle)
            {
                if (running && player.State is VLCState.Ended or VLCState.Error)
                    Commit(player.State==VLCState.Ended ? "end" : "stall", Role);
                else Send(Snapshot("beat"));
            }
        }
        if (!BothReady && ready) PauseRoom();
        if (BothReady && !ready && !finishingEpisode)
        {
            ready = SyncButton.IsVisible = true;
            EnableTransport();
            Send(MediaFrame());
            if (host) Commit("sync", Role);
            else Send(new("sync",Hash:identity));
        }
        if(resumeReplacement!="")
        {
            if(now>resumeUntil || identity!=resumeReplacement || running) resumeReplacement="";
            else if(ready && BothReady && scheduled==null && !holding)
            {
                resumeReplacement="";
                Intent("play");
            }
        }
        if (!holdRequested && scheduled is Frame f && (host ? now : clock.HostNow) >= f.At)
        {
            scheduled = null;
            player.SetPause(false);
            lastProgress = now;
            settle = now + 1000;
            NotifyDiscordPresence();
        }
        RoomStatus.IsVisible=false;
        if (now<noticeUntil && !holding) return;
        Banner(finishingEpisode ? "Your host moved on. Finish this episode or press Space to join." :
            !loaded ? "Open your copy or use Transfer." : hashFailed ? "File verification failed. Reopen the movie." :
            identity == "" ? "Verifying movie…" : remoteHash == "" && !timelineOnly ? (IsUrlPlayback ? "Waiting for room…" : "Waiting for room · Use Transfer to send the movie.") :
            !ready ? (timelineOnly ? Localization.Loc.Instance["room.timelineOnlyWaiting"] : (Inspector.IsVisible?"":"Check the media match in SideRow.")) :
            holding ? (running ? "Buffering · Space cancels auto-resume" : "Paused · Buffering") :
            preview!=null && !previewComplete ? $"Early Start · {bufferSeconds:0} s buffered (est.)" :
            correction ? "Adjusting sync…" : "");
    }

    private void EnableTransport()
    {
        Speed.IsEnabled = true;
    }

    private void Handle(Frame f)
    {
        if (f.FromId==null || f.Actor==null || epoch == "" || f.V != 1 || f.Epoch != epoch || (!host && f.Seq <= inSeq) || f.Rev < 0 ||
            f.Hash == null || f.Type == null || f.Origin is not ("host" or "guest") ||
            f.Position < 0 || f.Position > 604800000 || f.Duration is < 0 or > 604800000 ||
            f.At < 0 || !rates.Any(r => r == f.Rate)) return;
        Guest? sender=null;
        if(host)
        {
            if(!guests.TryGetValue(f.FromId,out sender) || f.Seq<=sender.Sequence) return;
            sender.Sequence=f.Seq;
            sender.Heard=Now;
        }
        inSeq = f.Seq;
        lastHeard = Now;
        switch (f.Type)
        {
            case "replacepause":
                if(f.Target is {Length:32}) RelayPause(f);
                return;
            case "replaceack": if(f.Target==pauseToken) Ack(f.FromId); return;
            case "ping": Send(new("pong", T0:f.T0, T1:lastHeard, At:Now),f.FromId); return;
            case "pong": (sender?.Clock??clock).Observe(f.T0,f.T1,f.At,lastHeard); return;
        }
        // Deduplicate on receipt. Never feed deferred frames through the sequence gate twice.
        if(operations.Busy)
        {
            if(!operations.Defer(f)) {PauseRoom();epoch="";peer?.Send(new {op="drop"});}
            return;
        }
        DispatchFrame(f);
    }

    private void DispatchFrame(Frame f)
    {
        guests.TryGetValue(f.FromId,out var sender);
        if(host && sender==null) return;
        if(f.Type=="media")
        {
            if(host && guests.Keys.FirstOrDefault()==f.FromId) driftMs=f.Drift;
            ReceiveMedia(f);
            if (!BothReady && ready)
            {
                if (running) ShowAction("waiting");
                PauseRoom();
            }
            return;
        }
        if(host && guests.Count>1 && f.Target==identity && identity!="")
        {
            if(f.Type=="offset" && f.Offset is >=-30000 and <=30000)
            {
                sender!.Offset=f.Offset; SendSnapshot(f.FromId);return;
            }
            if(f.Type=="request") { ShowInspector(0); Notice($"{members.FirstOrDefault(x=>x.PeerId==f.FromId)?.Name} requested this file.");return; }
        }
        if(f.Type=="chat") { HandleChatFrame(f); return; }
        if(f.Type=="reaction") { HandleReactionFrame(f); return; }
        if(f.Type=="playlist_op") { HandlePlaylistOp(f); return; }
        if(f.Type=="url_load") { HandleUrlLoadFrame(f); return; }
        if(f.Type is "ready_check" or "ready_reply" or "ready_state") { HandleReadyCheckFrame(f); return; }
        if(HandleTools(f)) return;
        if(!ready || !BothReady || (!timelineOnly && f.Hash!=(sender?.Media?.Hash??remoteHash)) || host && !timelineOnly && !Matched(sender!) || f.Position>Math.Max(Duration,remoteDuration)+500) return;
        if(!host && f.Type is "state" or "beat")
            f=f with {Position=Math.Clamp(f.Position+offsetMs,0,Duration-1)};
        if(host && (f.Type is "select" or "cancelnext" or "nextrequest") && f.Rev!=revision) return;
        if(host && hostOnly && f.Type is not ("sync" or "hold" or "refill" or "stall")) return;
        if(f.Type is "switch" or "select") { HandleSwitch(f); return; }
        if (f.Type=="cancelnext") { cancelledNext=true; if(host) Send(new("cancelnext",Hash:identity)); return; }
        if (f.Type is "advance" or "nextrequest")
        {
            if(f.NextKey!=NextKey || NextKey.Length!=64) return;
            if(host && f.Type=="nextrequest" && CanAdvance) RequestAdvance();
            else if(!host && f.Type=="advance" && AcceptEpisodeChange(NextKey)) Advance();
            return;
        }
        if (host)
        {
            if (f.Origin != "guest" || f.Type is not ("play" or "pause" or "stall" or "step" or "seek" or "rate" or "sync" or "hold" or "refill")) return;
            if(f.Type=="sync" && (Group || hostOnly)) {SendSnapshot(f.FromId);return;}
            if(f.Type is "hold" or "refill")
            {
                sender!.Buffering=f.Type=="hold";
                if(!sender.Buffering && guests.Values.Any(g=>g.Buffering)) return;
            }
            else if(f.Rev!=revision && f.Type!="sync") {SendSnapshot(f.FromId);return;}
            Commit(f.Type,"guest",Math.Clamp(f.Position,0,Duration-1),f.Rate,f.FromId);
        }
        else if (f.Type == "state" && (f.Rev > revision || f.Rev==revision && f.Action=="snapshot"))
        {
            revision = f.Rev;
            ApplyState(f);
        }
        else if (f.Type == "beat" && f.Rev == revision) Correct(f);
        else if (f.Type == "beat" && f.Rev > revision) Send(new("sync",Hash:identity));
    }

    private void Intent(string action, long position = 0, double rate = 1)
    {
        if (finishingEpisode && action == "play") { PauseRoom(); return; }
        if (!ready || !BothReady) return;
        if(!CanControl && action is not ("sync" or "hold" or "refill" or "stall")) {Notice("Only the host can control playback.");return;}
        position = Math.Clamp(position, 0, Duration - 1);
        if(host && action=="refill" && guests.Values.Any(g=>g.Buffering)) return;
        if (host) Commit(action, Role, position, rate);
        else Send(new(action, Hash:identity, Position:Math.Clamp(position-offsetMs,0,remoteDuration-1), Rate:rate));
    }

    private Frame Snapshot(string type) => new(type,Hash:identity,Position:Math.Min(Duration,mediaPosition),
        Playing:running,Rate:baseRate,At:Now);
    private void Commit(string action, string origin, long position = 0, double rate = 1,string actor="")
    {
        if ((action=="hold" && holding) || (action=="refill" && !holding)) return;
        bool wait=action=="hold" || (holding && action!="refill");
        var play = action switch { "play" => true, "pause" or "end" or "stall" or "step" => false, _ => running };
        if (action == "play" && host && readyCheck.Active)
            CancelReadyCheck(broadcast: true);
        Sample(Now);
        long target = action is "step" or "seek" or "hold" ? position : holding ? heldPosition : scheduled?.Position ?? Math.Min(Duration-1,mediaPosition);
        if (action == "play" && player.State == VLCState.Ended) target = 0;
        var latency=guests.Count==0?clock.Ping:guests.Values.Max(g=>g.Clock.Ping);
        var at = Now + (play ? Math.Clamp(latency + 100,150,1500) : 0);
        var state = new Frame("state",Origin:origin, Hash:identity, Position:target,
            Playing:play, Rate:action == "rate" ? rate : baseRate, At:at, Rev:++revision,Holding:wait,Action:action,Actor:actor==""?selfId:actor);
        ApplyState(state);
        Send(state);
    }

    private void ApplyState(Frame state)
    {
        if(state.Action=="end") { atEnd=true; watched=true; SavePlayback(); }
        if(state.Action=="seek" || state.Playing) atEnd=false;
        ShowAction(state.Action, state.Origin, state.Position, state.Playing,state.Actor);
        if (player.State == VLCState.Ended) { player.Stop(); player.Play(); }
        player.SetPause(true);
        var sameHold=state.Holding && (!holding || state.Position==heldPosition);
        bool alreadyAtTarget=holding && !state.Holding && Math.Abs(player.Time-state.Position)<80;
        holding=state.Holding;
        holdRequested=false;
        heldPosition=state.Position;
        running = state.Playing;
        stalled = false;
        sampleTime = -1;
        driftDirection = 0;
        pausedSeekTarget=-1;
        pausedSeekBias=0;
        baseRate = state.Rate;
        correction = false;
        activeCatchUpRate = 1.0;
        MarkRate();
        player.SetRate((float)baseRate);
        Hint(state.Position);
        if(!sameHold && !alreadyAtTarget) SeekLocal(state.Position);
        scheduled = running && !holding ? state : null;
        settle = Now + 1000;
        NotifyDiscordPresence();
    }

    private void Correct(Frame state)
    {
        if (holding || holdRequested || Now < settle || scheduled != null) return;
        Sample(Now);
        var error = Project(state, clock.HostNow) - mediaPosition;
        driftMs=error;
        if (Math.Abs(error) > 1500 || (!running && Math.Abs(error) > 100) ||
            (correction && Now-correctingSince > 15000))
        {
            if (correction) player.SetRate((float)baseRate);
            var target=mediaPosition+error;
            // Some paused decoders consistently land one audio block past the
            // requested timestamp. Compensate only after a settled repeat.
            if(!running)
            {
                pausedSeekBias=pausedSeekTarget==target && Math.Abs(error)<=500
                    ? Math.Clamp(pausedSeekBias+error,-500,500) : 0;
                pausedSeekTarget=target;
                target+=pausedSeekBias;
            }
            SeekLocal(target);
            settle = Now + (running ? 2000 : 750);
            correction = false;
            activeCatchUpRate = 1.0;
            return;
        }
        if (!running) { pausedSeekTarget=-1; pausedSeekBias=0; activeCatchUpRate = 1.0; return; }
        var factor = TimelineSync.Correction(error, correction);
        int direction = Math.Sign(factor - 1);
        bool persistent = driftDirection == direction && Now - lastCorrection < 2500;
        driftDirection = direction;
        lastCorrection = Now;
        if (!correction && factor != 1 && !persistent) return;
        if (!correction && factor != 1) correctingSince = Now;
        if ((correction || factor != 1) && player.SetRate((float)(baseRate*factor)) != 0)
        {
            SeekLocal(mediaPosition + error);
            settle = Now + 2000;
            correction = false;
            activeCatchUpRate = 1.0;
            return;
        }
        correction = factor != 1;
        activeCatchUpRate = factor;
    }
}
