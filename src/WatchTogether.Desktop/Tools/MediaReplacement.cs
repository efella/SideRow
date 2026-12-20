using System.Diagnostics;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal static class MediaReplacement
{
    internal static string TempName(string source, string extension) => Path.ChangeExtension(source, "subbs_tmp." + extension.TrimStart('.'));
    internal static bool Staging(string path) => path.Split('\\', '/').Any(p =>
        p.StartsWith(".subbs-", StringComparison.OrdinalIgnoreCase) || p.Contains(".subbs_tmp.", StringComparison.OrdinalIgnoreCase)
        || p.EndsWith(".subbs_bak", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
        || p.Equals("_original_subs", StringComparison.OrdinalIgnoreCase));

    internal static async Task Validate(MuxCoordinator mux, MuxJob job, CancellationToken token)
    {
        var actual = await mux.Open(job.OutputPath, token);
        if (job.TotalDurationMs <= 0 || actual.TotalDurationMs <= 0 || Math.Abs(job.TotalDurationMs - actual.TotalDurationMs) > 1000)
            throw new InvalidDataException("Output duration differs by more than one second or is unknown.");
        var burn = job.Tracks.Any(t => t.Enabled && t.SubtitleMode == "burnIn");
        foreach (var type in new[] { "video", "audio", "subtitle" })
        {
            var expected = job.Tracks.Where(t => t.Enabled && t.TrackType == type && t.SubtitleMode != "burnIn").ToArray();
            var found = actual.Tracks.Where(t => t.TrackType == type && !t.IsAttachedPic).ToArray();
            if (expected.Length != found.Length) throw new InvalidDataException($"Unexpected {type} stream count.");
            for (int i = 0; i < found.Length; i++)
            {
                var t = expected[i];
                var output = found[i];
                var codec = type switch
                {
                    "video" when burn => "h264",
                    "audio" when t.AudioAction != null => "aac",
                    "subtitle" when job.OutputContainer != "mkv" => "mov_text",
                    "subtitle" when t.CodecName == "mov_text" => "subrip",
                    _ => t.CodecName
                };
                // MOV muxers mark the first audio/video as default when none was requested.
                var auto = job.OutputContainer != "mkv" && i == 0 && !expected.Any(e => e.IsDefault) && output.IsDefault;
                if (output.CodecName != codec || (!auto && t.IsDefault != output.IsDefault) ||
                    t.IsForced != output.IsForced || t.IsHearingImpaired != output.IsHearingImpaired)
                    throw new InvalidDataException($"Unexpected codec or dispositions on {type} track {i + 1}. Try MKV.");
            }
        }
        var subs = job.Tracks.Where(t => t.Enabled && t.TrackType == "subtitle" && t.SubtitleMode != "burnIn").ToArray();
        if (!subs.Any(t => !t.IsOriginal)) return;
        var info = ToolPlatform.Start(mux.Tools.Ffprobe);
        foreach (var arg in new[] { "-v", "error", "-select_streams", "s", "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "json", job.OutputPath })
            info.ArgumentList.Add(arg);
        using var child = Process.Start(info)!;
        var outputText = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync(token); }
        catch (OperationCanceledException) { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); throw; }
        if (child.ExitCode != 0 || !string.IsNullOrWhiteSpace(await error)) throw new InvalidDataException("Subtitle verification failed.");
        using var json = JsonDocument.Parse(await outputText);
        var streams = json.RootElement.GetProperty("streams");
        for (int i = 0; i < subs.Length; i++)
            if (!subs[i].IsOriginal && (!streams[i].TryGetProperty("nb_read_packets", out var count) || !long.TryParse(count.ToString(), out var n) || n <= 0))
                throw new InvalidDataException("An added subtitle has no packets.");
    }

    sealed class InputGuards : List<FileStream>, IDisposable
    {
        public void Dispose() { foreach (var file in this) file.Dispose(); }
    }

    internal static async Task Stage(MuxCoordinator mux, MuxJob job, Action<double, string> progress, CancellationToken token)
    {
        if (Staging(job.PrimaryInput)) throw new IOException("Only completed videos can be merged.");
        using var inputs = new InputGuards();
        foreach (var path in job.Tracks.Where(t => t.Enabled && !t.IsOriginal).Select(t => t.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase))
            inputs.Add(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        using var guard = File.Open(job.PrimaryInput, FileMode.Open, FileAccess.Read, FileShare.Read);
        void Check()
        {
            if (job.SourceId != WindowsFileOperations.Identity(job.PrimaryInput)) throw new IOException("Source changed. Reopen the video.");
        }
        Check();
        await mux.SaveAs(job, token, progress);
        var stagedId = WindowsFileOperations.Identity(job.OutputPath);
        try
        {
            using var output = File.Open(job.OutputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (WindowsFileOperations.Identity(job.OutputPath) != stagedId) throw new IOException("Staged video changed.");
            progress(100, "Verifying…");
            await Validate(mux, job, token);
            Check();
        }
        catch
        {
            if (File.Exists(job.OutputPath) && WindowsFileOperations.Identity(job.OutputPath) == stagedId) File.Delete(job.OutputPath);
            throw;
        }
    }

    internal sealed record Hooks(Action Check, Func<Task> Release, Func<Task> Rebuild,
        Func<Task<string?>> Locked, Func<string, Task> Reload, Func<Task> ReleaseFailed);

    internal static async Task<string> Replace(MuxCoordinator mux, MuxJob job, Hooks host, Action<double, string> progress,
        CancellationToken token, string? directory = null)
    {
        var root = directory ?? ReplacementJournal.Root;
        var source = job.PrimaryInput;
        var target = Path.ChangeExtension(source, job.OutputContainer);
        if (StringComparer.OrdinalIgnoreCase.Equals(source, target)) target = source;
        var temp = TempName(source, Path.GetExtension(target));
        using var reservation = ReplacementJournal.Reserve(root, source);
        using var destination = target == source ? null : ReplacementJournal.Reserve(root, target);
        host.Check();
        if (File.Exists(source + ".subbs_bak") || File.Exists(Path.Combine(root, ReplacementJournal.Key(source) + ".json")) ||
            (target != source && Path.Exists(target))) throw new IOException("Backup, recovery record or destination already exists.");
        await Stage(mux, job with { OutputPath = temp }, progress, token);
        bool released = false, logged = false, loadedNew = false;
        ReplacementJournal? journal = null;
        try
        {
            token.ThrowIfCancellationRequested();
            host.Check();
            journal = new(source, target, temp, source + ".subbs_bak", job.SourceId, WindowsFileOperations.Identity(temp), File.GetAttributes(source));
            released = true;
            await host.Release();
            if (!await WindowsFileOperations.WaitUnlocked(source, token))
            {
                await host.Rebuild();
                while (!await WindowsFileOperations.WaitUnlocked(source, token))
                {
                    var path = await host.Locked();
                    token.ThrowIfCancellationRequested();
                    if (path == null) throw new OperationCanceledException();
                    if (path == "") continue;
                    if (!Path.GetExtension(path).Equals(Path.GetExtension(target), StringComparison.OrdinalIgnoreCase) || Staging(path) || StringComparer.OrdinalIgnoreCase.Equals(target, path))
                        throw new IOException("Choose a new file with the same output extension.");
                    await host.Reload(source);
                    released = false;
                    File.Move(temp, path);
                    return path;
                }
            }
            host.Check();
            token.ThrowIfCancellationRequested();
            if (WindowsFileOperations.Identity(source) != journal.OriginalId || WindowsFileOperations.Identity(temp) != journal.OutputId)
                throw new IOException("Source or output changed before replacement.");
            if (Path.Exists(journal.Backup)) throw new IOException("Backup already exists.");
            journal.Write(root);
            logged = true;
            WindowsFileOperations.Swap(journal);
            MediaIdentity.Invalidate(source);
            MediaIdentity.Invalidate(target);
            await MediaIdentity.ComputeAsync(target, CancellationToken.None);
            loadedNew = true;
            await host.Reload(target);
            if (WindowsFileOperations.Identity(target) != journal.OutputId) throw new IOException("Output changed during reload.");
            journal = journal with { Committed = true };
            journal.Write(root);
        }
        catch
        {
            if (loadedNew) await host.ReleaseFailed();
            if (logged) (journal! with { Committed = false }).Resolve(root);
            if (released) await host.Reload(source);
            throw;
        }
        finally
        {
            if (!logged && File.Exists(temp) && (journal == null || WindowsFileOperations.Identity(temp) == journal.OutputId)) File.Delete(temp);
        }
        try { journal.Resolve(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A committed journal allows startup to retry backup cleanup. */ }
        return target;
    }
}
