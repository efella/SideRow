namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private QueueItem? sendingNext;

    private QueueItem? Addition(string id, int index) =>
        index == 0 && id != "" ? Array.Find(queue, item => item.AdditionId == id) : null;

    private bool CanSendFollowing(QueueItem next) => EpisodeSelection.CanSendNext(
        peer != null && epoch != "" && ready && BothReady,
        CanControl && (!Group || host),
        next.Files is { Length: > 0 } && next.Hash.Length == 64,
        PartnerHas(currentIndex + 1),
        replacing || embedQueue != null || operations.Busy ||
        transfer.State is not ("idle" or "sent" or "received") ||
        (transfer.State == "sent" && next.AdditionId != "" && next.AdditionId == transfer.Id && !Group));

    private async Task SendFollowing()
    {
        if (Following is not {} next || !CanSendFollowing(next)) return;
        var path = next.Files![0];
        if (!File.Exists(path)) { Notice("The next episode is no longer available."); return; }
        if (transfer.State == "received") ShowTransfer(new());
        SendNext.IsVisible = false;
        RestoreFocus();
        sendingNext = next;
        try { await StartUpload([path], 0, true, prefs.PreferredOnly, upNext: next.Hash); }
        finally { sendingNext = null; }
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
            var local = Following;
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
        var linked = next.AdditionId != "" && next.AdditionId == transfer.Id;
        if (NeedsNextRelay(next)) return $"Encrypted relay · {Bytes(transfer.RelayBytes ?? Math.Max(0, transfer.Total - transfer.Done))} left";
        if (CanAdvance) return next.Early != null || linked && transfer.State == "moving"
            ? "Early Start ready" : "Ready ✓";
        if (sendingNext == next || linked || (embedQueue != null && sendEpisodes.Length == 1 &&
            sendEpisodes[0].Video == next.Files?.FirstOrDefault()))
        {
            if (transfer.CanRelay) return "Waiting for relay approval";
            var percent = transfer.Total > 0 ? Math.Clamp(100d * transfer.Done / transfer.Total, 0, 100) : 0;
            return transfer.State switch
            {
                "paused" => $"Paused · {percent:0}%",
                "moving" => $"{(transfer.Sender ? "Sending" : "Receiving")}… {percent:0}%",
                "sent" or "received" => "Verified · Waiting for partner",
                "preparing" => "Preparing…",
                "checking" => "Verifying…",
                _ => "Waiting for partner"
            };
        }
        return status == "Send" ? "Not sent" : status;
    }
}
