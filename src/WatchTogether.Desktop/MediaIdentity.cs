using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal static class MediaIdentity
{
    private sealed record Entry(long Length,long Modified,string Fingerprint);
    private static readonly Dictionary<string,Entry> cache=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private static readonly object gate=new();
    private static readonly Dictionary<string,long> generations=new(cache.Comparer);

    internal static void Invalidate(string path)
    {
        var key=Path.GetFullPath(path);
        lock(gate)
        {
            cache.Remove(key);
            generations[key]=generations.GetValueOrDefault(key)+1;
        }
    }

    private const int Edge=64*1024;

    internal static string Match(string local,string remote,string manifest,string otherManifest,
        long duration,long otherDuration,double fps,double otherFps)
    {
        if((manifest.Length==64 && manifest==otherManifest) || (local.Length==64 && local==remote)) return "Exact Match";
        if(local.Length!=64 || remote.Length!=64) return "Waiting";
        if(duration<=0 || otherDuration<=0 || Math.Abs(duration-otherDuration)>1500) return "Mismatch";
        if(fps<=0 || otherFps<=0) return "Mismatch";
        return Math.Abs(fps-otherFps)<=.050000001 ? "Compatible" : "Mismatch";
    }

    public static void Restore(string file)
    {
        try
        {
            if(!File.Exists(file)) return;
            var saved=JsonSerializer.Deserialize<Dictionary<string,Entry>>(File.ReadAllText(file));
            if(saved==null) return;
            lock(gate)
                foreach(var (path,e) in saved)
                    if(e?.Fingerprint is {Length:64} && Path.IsPathFullyQualified(path)) cache[path]=e;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) {}
    }

    public static void Save(string file)
    {
        lock(gate) try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp=file+"."+Environment.ProcessId+".tmp";
            File.WriteAllText(temp,JsonSerializer.Serialize(cache));
            File.Move(temp,file,true);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
    }

    public static string? Locate(string fingerprint, string episodeToken = "")
    {
        string[] paths;
        lock(gate) paths=cache.Where(kv=>kv.Value.Fingerprint==fingerprint).Select(kv=>kv.Key).ToArray();
        return paths.FirstOrDefault(p =>
            (episodeToken == "" || Episode.Parse(p).Token == episodeToken) && Cached(p) == fingerprint);
    }

    public static string Cached(string path)
    {
        try
        {
            var f=new FileInfo(path);
            if(f.Exists) lock(gate)
                if(cache.TryGetValue(f.FullName,out var item) && item.Length==f.Length &&
                    item.Modified==f.LastWriteTimeUtc.Ticks) return item.Fingerprint;
        }
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException) {}
        return "";
    }

    public static async Task<string> ComputeAsync(string movie,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path=Path.GetFullPath(movie);
        long generation;
        lock(gate) generation=generations.GetValueOrDefault(path);
        var hit=Cached(path);
        if(hit!="") return hit;
        await using var stream=new FileStream(movie,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.Asynchronous);
        var length=stream.Length;
        var stamp=File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        var data=new byte[8+(int)Math.Min(length,Edge*2)];
        BinaryPrimitives.WriteUInt64LittleEndian(data,(ulong)length);
        if(length<=Edge*2) await stream.ReadExactlyAsync(data.AsMemory(8),token).ConfigureAwait(false);
        else
        {
            await stream.ReadExactlyAsync(data.AsMemory(8,Edge),token).ConfigureAwait(false);
            stream.Position=length-Edge;
            await stream.ReadExactlyAsync(data.AsMemory(8+Edge,Edge),token).ConfigureAwait(false);
        }
        var result=Convert.ToHexString(SHA256.HashData(data));
        var f=new FileInfo(movie);
        if(!f.Exists || f.Length!=length || f.LastWriteTimeUtc!=stamp || stream.Length!=length ||
            File.GetLastWriteTimeUtc(stream.SafeFileHandle)!=stamp) throw new IOException("Media changed during identification.");
        token.ThrowIfCancellationRequested();
        lock(gate)
        {
            if(generations.GetValueOrDefault(path)!=generation) throw new IOException("Media was invalidated.");
            cache[path]=new(length,stamp.Ticks,result);
        }
        return result;
    }
}
