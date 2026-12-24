using Avalonia;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly ReadyCheckTracker readyCheck = new();
    private string guestReadyCheckId = "";
    private long guestReadyDeadlineMono;
    private bool remoteReadyCheckActive;
    private Dictionary<string, ReadyReplyState> remoteReadyStates = new(StringComparer.Ordinal);

    private void SetupReadyCheck()
    {
        ReadyCheckButton.Click += (_, _) =>
        {
            if (readyCheck.Active) CancelReadyCheck(broadcast: true);
            else StartReadyCheck();
            RestoreFocus();
        };
        CancelReadyCheckButton.Click += (_, _) =>
        {
            CancelReadyCheck(broadcast: true);
            RestoreFocus();
        };
        ReadyCheckBannerReady.Click += (_, _) => SendReadyReply(true);
        ReadyCheckBannerNotYet.Click += (_, _) => SendReadyReply(false);
        ReadyCheckToastReady.Click += (_, _) => SendReadyReply(true);
        ReadyCheckToastNotYet.Click += (_, _) => SendReadyReply(false);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) RefreshReadyCheckBanner();
        };
    }

    private void StartReadyCheck()
    {
        if (!host || epoch == "" || guests.Count == 0) return;
        var started = readyCheck.Start(
            selfId,
            guests.Keys,
            Now,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (!started) return;

        Send(new Frame("ready_check", Hash: identity, CheckId: readyCheck.CheckId, ExpiresAt: readyCheck.ExpiresAtUtcMs));
        Send(new Frame("ready_state", Hash: identity, Action: "active", CheckId: readyCheck.CheckId,
            ReadyStates: readyCheck.SerializeStates()));
        UpdateReadyCheckUi();
        Notice("Ready check started.");
    }

    private void CancelReadyCheck(bool broadcast, string reasonAction = "cancel")
    {
        var checkId = readyCheck.CheckId;
        var wasActive = readyCheck.Active;
        readyCheck.Cancel();
        if (broadcast && wasActive && host && epoch != "")
        {
            Send(new Frame("ready_state", Hash: identity, Action: reasonAction, CheckId: checkId, ReadyStates: ""));
        }
        UpdateReadyCheckUi();
    }

    private void ResetReadyCheckState(bool broadcastCancel)
    {
        if (broadcastCancel && host && readyCheck.Active)
            CancelReadyCheck(broadcast: true);
        else
            readyCheck.Reset();
        guestReadyCheckId = "";
        guestReadyDeadlineMono = 0;
        remoteReadyCheckActive = false;
        remoteReadyStates.Clear();
        RefreshReadyCheckBanner();
        UpdateReadyCheckUi();
    }

    private void SendReadyReply(bool isReady)
    {
        if (host || epoch == "" || guestReadyCheckId == "") return;
        var checkId = guestReadyCheckId;
        guestReadyCheckId = "";
        guestReadyDeadlineMono = 0;
        Send(new Frame("ready_reply", Hash: identity, CheckId: checkId, Ready: isReady));
        RefreshReadyCheckBanner();
        RestoreFocus();
    }

    private void HandleReadyCheckFrame(Frame f)
    {
        if (epoch == "") return;
        switch (f.Type)
        {
            case "ready_check":
                if (host || f.Origin != "host" || string.IsNullOrEmpty(f.CheckId)) return;
                guestReadyCheckId = f.CheckId;
                var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var remainingMs = f.ExpiresAt > nowUtc
                    ? Math.Clamp(f.ExpiresAt - nowUtc, 1000, ReadyCheckTracker.TimeoutMs)
                    : ReadyCheckTracker.TimeoutMs;
                guestReadyDeadlineMono = Now + remainingMs;
                remoteReadyCheckActive = true;
                RefreshReadyCheckBanner();
                UpdateReadyCheckUi();
                break;

            case "ready_reply":
                if (!host || f.Origin != "guest" || string.IsNullOrEmpty(f.FromId)) return;
                var result = readyCheck.RecordReply(f.CheckId, f.FromId, f.Ready);
                if (!result.Changed) return;
                if (result.AllReady)
                {
                    Send(new Frame("ready_state", Hash: identity, Action: "done", CheckId: f.CheckId, ReadyStates: ""));
                    Notice("Everyone is ready.");
                }
                else
                {
                    Send(new Frame("ready_state", Hash: identity, Action: "active", CheckId: readyCheck.CheckId,
                        ReadyStates: readyCheck.SerializeStates()));
                }
                UpdateReadyCheckUi();
                break;

            case "ready_state":
                if (host || f.Origin != "host") return;
                if (f.Action is "cancel" or "done")
                {
                    remoteReadyCheckActive = false;
                    remoteReadyStates.Clear();
                    if (guestReadyCheckId == f.CheckId || string.IsNullOrEmpty(f.CheckId))
                    {
                        guestReadyCheckId = "";
                        guestReadyDeadlineMono = 0;
                    }
                    if (f.Action == "done")
                        Notice("Everyone is ready.");
                }
                else if (f.Action == "active")
                {
                    remoteReadyCheckActive = true;
                    remoteReadyStates = ReadyCheckTracker.ParseStates(f.ReadyStates);
                }
                RefreshReadyCheckBanner();
                UpdateReadyCheckUi();
                break;
        }
    }

    private void OnGuestDepartedReadyCheck(string id)
    {
        if (!host || !readyCheck.Active) return;
        var res = readyCheck.RemoveGuest(id);
        if (!res.Changed) return;
        if (res.CancelledEmpty)
        {
            UpdateReadyCheckUi();
            return;
        }
        if (res.AllReady)
        {
            Send(new Frame("ready_state", Hash: identity, Action: "done", CheckId: "", ReadyStates: ""));
            Notice("Everyone is ready.");
        }
        else
        {
            Send(new Frame("ready_state", Hash: identity, Action: "active", CheckId: readyCheck.CheckId,
                ReadyStates: readyCheck.SerializeStates()));
        }
        UpdateReadyCheckUi();
    }

    private void TickReadyCheck()
    {
        var now = Now;
        if (host && readyCheck.CheckTimeout(now))
        {
            Send(new Frame("ready_state", Hash: identity, Action: "cancel", CheckId: "", ReadyStates: ""));
            UpdateReadyCheckUi();
            Notice("Ready check timed out.");
        }
        else if (!host && guestReadyCheckId != "" && now >= guestReadyDeadlineMono)
        {
            guestReadyCheckId = "";
            guestReadyDeadlineMono = 0;
            RefreshReadyCheckBanner();
        }
    }

    private string ReadyBadgeForMember(string peerId)
    {
        if (host && readyCheck.Active)
        {
            if (peerId == selfId) return " · Ready";
            if (readyCheck.GuestStates.TryGetValue(peerId, out var state))
                return state switch
                {
                    ReadyReplyState.Ready => " · Ready",
                    ReadyReplyState.NotYet => " · Not yet",
                    _ => " · Waiting"
                };
        }
        else if (!host && remoteReadyCheckActive && remoteReadyStates.TryGetValue(peerId, out var rstate))
        {
            return rstate switch
            {
                ReadyReplyState.Ready => " · Ready",
                ReadyReplyState.NotYet => " · Not yet",
                _ => " · Waiting"
            };
        }
        return "";
    }

    private void RefreshReadyCheckBanner()
    {
        var active = !host && epoch != "" && guestReadyCheckId != "";
        if (!active)
        {
            ReadyCheckBanner.IsVisible = false;
            ReadyCheckToast.IsVisible = false;
            return;
        }

        var fullscreen = WindowState == Avalonia.Controls.WindowState.FullScreen || inFullscreen;
        ReadyCheckBanner.IsVisible = !fullscreen && !minimal && !miniPlayer;
        ReadyCheckToast.IsVisible = fullscreen && !miniPlayer;
        if (ReadyCheckToast.IsVisible)
        {
            var top = DiscordToast.IsVisible ? Math.Max(42, DiscordToast.Bounds.Bottom + 10) : 42;
            ReadyCheckToast.Margin = new Thickness(14, top, 14, 14);
        }
    }

    private void UpdateReadyCheckUi()
    {
        var connected = epoch != "";
        ReadyCheckButton.IsVisible = host && connected;
        ReadyCheckButton.IsEnabled = host && connected && guests.Count > 0;
        ReadyCheckButton.Content = readyCheck.Active
            ? Localization.Loc.Instance["room.cancelReadyCheck"]
            : Localization.Loc.Instance["room.readyCheck"];

        if (host && readyCheck.Active)
        {
            ReadyCheckStatusBox.IsVisible = true;
            ReadyCheckSummaryText.Text = Localization.Loc.Instance.Format("room.readyCheckStatus", ("ready", readyCheck.ReadyCount), ("total", readyCheck.TotalCount));
            CancelReadyCheckButton.IsVisible = true;
        }
        else if (!host && connected && remoteReadyCheckActive && remoteReadyStates.Count > 0)
        {
            ReadyCheckStatusBox.IsVisible = true;
            var readyCount = remoteReadyStates.Values.Count(s => s == ReadyReplyState.Ready);
            ReadyCheckSummaryText.Text = Localization.Loc.Instance.Format("room.readyCheckStatus", ("ready", readyCount), ("total", remoteReadyStates.Count));
            CancelReadyCheckButton.IsVisible = false;
        }
        else
        {
            ReadyCheckStatusBox.IsVisible = false;
        }

        RoomActionRow.IsVisible = connected && (ReadyCheckButton.IsVisible || ShareSubtitleButton.IsVisible);
        if (members.Length > 0)
            RenderMembers();
    }
}
