using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    TaskCompletionSource<bool>? pauseAck;
    string pauseToken = "", resumeReplacement = "";
    long resumeUntil;
    bool replacing;
    static bool SameFile(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);

    HashSet<string> expectedAcks=[];
    TaskCompletionSource<bool>? drained;
    void Ack(string id)
    {
        if(expectedAcks.Remove(id) && expectedAcks.Count==0) pauseAck?.TrySetResult(true);
    }
    async void RelayPause(Frame request)
    {
        var session=epoch;
        if(host && pauseAck==null)
        {
            if(hostOnly) {Send(new("replaceack",Target:request.Target),request.FromId);return;}
            await PauseForReplacement(request.FromId);
        }
        else PauseRoom();
        if(epoch==session) Send(new("replaceack",Target:request.Target),request.FromId);
    }
    async Task PauseForReplacement(string? except=null)
    {
        if (peer == null || epoch == "") return;
        Intent("pause");
        PauseRoom();
        pauseToken = Guid.NewGuid().ToString("N");
        pauseAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        expectedAcks=host?guests.Keys.Where(id=>id!=except).ToHashSet():members.Where(m=>m.Role=="host").Select(m=>m.PeerId).ToHashSet();
        foreach(var id in expectedAcks) Send(new("replacepause", Hash: identity, Target: pauseToken),id);
        if(expectedAcks.Count==0) pauseAck.TrySetResult(true);
        await Task.WhenAny(pauseAck.Task, Task.Delay(1500));
        pauseAck = null;
    }

    async Task ReleaseDecoder()
    {
        var instance = player;
        await Task.Run(() => instance.Stop());
        ReleasePlaybackMedia(instance);
    }

    static async Task<string?> LockedChoice(Window owner, string target)
    {
        var dialog = new Window
        {
            Title = "Video in use",
            Width = 470,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark
        };
        var buttons = new StackPanel { Spacing = 10, Orientation = Orientation.Horizontal };
        foreach (var label in new[] { "Retry", "Save As…", "Cancel" })
        {
            var b = new Button { Content = label };
            b.Click += (_, _) => dialog.Close(label);
            buttons.Children.Add(b);
        }
        dialog.Content = new StackPanel
        {
            Margin = new(20),
            Spacing = 16,
            Children ={
            new TextBlock{Text="Close the video in other applications and retry, or save the verified copy under a new name.",TextWrapping=Avalonia.Media.TextWrapping.Wrap},buttons}
        };
        var result = await dialog.ShowDialog<string?>(owner);
        if (result == "Retry") return "";
        if (result != "Save As…") return null;
        return (await owner.StorageProvider.SaveFilePickerAsync(new() { Title = "Save verified copy", SuggestedFileName = Path.GetFileNameWithoutExtension(target) + ".merged" + Path.GetExtension(target) }))?.TryGetLocalPath();
    }

    sealed record SavedTrack(int Id, string? Name, int Ordinal)
    {
        public static SavedTrack Capture(int id, TrackDescription[]? tracks)
        {
            var all = tracks?.Where(x => x.Id >= 0).ToArray() ?? [];
            var i = Array.FindIndex(all, t => t.Id == id);
            return new(id, i < 0 ? null : all[i].Name, i);
        }
        public int Resolve(TrackDescription[]? tracks)
        {
            if (Id < 0) return Id;
            var all = tracks?.Where(x => x.Id >= 0).ToArray() ?? [];
            if (all.Any(t => t.Id == Id && t.Name == Name)) return Id;
            var match = Array.FindIndex(all, t => t.Name == Name);
            return match >= 0 ? all[match].Id : (uint)Ordinal < all.Length ? all[Ordinal].Id : -1;
        }
    }

    async Task<string> ReplaceVideo(Window owner, MuxCoordinator mux, MuxJob job, CancellationToken token, Action<double, string> progress)
    {
        var source = job.PrimaryInput;
        var target = Path.ChangeExtension(source, job.OutputContainer);
        if (SameFile(source, target)) target = source;
        var added = EmbeddedSubtitleRegistry.Added(job);
        var retained = EmbeddedSubtitleRegistry.Retained(job);
        var oldHistory = useHistory ? HistoryPath(source) : null;
        var migrate = useHistory ? storage.Migration(source) : null;
        bool active = false, resume = false, guard = false;
        long generation = 0, position = 0, audioDelay = 0, subDelay = 0;
        double rate = 1, volume = 0;
        string[] subs = [];
        SavedTrack audio = new(-1, null, -1), sub = audio;
        var session = epoch;
        if(host && Group && uploadSources.Contains(source) && peer!=null)
        {
            if(drained!=null) throw new IOException("Waiting for active readers.");
            drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                peer.Send(new {op="quiesce"});
                if(await Task.WhenAny(drained.Task,Task.Delay(5000,token))!=drained.Task)
                    throw new IOException("Upload readers still active. Retry after transfer ends.");
            }
            finally {drained=null;}
        }
        void Check()
        {
            if (closed || (operations.Busy && !guard) || (guard && operations.Generation != generation)
                || (preview != null && SameFile(movie, source)) || MediaReplacement.Staging(source)
                || uploadSources.Contains(source)) throw new IOException("Video is busy, uploading or still in Early Start.");
            if (added.Any(e => !EmbeddedSubtitleRegistry.Matches(e))) throw new IOException("An external subtitle changed during embedding.");
            if (guard && !active && SameFile(source, movie)) throw new IOException("Playback changed during replacement.");
        }
        async Task Release()
        {
            active = loaded && SameFile(source, movie);
            generation = operations.BeginReload();
            guard = replacing = true;
            if (!active) return;
            SavePlayback();
            position = Math.Max(0, player.Time);
            resume = peer == null ? player.IsPlaying : running;
            session = epoch;
            rate = baseRate;
            volume = Volume.Value;
            audio = SavedTrack.Capture(player.AudioTrack, player.AudioTrackDescription);
            sub = SavedTrack.Capture(player.Spu, player.SpuDescription);
            audioDelay = player.AudioDelay;
            subDelay = player.SpuDelay;
            subs = sidecars.ToArray();
            await PauseForReplacement();
            await ReleaseDecoder();
        }
        Task Rebuild()
        {
            if (active) CreateEngine();
            return Task.CompletedTask;
        }
        async Task Reload(string path)
        {
            if (!active) return;
            if (closed || generation != operations.Generation) throw new IOException("Decoder changed during replacement.");
            var changed = PlatformFiles.Identity(path) != job.SourceId;
            var keep = changed ? subs.Where(s => !added.Any(a => SameFile(a.Path, s))).ToArray() : subs;
            LoadVideo(path, keep, null, true);
            pending = null;
            chooseAudio = chooseSubs = false;
            for (int i = 0; i < 100 && player.State != VLCState.Error && (player.State != VLCState.Paused || !player.IsSeekable); i++) await Task.Delay(40);
            if (!loaded || !player.IsSeekable || player.State != VLCState.Paused) throw new IOException("VLC failed to reopen the video.");
            baseRate = rate;
            player.SetRate((float)rate);
            Volume.Value = volume;
            player.Volume = (int)volume;
            player.SetAudioTrack(audio.Resolve(player.AudioTrackDescription));
            var descriptions = player.SpuDescription;
            if (sub.Id < 0 || descriptions?.Any(t => t.Name == sub.Name) == true)
                player.SetSpu(sub.Resolve(descriptions));
            player.SetAudioDelay(audioDelay);
            player.SetSpuDelay(subDelay);
            SeekLocal(position);
            if (resume && peer == null && session == "") player.SetPause(false);
        }
        async Task ReleaseFailed()
        {
            if (!active) return;
            await ReleaseDecoder();
            if (!await PlatformFiles.WaitUnlocked(target, default))
            {
                CreateEngine();
                if (!await PlatformFiles.WaitUnlocked(target, default)) throw new IOException("File locked during rollback. Close other apps and restart to recover the backup.");
            }
        }
        void FinishDecoder()
        {
            if (!guard) return;
            guard = replacing = false;
            try
            {
                if (active)
                {
                    ResetMatch();
                    Identify();
                    if (resume && session != "" && session == epoch)
                    {
                        resumeReplacement = identity;
                        resumeUntil = TimelineSync.Now + 10000;
                    }
                }
            }
            finally { FinishReload(generation); }
        }
        try
        {
            var hooks = new MediaReplacement.Hooks(Check, Release, Rebuild, () => LockedChoice(owner, target), Reload, ReleaseFailed);
            var result = await MediaReplacement.Replace(mux, job, hooks, progress, token);
            if (!SameFile(result, target)) return result;
            foreach (var item in queue.Where(e => e.Files is { Length: > 0 } f && SameFile(f[0], source)))
            {
                item.Files = item.Files!.Skip(1).Where(p => !added.Any(a => SameFile(p, a.Path))).Prepend(result).ToArray();
                item.Name = Path.GetFileName(result);
                item.Hash = MediaIdentity.Cached(result);
                item.Early = null;
                item.Checking = false;
            }
            scopes = null;
            lastAvailability = null;
            if (active) memoryFile = useHistory && prefs.Remember ? HistoryPath(result) : null;
            FinishDecoder();
            try
            {
                if (oldHistory != null && File.Exists(oldHistory) && HistoryPath(result) != oldHistory) File.Move(oldHistory, HistoryPath(result), true);
                if (migrate != null) await migrate(result);
            }
            catch (Exception) { Notice("Video saved. Could not migrate all local records."); }
            try
            {
                EmbeddedSubtitleRegistry.Commit(result, retained, added, prefs.SubtitleCleanup,
                    file => queue.Any(q => q.Files?.Skip(1).Any(p => SameFile(p, file)) == true) ||
                        sendEpisodes.Any(e => !SameFile(e.Video, source) && e.Subs.Any(p => SameFile(p, file))) ||
                        (!active && sidecars.Any(p => SameFile(p, file))));
            }
            catch (Exception) { Notice("Video saved. Subtitle cleanup incomplete."); }
            IndexLibrary([result]);
            UpdateSeriesUi();
            return result;
        }
        finally { FinishDecoder(); }
    }
}
