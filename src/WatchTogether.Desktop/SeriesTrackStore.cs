using System.Text;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal sealed record SeriesTrackPreference(
    string? AudioLanguage = null,
    string? AudioLabel = null,
    string? SubtitleLanguage = null,
    string? SubtitleLabel = null,
    bool SubtitlesOff = false,
    string? CropGeometry = null,
    string? CropPreset = null,
    long Updated = 0);

internal sealed record SeriesTrackDocument(int Version, Dictionary<string, SeriesTrackPreference> Series);

internal static class SeriesTrackStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (long LastWriteTicks, Dictionary<string, SeriesTrackPreference> Entries)> Cache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static string StorePath(string storageRoot) =>
        Path.Combine(storageRoot, "series-tracks.json");

    internal static string? SeriesKey(string? mediaPathOrName)
    {
        if (string.IsNullOrWhiteSpace(mediaPathOrName)) return null;
        var ep = Episode.Parse(mediaPathOrName);
        if (ep.Number == null) return null;
        var stem = SeasonScanner.NormalizeStem(ep.Series);
        return stem.Length == 0 ? null : stem;
    }

    internal static void ResetCache()
    {
        lock (CacheLock)
            Cache.Clear();
    }

    internal static SeriesTrackPreference? Load(string storageRoot, string? seriesKey)
    {
        if (string.IsNullOrWhiteSpace(storageRoot) || string.IsNullOrWhiteSpace(seriesKey)) return null;
        var map = LoadMap(storageRoot);
        lock (CacheLock)
            return map.TryGetValue(seriesKey, out var pref) ? pref : null;
    }

    internal static void Save(string storageRoot, string seriesKey, SeriesTrackPreference pref)
    {
        if (string.IsNullOrWhiteSpace(storageRoot) || string.IsNullOrWhiteSpace(seriesKey)) return;
        var current = LoadMap(storageRoot);
        Dictionary<string, SeriesTrackPreference> updated;
        lock (CacheLock)
        {
            updated = new Dictionary<string, SeriesTrackPreference>(current, StringComparer.OrdinalIgnoreCase)
            {
                [seriesKey] = pref with { Updated = pref.Updated > 0 ? pref.Updated : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
            };
        }
        SaveMapAtomic(storageRoot, updated);
    }

    internal static SeriesTrackPreference Update(
        string storageRoot,
        string seriesKey,
        Func<SeriesTrackPreference, SeriesTrackPreference> updater)
    {
        var existing = Load(storageRoot, seriesKey) ?? new SeriesTrackPreference();
        var next = updater(existing) with { Updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        Save(storageRoot, seriesKey, next);
        return next;
    }

    private static Dictionary<string, SeriesTrackPreference> LoadMap(string storageRoot)
    {
        var path = StorePath(storageRoot);
        var cacheKey = PlaybackHistory.NormalizePathKey(storageRoot);
        var exists = File.Exists(path);
        long ticks = 0;
        if (exists)
        {
            try { ticks = File.GetLastWriteTimeUtc(path).Ticks; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
        }

        lock (CacheLock)
        {
            if (Cache.TryGetValue(cacheKey, out var cached) &&
                ((!exists && cached.LastWriteTicks == 0) || (exists && cached.LastWriteTicks == ticks)))
            {
                return cached.Entries;
            }
        }

        var entries = new Dictionary<string, SeriesTrackPreference>(StringComparer.OrdinalIgnoreCase);
        if (exists)
        {
            try
            {
                var doc = JsonSerializer.Deserialize<SeriesTrackDocument>(File.ReadAllText(path));
                if (doc?.Series != null)
                {
                    foreach (var (k, v) in doc.Series)
                    {
                        if (!string.IsNullOrWhiteSpace(k) && v != null)
                            entries[k] = v;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        lock (CacheLock)
            Cache[cacheKey] = (exists ? ticks : 0, entries);

        return entries;
    }

    private static void SaveMapAtomic(string storageRoot, Dictionary<string, SeriesTrackPreference> entries)
    {
        var path = StorePath(storageRoot);
        Directory.CreateDirectory(storageRoot);
        var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var doc = new SeriesTrackDocument(1, new Dictionary<string, SeriesTrackPreference>(entries, StringComparer.OrdinalIgnoreCase));
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }

        long ticks = 0;
        try { ticks = File.GetLastWriteTimeUtc(path).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        lock (CacheLock)
        {
            var copy = new Dictionary<string, SeriesTrackPreference>(entries, StringComparer.OrdinalIgnoreCase);
            Cache[PlaybackHistory.NormalizePathKey(storageRoot)] = (ticks, copy);
        }
    }
}
