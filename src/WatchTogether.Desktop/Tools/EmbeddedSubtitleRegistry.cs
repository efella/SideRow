using System.Security.Cryptography;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal static class EmbeddedSubtitleRegistry
{
    internal static string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WatchTogether", "embedded");
    internal sealed record Entry(string Path, string Hash);
    sealed record Record(string Identity, Entry[] Items);
    static string FileName(string video) => Path.Combine(Root, ReplacementJournal.Key(video) + ".json");
    static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    static Entry[] Entries(string video)
    {
        try
        {
            var path = FileName(video);
            if (!File.Exists(path)) return [];
            var saved = JsonSerializer.Deserialize<Record>(File.ReadAllText(path));
            return saved?.Identity == WindowsFileOperations.Identity(video) ? saved.Items : [];
        }
        catch (Exception) { return []; }
    }

    internal static bool Suppressed(string video, string path)
    {
        try { return Entries(video).Any(e => StringComparer.OrdinalIgnoreCase.Equals(e.Path, path) && Hash(path) == e.Hash); }
        catch (Exception) { return false; }
    }

    internal static bool Matches(Entry entry) => File.Exists(entry.Path) && Hash(entry.Path) == entry.Hash;

    internal static Entry[] Added(MuxJob job) => job.Tracks.Where(t => t.Enabled && !t.IsOriginal && t.TrackType == "subtitle"
        && t.SubtitleMode == "soft" && new[] { ".srt", ".ass", ".ssa", ".vtt" }.Contains(Path.GetExtension(t.SourcePath), StringComparer.OrdinalIgnoreCase))
        .Select(t => t.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !Suppressed(job.PrimaryInput, p))
        .Select(p => new Entry(p, Hash(p))).ToArray();

    internal static Entry[] Retained(MuxJob job) => job.Tracks.Any(t => t.IsOriginal && t.TrackType == "subtitle" && (!t.Enabled || t.SubtitleMode != "soft"))
        ? [] : Entries(job.PrimaryInput);

    internal static void Commit(string video, Entry[] retained, Entry[] added, int cleanup, Func<string, bool> shared)
    {
        if (added.Length == 0 && retained.Length == 0) return;
        Directory.CreateDirectory(Root);
        var path = FileName(video);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(new Record(WindowsFileOperations.Identity(video), [.. retained, .. added])));
        File.Move(temp, path, true);
        if (cleanup is not (1 or 2)) return;
        var folder = Path.GetDirectoryName(video)!;
        var others = Directory.GetFiles(folder).Where(p => !StringComparer.OrdinalIgnoreCase.Equals(p, video) && !MediaReplacement.Staging(p)
            && new[] { ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".ts" }.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase));
        var used = others.SelectMany(p => Sidecar.Find(p, true)).Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var local = Sidecar.Find(video, true).Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in added)
        {
            var file = entry.Path;
            if (!local.Contains(file) || used.Contains(file) || shared(file) || !File.Exists(file) || Hash(file) != entry.Hash) continue;
            WindowsFileOperations.Identity(file);
            if (cleanup == 1) WindowsRecycleBin.Move(file);
            else
            {
                var archive = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(file)!, "_original_subs"));
                if (!archive.Attributes.HasFlag(FileAttributes.ReparsePoint)) File.Move(file, Path.Combine(archive.FullName, Path.GetFileName(file)));
            }
        }
    }
}
