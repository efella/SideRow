using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

internal sealed record PlaybackMemory(
    long Position,
    int Audio,
    int Subtitle,
    long AudioUs,
    long SubtitleUs,
    bool Watched = false,
    long Updated = 0,
    long Duration = 0);

internal readonly record struct PlaybackProgress(
    long Position,
    long Duration,
    bool Watched,
    long Updated)
{
    public bool IsInProgress => PlaybackHistory.IsInProgress(Position, Duration);
}

internal sealed record WatchedEntry(bool Watched, long Updated);
internal sealed record WatchedDocument(int Version, Dictionary<string, WatchedEntry> Entries);

internal static class PlaybackHistory
{
    public const double WatchedThreshold = 0.90;
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (long LastWriteTicks, Dictionary<string, WatchedEntry> Entries)> WatchedCache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static bool ShouldAutoMarkWatched(long positionMs, long durationMs, bool ended) =>
        ended || (durationMs > 0 && positionMs >= durationMs * WatchedThreshold);

    public static bool IsNearEnd(long positionMs, long durationMs) =>
        durationMs > 0 && (positionMs >= durationMs * WatchedThreshold || durationMs - positionMs <= 5000);

    public static bool IsInProgress(long positionMs, long durationMs) =>
        positionMs > 0 && (durationMs <= 0 || positionMs < durationMs * WatchedThreshold);

    public static long ComputeSavedPosition(long positionMs, long durationMs, bool completedNow) =>
        completedNow || positionMs <= 3000 || (durationMs > 0 && durationMs - positionMs <= 5000)
            ? 0
            : positionMs;

