using System.Text.Json;

namespace SideRow.Desktop;

public partial class MainWindow
{
    readonly HashSet<string> uploadSources = new(StringComparer.OrdinalIgnoreCase);
    readonly List<IDisposable> uploadLeases = [];
    void ReleaseUploads()
    {
        foreach (var lease in uploadLeases) lease.Dispose();
        uploadLeases.Clear();
        uploadSources.Clear();
    }
    void ReserveUpload(string video)
    {
        if (uploadSources.Add(video)) uploadLeases.Add(ReplacementJournal.Reserve(ReplacementJournal.Root, video));
    }
    EpisodeEmbedQueue? embedQueue;
    AppPreferences sendOptions = new();
    sealed record SendEpisode(string Video, string[] Subs, string Name);
    SendEpisode[] sendEpisodes = [];
    string[] pendingVideos = [];
    string uploadAlias = "";

    void EndUpload()
    {
        embedQueue?.Dispose();
        embedQueue = null;
        sendEpisodes = [];
        pendingVideos = [];
        ReleaseUploads();
        uploadAlias = "";
    }

    async Task<string> PrepareFile(int index, EpisodeEmbedQueue pipeline)
    {
        var item = sendEpisodes[index];
        void Progress(double p, string speed)
        {
            if (embedQueue != pipeline) return;
            TransferProgress.IsIndeterminate = false;
            TransferProgress.Value = p;
            TransferInfo.Text = T("transfer.embedding", ("number", index + 1), ("total", sendEpisodes.Length), ("percent", $"{p:F1}"), ("speed", speed));
            TransferInfo.IsVisible = true;
        }
        Progress(0, "");
        var path = await pipeline.Prepare(item.Video, item.Subs.Select(TimedSubtitle).ToArray(), sendOptions, toolDiscovery,
            (mux, job) => ReplaceVideo(this, mux, job, pipeline.Token, Progress), Progress);
        pipeline.Token.ThrowIfCancellationRequested();
        ReleaseUploads();
        ReserveUpload(item.Video);
        ReserveUpload(path);
        uploadAlias = MediaReplacement.Staging(path) ? item.Video : path;
        if (!MediaReplacement.Staging(path) && queueId == transfer.Id && transfer.Id != "" && (uint)index < queue.Length)
            queue[index].Files = [path];
        return path;
    }

