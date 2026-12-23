namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private QueueItem? Addition(string id, int index) =>
        index == 0 && id != "" ? Array.Find(queue, item => item.AdditionId == id) : null;

    private bool CanSendFollowing(QueueItem next) => EpisodeSelection.CanSendNext(
        peer != null && epoch != "" && ready && BothReady,
        CanControl && (!Group || host),
        next.Files is { Length: > 0 } && next.Hash.Length == 64,
        !Flow(currentIndex + 1).CanSend,
        replacing || embedQueue != null || operations.Busy ||
        transfer.State is not ("idle" or "sent" or "received"));

    private async Task SendFollowing()
    {
        if (Following is not {} next || !CanSendFollowing(next)) return;
        var path = next.Files![0];
        if (!File.Exists(path)) { Notice("The next episode is no longer available."); return; }
        if (transfer.State == "received") ShowTransfer(new());
        SendNext.IsVisible = false;
        RestoreFocus();
        await StartUpload([path], 0, true, prefs.PreferredOnly, upNext: next.Hash);
    }

    private void AttachFollowing(Plan plan, string key)
    {
        // Keep the active decoder, queue and playback position. The transport's
        // sole episode is index zero regardless of its position in the library.
        if (Addition(plan.Id, 0) != null) return;
        var incoming = plan.Episodes[0];
        QueueItem entry;
        if (incoming.Files is { Length: > 0 } paths)
        {
            var local = Array.Find(queue, item => item.Hash == key &&
                Episode.Parse(item.Name).Token == Episode.Parse(incoming.Name).Token);
            if (local == null || local.Hash != key) return;
            entry = local;
            entry.Files = paths;
        }
        else
        {
            if (!loaded) return;
            if ((uint)currentIndex >= queue.Length)
            {
                if (movie == "") return;
                queue = [new QueueItem(MediaName, identity, [movie, ..sidecars])];
                currentIndex = 0;
            }
            entry = incoming;
            if (Following is {} existing && Episode.Parse(existing.Name).Token == Episode.Parse(entry.Name).Token)
                queue[currentIndex + 1] = entry;
            else
                queue = [..queue.Take(currentIndex + 1), entry, ..queue.Skip(currentIndex + 1)];
        }
        entry.AdditionId = plan.Id;
        entry.AdditionManifest = incoming.Hash;
        entry.Hash = key;
        scopes = null;
        nextBeat = 0;
        UpdateSeriesUi();
    }

    private bool NeedsNextRelay(QueueItem next) =>
        transfer.CanRelay && !prefs.AutoAllowRelayTransfers && next.AdditionId != "" && next.AdditionId == transfer.Id;

    private string FollowingStatus(QueueItem next, string status)
    {
        if (peer == null) return "Ready";
        if (NeedsNextRelay(next)) return $"Encrypted relay · {Bytes(transfer.RelayBytes ?? Math.Max(0, transfer.Total - transfer.Done))} left";
        return status == "Send" ? "Not sent" : status;
    }

    private string waitingVideo = "";

    private void LoadWaiting(int index)
    {
        SwitchHere(index, false);
        if (queue[index].Files?.FirstOrDefault() != movie) return;
        waitingVideo = movie;
        RefreshWaiting();
    }

    private void RefreshWaiting()
    {
        WaitingCard.IsVisible = host && IsSeries && waitingVideo != "" && movie == waitingVideo;
        if (!WaitingCard.IsVisible) return;
        if (ready && BothReady && MatchKind == "Exact Match")
        {
            WaitingCard.IsVisible = false;
            waitingVideo = "";
            return;
        }
        var state = Flow(currentIndex);
        var send = epoch != "" && state.CanSend && transfer.State is "idle" or "sent" or "received";
        WaitingTitle.Text = $"Waiting for room · {Episode.Parse(MediaName).Token}";
        WaitingStatus.Text = send ? (Group ? "Some guests need this episode." : "Your guest needs this episode.") :
            state.CanSend ? "Waiting for connection or current transfer" : EpisodeStatus(currentIndex);
        SendCurrent.IsVisible = send;
        ChooseWaiting.IsVisible = send && queue.Length > 1;
    }

    private void SendWaiting(bool choose)
    {
        if (!WaitingCard.IsVisible || !IsSeries || waitingVideo != movie || !Flow(currentIndex).CanSend) return;
        if (transfer.State == "received") ShowTransfer(new());
        if (!choose) OfferMovie();
        else
        {
            ShowInspector(0);
            UpdateSeriesUi();
            Scope.SelectedIndex = CustomScope;
        }
        RefreshWaiting();
    }
}
