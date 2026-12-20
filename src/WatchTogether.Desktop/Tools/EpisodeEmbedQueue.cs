using System.Globalization;

namespace WatchTogether.Desktop;

// One prepared video lives until the peer requests the next episode or finishes.
internal sealed class EpisodeEmbedQueue : IDisposable
{
    string? temporary;
    string? identity;
    FileStream? marker;
    HashSet<string> consumers=[];
    internal void SetConsumers(string[] ids)=>consumers=ids.ToHashSet();
    internal void ReleaseConsumer(string id)
    {
        if(consumers.Remove(id) && consumers.Count==0) Dispose();
    }
    internal static string DirectoryPath { get; set; }=Path.Combine(ReplacementJournal.Root,"uploads");
    bool staging;
    internal static void RecoverUploads()
    {
        if(!Directory.Exists(DirectoryPath)) return;
        string[] files;
        try { files=Directory.GetFiles(DirectoryPath,"*.lease"); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return; }
        foreach(var file in files)
        {
            try
            {
                using(var stream=File.Open(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                {
                    using var reader=new BinaryReader(stream);
                    var path=reader.ReadString();
                    if (OperatingSystem.IsMacOS() && path == "pid")
                    {
                        if (MacFileOperations.Alive(reader.ReadInt32())) continue;
                        path = reader.ReadString();
                    }
                    var key=Path.GetFileNameWithoutExtension(path);
                    if(!key.StartsWith(".subbs-",StringComparison.Ordinal) || !Guid.TryParseExact(key[7..],"N",out _) ||
                        Path.GetFileName(file)!=key+".lease") continue;
                    if(File.Exists(path) && MediaReplacement.Staging(path) && (stream.Position==stream.Length || PlatformFiles.Identity(path)==reader.ReadString()))
                        File.Delete(path);
                }
                File.Delete(file);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or FormatException or ArgumentException) {}
        }
    }
    readonly CancellationTokenSource stop = new();
    internal CancellationToken Token => stop.Token;

    internal static string Extension(string video, int rule, bool embedding)
    {
        var ext = Path.GetExtension(video).ToLowerInvariant();
        return rule switch { 1 => ".mkv", 2 => ".mp4", _ when embedding && ext is ".ts" or ".webm" or ".avi" => ".mkv", _ => ext };
    }

    // Only read top-level atom headers. An MP4 with tail metadata still needs faststart.
    internal static bool FastStart(string video)
    {
        using var stream = File.OpenRead(video);
        Span<byte> header = stackalloc byte[8];
        while (stream.Length - stream.Position >= 8)
        {
            var start = stream.Position;
            stream.ReadExactly(header);
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
            if (header[4..].SequenceEqual("mdat"u8)) return false;
            bool moov = header[4..].SequenceEqual("moov"u8);
            if (size == 1)
            {
                if (stream.Length - stream.Position < 8) return false;
                stream.ReadExactly(header);
                size = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(header);
            }
            if (size < stream.Position - start || size > stream.Length - start) return false;
            if (moov) return true;
            stream.Position = start + size;
        }
        return false;
    }

    internal static string Language(string code)
    {
        try { return CultureInfo.GetCultureInfo(code).ThreeLetterISOLanguageName; }
        catch (CultureNotFoundException) { return "und"; }
    }

    internal async Task<string> Prepare(string video, string[] subtitles, AppPreferences options, Task<ToolPair?> discovery,
        Func<MuxCoordinator, MuxJob, Task<string>> replace, Action<double, string> progress)
    {
        var token = Token;
        token.ThrowIfCancellationRequested();
        Release();
        var ext = Extension(video, options.ContainerRule, subtitles.Length > 0);
        if (MediaReplacement.Staging(video)) throw new IOException("Only completed videos can be transferred.");
        if (subtitles.Length == 0 && Path.GetExtension(video).Equals(ext, StringComparison.OrdinalIgnoreCase) &&
            (options.ContainerRule != 2 || await Task.Run(() => FastStart(video), token))) return video;
        var mux = new MuxCoordinator(await discovery.WaitAsync(token) ?? throw new IOException("Install FFmpeg in Preferences → Tools before embedding."));
        var job = await mux.Open(video, token);
        foreach (var path in subtitles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var s = Sidecar.Describe(path);
            await mux.Add(job, new(path, Language(s.Language), s.Forced, s.Sdh), token);
        }
        job.OutputPath = Path.Combine(Path.GetDirectoryName(video)!, $".subbs-{Guid.NewGuid():N}{ext}");
        if (options.ReplaceMerged) return await replace(mux, job);
        Directory.CreateDirectory(DirectoryPath);
        marker=File.Open(Path.Combine(DirectoryPath,Path.GetFileNameWithoutExtension(job.OutputPath)+".lease"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        staging=true;
        try
        {
            using var writer=new BinaryWriter(marker,System.Text.Encoding.UTF8,true);
            if (OperatingSystem.IsMacOS()) { writer.Write("pid"); writer.Write(Environment.ProcessId); }
            writer.Write(job.OutputPath);
            marker.Flush(true);
            await MediaReplacement.Stage(mux, job, progress, token);
            temporary = job.OutputPath;
            identity = PlatformFiles.Identity(temporary);
            writer.Write(identity);marker.Flush(true);
            token.ThrowIfCancellationRequested();
            return temporary;
        }
        finally
        {
            staging=false;
            if(token.IsCancellationRequested) Cleanup();
        }
    }

    void Release()
    {
        if (temporary!=null && File.Exists(temporary) && PlatformFiles.Identity(temporary) == identity) File.Delete(temporary);
        temporary = null;
        if(marker!=null)
        {
            var name=marker.Name;
            marker.Dispose();
            marker=null;
            File.Delete(name);
        }
    }

    public void Dispose()
    {
        if(stop.IsCancellationRequested) return;
        stop.Cancel();
        consumers.Clear();
        if(!staging) Cleanup();
    }

    void Cleanup()
    {
        try { Release(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _ = RetryRelease(); }
    }

    async Task RetryRelease()
    {
        for (int i = 0; i < 8; i++)
        {
            await Task.Delay(400);
            try { Release(); return; }
            catch (Exception) { }
        }
    }
}
