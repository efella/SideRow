using Avalonia.Controls;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private enum DiscordPromptKind
    {
        None = 0,
        ConfirmSwitchRoom,
        JoinRequest
    }

    private readonly DiscordPresenceRateLimiter discordLimiter = new();
    private bool discordEnabled;
    private string? discordAppId;
    private DiscordIpcClient? discordClient;
    private DispatcherTimer? discordDebounceTimer;
    private DispatcherTimer? discordInviteExpiryTimer;
    private DispatcherTimer? discordInviteRenewTimer;
    private DispatcherTimer? discordJoinRequestTimer;

    private string discordRoomId = "";
    private string? discordInviteCode;
    private long discordInviteExpiresMs;
    private long discordLastRenewRequestedAtMs;
    private DiscordInviteUnavailableReason discordInviteUnavailable;
    private long discordLastKnownDuration;

    private DiscordPromptKind discordPromptKind;
    private string discordPromptSecret = "";
    private string discordPromptUserId = "";
    private string discordPromptMessage = "";

    private void SetupDiscordPresence()
    {
        if (!settingsEnabled || unsupportedVersion || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")))
            return;

        discordAppId = DiscordPresenceConfig.ResolveApplicationId();
        if (discordAppId == null)
            return;

        discordEnabled = true;

        discordDebounceTimer = new DispatcherTimer();
        discordDebounceTimer.Tick += (_, _) =>
        {
            discordDebounceTimer.Stop();
            if (!discordEnabled || closed || discordClient == null) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (discordLimiter.TryTakeDue(nowMs, out var payload))
                discordClient.SetActivity(payload?.ToJsonObject());
        };

        discordInviteExpiryTimer = new DispatcherTimer();
        discordInviteExpiryTimer.Tick += (_, _) =>
        {
            discordInviteExpiryTimer.Stop();
            discordInviteCode = null;
            if (discordPromptKind == DiscordPromptKind.JoinRequest)
                ResolveDiscordJoinRequest(accept: false);
            RefreshDiscordRoomNote();
            NotifyDiscordPresence(immediate: true, force: true);
        };

        discordInviteRenewTimer = new DispatcherTimer();
        discordInviteRenewTimer.Tick += (_, _) =>
        {
            discordInviteRenewTimer.Stop();
            SyncDiscordInviteTimers();
        };

        discordJoinRequestTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        discordJoinRequestTimer.Tick += (_, _) =>
        {
            discordJoinRequestTimer.Stop();
            if (discordPromptKind == DiscordPromptKind.JoinRequest)
                ResolveDiscordJoinRequest(accept: false);
        };

        DiscordBannerPrimary.Click += (_, _) => { OnDiscordPromptAction(primary: true); RestoreFocus(); };
        DiscordBannerSecondary.Click += (_, _) => { OnDiscordPromptAction(primary: false); RestoreFocus(); };
        DiscordToastPrimary.Click += (_, _) => { OnDiscordPromptAction(primary: true); RestoreFocus(); };
        DiscordToastSecondary.Click += (_, _) => { OnDiscordPromptAction(primary: false); RestoreFocus(); };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) RefreshDiscordBanner();
        };

        ApplyDiscordPreferences();
    }

    private void ApplyDiscordPreferences()
    {
        if (!discordEnabled || closed || discordAppId == null)
            return;

        if (prefs.DiscordPresence == DiscordPresenceMode.Off)
        {
            discordDebounceTimer?.Stop();
            discordInviteRenewTimer?.Stop();
            ClearDiscordPrompt(declineIfRequest: true);
            var client = discordClient;
            discordClient = null;
            discordLimiter.Reset();
            RefreshDiscordRoomNote();
            if (client != null)
                _ = client.DisposeAsync();
            return;
        }

        if (discordClient == null)
        {
            var client = new DiscordIpcClient(discordAppId);
            client.Connected += () => Dispatcher.UIThread.Post(() =>
            {
                if (closed || discordClient != client) return;
                discordLimiter.Reset();
                client.SetInviteSubscriptions(prefs.DiscordAllowInvites);
                NotifyDiscordPresence(immediate: true, force: true);
            });
            client.ActivityJoinReceived += secret => Dispatcher.UIThread.Post(() => HandleDiscordActivityJoin(secret));
            client.ActivityJoinRequestReceived += (userId, displayName) =>
                Dispatcher.UIThread.Post(() => HandleDiscordActivityJoinRequest(userId, displayName));
            discordClient = client;
            client.SetInviteSubscriptions(prefs.DiscordAllowInvites);
            client.Start();
        }
        else
        {
            discordClient.SetInviteSubscriptions(prefs.DiscordAllowInvites);
            if (!prefs.DiscordAllowInvites && discordPromptKind == DiscordPromptKind.JoinRequest)
                ResolveDiscordJoinRequest(accept: false);
        }

        SyncDiscordInviteTimers();
        RefreshDiscordRoomNote();
        NotifyDiscordPresence(immediate: true, force: true);
    }

    private async Task DisposeDiscordPresenceAsync()
    {
        discordDebounceTimer?.Stop();
        discordInviteExpiryTimer?.Stop();
        discordInviteRenewTimer?.Stop();
        discordJoinRequestTimer?.Stop();
        discordLastRenewRequestedAtMs = 0;
        ClearDiscordPrompt(declineIfRequest: true);

        var client = discordClient;
        discordClient = null;
        if (client != null)
        {
            try
            {
                await client.StopAsync(TimeSpan.FromMilliseconds(350));
            }
            catch (Exception) { }
        }
    }

    private void SetDiscordGuestRoom(string roomId)
    {
        discordRoomId = roomId;
        discordInviteCode = null;
        discordInviteExpiresMs = 0;
        discordLastRenewRequestedAtMs = 0;
        discordInviteUnavailable = DiscordInviteUnavailableReason.None;
        discordInviteExpiryTimer?.Stop();
        discordInviteRenewTimer?.Stop();
        RefreshDiscordRoomNote();
    }

    private void OnDiscordRoomInvite(string fullCode)
    {
        var result = DiscordInviteCodec.TryCompact(fullCode, roomLocal);
        discordRoomId = result.RoomId;
        discordInviteCode = result.CompactCode;
        discordInviteExpiresMs = result.ExpiresMs;
        discordInviteUnavailable = result.Reason;
        discordLastRenewRequestedAtMs = 0;

        SyncDiscordInviteTimers();
        RefreshDiscordRoomNote();
        NotifyDiscordPresence(immediate: true, force: true);
    }

    private void OnDiscordMembersChanged()
    {
        SyncDiscordInviteTimers();
        NotifyDiscordPresence(immediate: true);
    }

    private void SyncDiscordInviteTimers()
    {
        discordInviteRenewTimer?.Stop();
        discordInviteExpiryTimer?.Stop();

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (discordInviteExpiryTimer != null &&
            peer != null &&
            host &&
            !string.IsNullOrEmpty(discordInviteCode) &&
            discordInviteExpiresMs > 0)
        {
            var expiryDelayMs = Math.Max(1000, (discordInviteExpiresMs - nowMs) + 1000);
            discordInviteExpiryTimer.Interval = TimeSpan.FromMilliseconds(expiryDelayMs);
            discordInviteExpiryTimer.Start();
        }

        if (!discordEnabled ||
            closed ||
            peer == null ||
            !host ||
            roomLocal ||
            prefs.DiscordPresence == DiscordPresenceMode.Off ||
            !prefs.DiscordAllowInvites ||
            discordRoomId.Length == 0 ||
            discordInviteUnavailable != DiscordInviteUnavailableReason.None ||
            Math.Max(1, members.Length) >= prefs.Capacity)
        {
            return;
        }

        var remainingMs = discordInviteExpiresMs - nowMs;
        if (string.IsNullOrEmpty(discordInviteCode) || remainingMs <= 120_000)
        {
            if (nowMs - discordLastRenewRequestedAtMs >= 15_000)
            {
                discordLastRenewRequestedAtMs = nowMs;
                peer.RenewInvite();
            }
            else if (discordInviteRenewTimer != null)
            {
                discordInviteRenewTimer.Interval = TimeSpan.FromMilliseconds(15_000);
                discordInviteRenewTimer.Start();
            }
        }
        else if (discordInviteRenewTimer != null)
        {
            var renewDelayMs = Math.Max(30_000, remainingMs - 120_000);
            discordInviteRenewTimer.Interval = TimeSpan.FromMilliseconds(renewDelayMs);
            discordInviteRenewTimer.Start();
        }
    }

    private void ClearDiscordRoomState()
    {
        discordInviteExpiryTimer?.Stop();
        discordInviteRenewTimer?.Stop();
        discordRoomId = "";
        discordInviteCode = null;
        discordInviteExpiresMs = 0;
        discordLastRenewRequestedAtMs = 0;
        discordInviteUnavailable = DiscordInviteUnavailableReason.None;
        if (discordPromptKind == DiscordPromptKind.JoinRequest)
            ResolveDiscordJoinRequest(accept: false);
        RefreshDiscordRoomNote();
    }

    private void RefreshDiscordRoomNote()
    {
        if (!discordEnabled ||
            peer == null ||
            !host ||
            prefs.DiscordPresence == DiscordPresenceMode.Off ||
            !prefs.DiscordAllowInvites)
        {
            DiscordRoomNote.IsVisible = false;
            DiscordRoomNote.Text = "";
            return;
        }

        var note = discordInviteUnavailable switch
        {
            DiscordInviteUnavailableReason.LocalOnly => "Discord invites unavailable in local-only mode.",
            DiscordInviteUnavailableReason.CustomRelayTooLong => "Discord invites unavailable with this custom relay URL.",
            _ => ""
        };
        DiscordRoomNote.Text = note;
        DiscordRoomNote.IsVisible = note.Length > 0;
    }

    private void NotifyDiscordPresence(bool immediate = false, bool force = false)
    {
        if (!discordEnabled || closed || discordClient == null || prefs.DiscordPresence == DiscordPresenceMode.Off)
            return;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var durationMs = Duration;
        var isPlaying = loaded && (peer == null ? player.IsPlaying : (running && scheduled == null && !holding));
        var isBuffering = loaded && peer != null && holding;
        var isEnded = loaded && (player.State == VLCState.Ended || atEnd);
        var isPaused = loaded && !isPlaying && !isBuffering && !isEnded;
        var posMs = loaded ? Math.Max(0, peer == null ? player.Time : mediaPosition) : 0;
        var mediaLabel = loaded ? (movie != "" ? movie : MediaName) : "";

        int? epIndex = loaded && currentIndex >= 0 && currentIndex < queue.Length && queue.Length > 1
            ? currentIndex + 1
            : null;
        int? epCount = epIndex.HasValue ? queue.Length : null;
        int? seasonNum = loaded && activeSeasonIndex >= 0 && activeSeasonIndex < detectedSeasons.Length
            ? detectedSeasons[activeSeasonIndex].SeasonNumber
            : null;
        int? seasonCount = loaded && detectedSeasons.Length > 1
            ? detectedSeasons.Length
            : null;

        var snapshot = new DiscordPresenceSnapshot(
            Mode: prefs.DiscordPresence,
            HasMedia: loaded,
            MediaPathOrName: mediaLabel,
            IsPlaying: isPlaying,
            IsPaused: isPaused,
            IsBuffering: isBuffering,
            IsEnded: isEnded,
            PositionMs: posMs,
            DurationMs: durationMs,
            Rate: baseRate,
            InRoom: peer != null,
            IsHost: host,
            RoomId: discordRoomId,
            MemberCount: Math.Max(1, members.Length),
            Capacity: prefs.Capacity,
            AllowInvites: prefs.DiscordAllowInvites,
            CompactInviteCode: discordInviteCode,
            InviteExpiresMs: discordInviteExpiresMs,
            NowMs: nowMs,
            EpisodeIndex: epIndex,
            EpisodeCount: epCount,
            SeasonNumber: seasonNum,
            SeasonCount: seasonCount);

        var payload = DiscordMediaFormatter.BuildActivity(snapshot);
        var delayMs = discordLimiter.Submit(payload, nowMs, immediate, force);
        if (delayMs == null)
            return;

        if (delayMs == 0)
        {
            discordDebounceTimer?.Stop();
            discordClient.SetActivity(payload?.ToJsonObject());
        }
        else if (discordDebounceTimer != null)
        {
            discordDebounceTimer.Stop();
            discordDebounceTimer.Interval = TimeSpan.FromMilliseconds(delayMs.Value);
            discordDebounceTimer.Start();
        }
    }

    private bool CanAcceptDiscordJoinRequest(long nowMs) =>
        !closed &&
        discordEnabled &&
        discordClient != null &&
        prefs.DiscordPresence != DiscordPresenceMode.Off &&
        prefs.DiscordAllowInvites &&
        peer != null &&
        host &&
        !string.IsNullOrEmpty(discordInviteCode) &&
        nowMs < discordInviteExpiresMs &&
        Math.Max(1, members.Length) < prefs.Capacity;

    private void HandleDiscordActivityJoin(string secret)
    {
        if (closed || !discordEnabled || prefs.DiscordPresence == DiscordPresenceMode.Off)
            return;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!DiscordInviteCodec.TryValidate(secret, nowMs))
        {
            Notice("Discord room invite is invalid or expired.");
            return;
        }

        if (replacing || operations.Busy)
        {
            Notice("Finish the current media operation before joining from Discord.");
            return;
        }

        if (peer == null)
        {
            Activate();
            ShowInspector(0);
            StartRoom(false, overrideCode: secret);
            return;
        }

        if (discordPromptKind == DiscordPromptKind.JoinRequest)
            ResolveDiscordJoinRequest(accept: false);

        discordPromptKind = DiscordPromptKind.ConfirmSwitchRoom;
        discordPromptSecret = secret;
        discordPromptUserId = "";
        discordPromptMessage = "Join room from Discord? This will leave your current room.";
        discordJoinRequestTimer?.Stop();
        RefreshDiscordBanner();
    }

    private void HandleDiscordActivityJoinRequest(string userId, string displayName)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!CanAcceptDiscordJoinRequest(nowMs))
        {
            discordClient?.CloseActivityRequest(userId);
            return;
        }

        if (discordPromptKind == DiscordPromptKind.JoinRequest && discordPromptUserId.Length > 0 && discordPromptUserId != userId)
            discordClient?.CloseActivityRequest(discordPromptUserId);

        var safeName = new string(displayName.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (safeName.Length == 0) safeName = "A friend";
        if (safeName.Length > 32) safeName = safeName[..32] + "…";

        discordPromptKind = DiscordPromptKind.JoinRequest;
        discordPromptSecret = "";
        discordPromptUserId = userId;
        discordPromptMessage = $"{safeName} wants to join your room.";
        discordJoinRequestTimer?.Stop();
        discordJoinRequestTimer?.Start();
        RefreshDiscordBanner();
    }

    private void OnDiscordPromptAction(bool primary)
    {
        switch (discordPromptKind)
        {
            case DiscordPromptKind.ConfirmSwitchRoom:
                var secret = discordPromptSecret;
                ClearDiscordPrompt(declineIfRequest: false);
                if (!primary) return;
                if (replacing || operations.Busy)
                {
                    Notice("Finish the current media operation before joining from Discord.");
                    return;
                }
                if (!DiscordInviteCodec.TryValidate(secret, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                {
                    Notice("Discord room invite is invalid or expired.");
                    return;
                }
                if (peer != null)
                    LeaveRoom("Switched rooms from Discord.");
                Activate();
                ShowInspector(0);
                StartRoom(false, overrideCode: secret);
                break;

            case DiscordPromptKind.JoinRequest:
                ResolveDiscordJoinRequest(accept: primary);
                break;
        }
    }

    private void ResolveDiscordJoinRequest(bool accept)
    {
        var userId = discordPromptUserId;
        ClearDiscordPrompt(declineIfRequest: false);
        if (string.IsNullOrEmpty(userId))
            return;

        if (accept && CanAcceptDiscordJoinRequest(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            discordClient?.SendActivityJoinInvite(userId);
        else
            discordClient?.CloseActivityRequest(userId);
    }

    private void ClearDiscordPrompt(bool declineIfRequest)
    {
        discordJoinRequestTimer?.Stop();
        if (declineIfRequest && discordPromptKind == DiscordPromptKind.JoinRequest && !string.IsNullOrEmpty(discordPromptUserId))
            discordClient?.CloseActivityRequest(discordPromptUserId);

        discordPromptKind = DiscordPromptKind.None;
        discordPromptSecret = "";
        discordPromptUserId = "";
        discordPromptMessage = "";
        RefreshDiscordBanner();
    }

    private void RefreshDiscordBanner()
    {
        var active = discordPromptKind != DiscordPromptKind.None;
        if (!active)
        {
            DiscordBanner.IsVisible = false;
            DiscordToast.IsVisible = false;
            return;
        }

        var primaryLabel = discordPromptKind == DiscordPromptKind.ConfirmSwitchRoom ? "Leave & join" : "Accept";
        var secondaryLabel = discordPromptKind == DiscordPromptKind.ConfirmSwitchRoom ? "Dismiss" : "Decline";

        DiscordBannerMessage.Text = discordPromptMessage;
        DiscordBannerPrimary.Content = primaryLabel;
        DiscordBannerSecondary.Content = secondaryLabel;

        DiscordToastMessage.Text = discordPromptMessage;
        DiscordToastPrimary.Content = primaryLabel;
        DiscordToastSecondary.Content = secondaryLabel;

        var fullscreen = WindowState == WindowState.FullScreen || inFullscreen;
        DiscordBanner.IsVisible = !fullscreen && !minimal && !miniPlayer;
        DiscordToast.IsVisible = fullscreen && !miniPlayer;
        RefreshReadyCheckBanner();
    }
}