    async Task StartUpload(string[] videos, int start, bool season, bool preferred,string[]? targets=null,string? upNext=null)
    {
        if(host && Group && season && targets==null)
            targets=guests.Where(pair=>videos.Any(video=>{
                int i=Array.FindIndex(queue,item=>item.Files?.FirstOrDefault()==video);
                return i<0 || !HasEpisode(pair.Value,i);
            })).Select(pair=>pair.Key).ToArray();
        if(targets is {Length:0}) {Notice(T("room.everyoneHasSelection"));return;}
        if(Group && !host) { Notice(T("room.hostSendsInGroup")); return; }
        if (embedQueue != null || peer == null || epoch == "" || replacing || transfer.State is not ("idle" or "sent")) return;
        pendingVideos = videos;
        var pipeline = embedQueue = new();
        var session = epoch;
        sendOptions = prefs;
        var options = sendOptions;
        var filter = languages.Subtitles.TakeWhile(s => s != "off").ToArray();
        var audioFilter = languages.Audio.TakeWhile(s => s != "off").ToArray();
        var manual = sidecars.ToArray();
        var include = IncludeSubs.IsChecked == true;
        ShowTransfer(new("preparing", T("transfer.preparing"), Sender: true));
        try
        {
            var selection = await Task.Run(() =>
            {
                var raw = videos.Select(video =>
                {
                    pipeline.Token.ThrowIfCancellationRequested();
                    var files = season || video != movie ? Sidecar.Find(video).Select(s => s.Path) : manual.AsEnumerable();
                    var rawSubs = files.Where(p => include && (!preferred || filter.Contains(Sidecar.Describe(p).Language))
                        && !EmbeddedSubtitleRegistry.Suppressed(video, p)).ToArray();
                    var rawAudios = !options.EmbedBeforeSend && include
                        ? Sidecar.FindAudio(video).Select(a => a.Path).Where(File.Exists).ToArray()
                        : [];
                    var companions = options.EmbedBeforeSend
                        ? TransferCompanions.SelectForVideo(rawSubs, [], filter, audioFilter, int.MaxValue)
                        : TransferCompanions.SelectForVideo(rawSubs, rawAudios, filter, audioFilter);
                    var name = ShareNames([video])[0];
                    if (options.EmbedBeforeSend)
                        name = Path.ChangeExtension(name, EpisodeEmbedQueue.Extension(video, options.ContainerRule, companions.Length != 0));
                    return new SendEpisode(video, companions, name);
                }).ToArray();

                if (season && !options.EmbedBeforeSend)
                {
                    var capped = TransferCompanions.CapSeasonCompanions(raw.Select(e => e.Subs).ToArray(), start);
                    for (var i = 0; i < raw.Length; i++)
                        raw[i] = raw[i] with { Subs = capped[i] };
                }

                return raw;
            }, pipeline.Token);
            pipeline.Token.ThrowIfCancellationRequested();
            sendEpisodes = selection;
            if (sendOptions.EmbedBeforeSend)
            {
                var prepared = await PrepareFile(start, pipeline);
                if (epoch != session) throw new OperationCanceledException();
                var local = uploadAlias;
                if (season)
                {
                    var items = selection.Select((e, i) => new
                    {
                        paths = new[] { i == start ? prepared : e.Video },
                        names = new[] { e.Name },
                        local = i == start && !MediaReplacement.Staging(prepared) ? new[] { local } : e.Subs.Where(File.Exists).Prepend(e.Video).ToArray(),
                        lazy = i != start
                    }).ToArray();
                    peer?.Send(new { op = "transfer", action = "offer", targets, temporary=options.EmbedBeforeSend && !options.ReplaceMerged, season = items, start, upNext, cap = UploadLimit.Value ?? 0, capMbps = prefs.UploadLimitMbps });
                }
                else peer?.Send(new { op = "transfer", action = "offer", targets, temporary=options.EmbedBeforeSend && !options.ReplaceMerged, paths = new[] { prepared }, names = new[] { selection[start].Name }, local, cap = UploadLimit.Value ?? 0, capMbps = prefs.UploadLimitMbps });
            }
            else
            {
                if (epoch != session) throw new OperationCanceledException();
                foreach (var video in videos) ReserveUpload(video);
                var items = selection.Select(e =>
                {
                    var paths = e.Subs.Select(TimedSubtitle).Prepend(e.Video).ToArray();
                    return new { paths, names = ShareNames(paths) };
                }).ToArray();
                if (season) peer?.Send(new { op = "transfer", action = "offer", targets, temporary=options.EmbedBeforeSend && !options.ReplaceMerged, season = items, start, upNext, cap = UploadLimit.Value ?? 0, capMbps = prefs.UploadLimitMbps });
                else peer?.Send(new { op = "transfer", action = "offer", targets, temporary=options.EmbedBeforeSend && !options.ReplaceMerged, items[0].paths, items[0].names, cap = UploadLimit.Value ?? 0, capMbps = prefs.UploadLimitMbps });
            }
        }
        catch (Exception ex)
        {
            if (embedQueue == pipeline) ShowTransfer(new("idle", ex is OperationCanceledException ? T("transfer.preparationCancelled") : ErrorText.Describe(ex)));
        }
    }

    async Task PrepareEpisode(string id, int index)
    {
        if (embedQueue is not { } pipeline || id != transfer.Id || (uint)index >= sendEpisodes.Length) return;
        try
        {
            var path = await PrepareFile(index, pipeline);
            if (embedQueue == pipeline && transfer.Id == id)
                peer?.Send(new { op = "transfer", action = "prepared", id, index, path });
        }
        catch (Exception ex)
        {
            if (embedQueue != pipeline) return;
            peer?.Send(new { op = "transfer", action = "cancel" });
            Notice(ErrorText.Describe(ex));
        }
    }

    void EpisodeManifest(JsonElement value)
    {
        var index = value.GetProperty("index").GetInt32();
        if (value.GetProperty("id").GetString() != queueId || (uint)index >= queue.Length) return;
        var item = queue[index];
        item.Hash = value.GetProperty("hash").GetString()!;
        if (transfer.Sender && sendOptions.EmbedBeforeSend && uploadAlias != "" && item.Files?.FirstOrDefault() != uploadAlias) item.Files = [uploadAlias];
        nextBeat = 0;
    }
}