    public static string NormalizePathKey(string path)
    {
        var full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    public static string HistoryFilePath(string storageRoot, string source)
    {
        var info = new FileInfo(source);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")));
        return Path.Combine(storageRoot, "playback", key + ".json");
    }

    public static string WatchedIndexPath(string storageRoot) =>
        Path.Combine(storageRoot, "watched.json");

    internal static void ResetCache()
    {
        lock (CacheLock)
            WatchedCache.Clear();
    }

    public static PlaybackMemory? ReadMemory(string storageRoot, string mediaPath)
    {
        try
        {
            var file = HistoryFilePath(storageRoot, mediaPath);
            if (File.Exists(file))
                return JsonSerializer.Deserialize<PlaybackMemory>(File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return null;
    }

    private static Dictionary<string, WatchedEntry> LoadWatchedMap(string storageRoot)
    {
        var indexPath = WatchedIndexPath(storageRoot);
        var cacheKey = NormalizePathKey(storageRoot);
        var exists = File.Exists(indexPath);
        long ticks = 0;
        if (exists)
        {
            try { ticks = File.GetLastWriteTimeUtc(indexPath).Ticks; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
        }

        lock (CacheLock)
        {
            if (WatchedCache.TryGetValue(cacheKey, out var cached) &&
                ((!exists && cached.LastWriteTicks == 0) || (exists && cached.LastWriteTicks == ticks)))
            {
                return cached.Entries;
            }
        }

        var entries = new Dictionary<string, WatchedEntry>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (exists)
        {
            try
            {
                var doc = JsonSerializer.Deserialize<WatchedDocument>(File.ReadAllText(indexPath));
                if (doc?.Entries != null)
                {
                    foreach (var (k, v) in doc.Entries)
                    {
                        if (!string.IsNullOrWhiteSpace(k) && v != null)
                            entries[k] = v;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        lock (CacheLock)
            WatchedCache[cacheKey] = (exists ? ticks : 0, entries);

        return entries;
    }

    private static void SaveWatchedMapAtomic(string storageRoot, Dictionary<string, WatchedEntry> entries)
    {
        var indexPath = WatchedIndexPath(storageRoot);
        Directory.CreateDirectory(storageRoot);
        var tmp = $"{indexPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var doc = new WatchedDocument(1, new Dictionary<string, WatchedEntry>(entries, StringComparer.Ordinal));
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, indexPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }

        long ticks = 0;
        try { ticks = File.GetLastWriteTimeUtc(indexPath).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        lock (CacheLock)
        {
            var copy = new Dictionary<string, WatchedEntry>(entries,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            WatchedCache[NormalizePathKey(storageRoot)] = (ticks, copy);
        }
    }

    private static void WriteMemoryAtomic(string file, PlaybackMemory data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = $"{file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(data), new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    public static PlaybackProgress ReadProgress(string storageRoot, string mediaPath)
    {
        var mem = ReadMemory(storageRoot, mediaPath);
        WatchedEntry? entry = null;
        try
        {
            var map = LoadWatchedMap(storageRoot);
            var key = NormalizePathKey(mediaPath);
            lock (CacheLock)
                map.TryGetValue(key, out entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }

        long pos = mem?.Position ?? 0;
        long dur = mem?.Duration ?? 0;
        long memUpdated = mem?.Updated ?? 0;
        long entryUpdated = entry?.Updated ?? 0;
        long updated = Math.Max(memUpdated, entryUpdated);
        bool isWatched = entry != null && entryUpdated >= memUpdated
            ? entry.Watched
            : (mem?.Watched ?? false);

        if (isWatched && dur > 0 && pos >= dur * WatchedThreshold)
            pos = 0;

        return new PlaybackProgress(pos, dur, isWatched, updated);
    }

    public static void SavePlayback(string storageRoot, string mediaPath, PlaybackMemory data)
    {
        var file = HistoryFilePath(storageRoot, mediaPath);
        WriteMemoryAtomic(file, data);

        var key = NormalizePathKey(mediaPath);
        var current = LoadWatchedMap(storageRoot);
        bool needsIndexUpdate;
        Dictionary<string, WatchedEntry>? updatedCopy = null;
        lock (CacheLock)
        {
            var hasExisting = current.TryGetValue(key, out var existing);
            needsIndexUpdate = data.Watched
                ? (!hasExisting || !existing!.Watched || data.Updated > existing.Updated)
                : (hasExisting && existing!.Watched);
            if (needsIndexUpdate)
            {
                updatedCopy = new Dictionary<string, WatchedEntry>(current,
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                {
                    [key] = new WatchedEntry(data.Watched, data.Updated)
                };
            }
        }
        if (updatedCopy != null)
            SaveWatchedMapAtomic(storageRoot, updatedCopy);
    }

    public static void SetWatchedBatch(string storageRoot, IReadOnlyList<string> mediaPaths, bool isWatched, long? timestampMs = null)
    {
        if (mediaPaths.Count == 0) return;
        var now = timestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var current = LoadWatchedMap(storageRoot);
        Dictionary<string, WatchedEntry> updated;
        lock (CacheLock)
        {
            updated = new Dictionary<string, WatchedEntry>(current,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        foreach (var rawPath in mediaPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string full;
            try { full = Path.GetFullPath(rawPath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!seen.Add(full)) continue;

            var key = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
            updated[key] = new WatchedEntry(isWatched, now);

            if (!File.Exists(full)) continue;
            try
            {
                var memFile = HistoryFilePath(storageRoot, full);
                if (!File.Exists(memFile)) continue;
                var existing = JsonSerializer.Deserialize<PlaybackMemory>(File.ReadAllText(memFile));
                if (existing == null) continue;
                var nextPos = isWatched
                    ? 0
                    : (IsNearEnd(existing.Position, existing.Duration) ? 0 : existing.Position);
                WriteMemoryAtomic(memFile, existing with
                {
                    Position = nextPos,
                    Watched = isWatched,
                    Updated = now
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        if (seen.Count > 0)
            SaveWatchedMapAtomic(storageRoot, updated);
    }

    private static string HiddenSeriesPath(string storageRoot) => Path.Combine(storageRoot, "hidden-series.json");

    /// <summary>When each series was removed from Continue watching. It comes back once another episode is finished.</summary>
    public static Dictionary<string, long> ReadHiddenSeries(string storageRoot)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(HiddenSeriesPath(storageRoot))) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    public static void HideSeries(string storageRoot, string seriesId, long? timestampMs = null)
    {
        var hidden = ReadHiddenSeries(storageRoot);
        hidden[seriesId] = timestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            Directory.CreateDirectory(storageRoot);
            var temporary = HiddenSeriesPath(storageRoot) + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(hidden));
            File.Move(temporary, HiddenSeriesPath(storageRoot), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void ClearResumePosition(string storageRoot, string mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) return;
        try
        {
            var memFile = HistoryFilePath(storageRoot, mediaPath);
            if (!File.Exists(memFile)) return;
            var existing = JsonSerializer.Deserialize<PlaybackMemory>(File.ReadAllText(memFile));
            if (existing == null) return;
            WriteMemoryAtomic(memFile, existing with { Position = 0 });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }
}
