using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal sealed record ReplacementJournal(string Source, string Target, string Temp, string Backup,
    string OriginalId, string OutputId, FileAttributes Attributes, bool Committed = false)
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WatchTogether", "replacements");
    internal bool Same => StringComparer.OrdinalIgnoreCase.Equals(Source, Target);
    internal static string Key(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(source).ToUpperInvariant())));
    internal static FileStream Reserve(string root, string source)
    {
        Directory.CreateDirectory(root);
        return new FileStream(Path.Combine(root, Key(source) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }
    string Record(string root) => Path.Combine(root, Key(Source) + ".json");

    internal void Write(string root)
    {
        var path = Record(root);
        var pending = path + "." + Guid.NewGuid().ToString("N");
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(file, this);
            file.Flush(true);
        }
        File.Move(pending, path, Committed);
    }

    static bool Is(string path, string id) => File.Exists(path) && WindowsFileOperations.Identity(path) == id;
    internal void Resolve(string root)
    {
        // Never delete a name that now belongs to another file.
        if (Committed)
        {
            if (!Is(Target, OutputId)) throw new IOException("Committed output changed. Backup retained.");
            if (Is(Backup, OriginalId)) { WindowsFileOperations.Writable(Backup); File.Delete(Backup); }
        }
        else
        {
            if (Is(Backup, OriginalId))
            {
                if (Is(Target, OutputId))
                {
                    WindowsFileOperations.Writable(Target);
                    File.Move(Target, Temp);
                }
                File.Move(Backup, Source);
            }
            if (!Is(Source, OriginalId)) throw new IOException("Cannot restore source safely. Backup retained.");
            File.SetAttributes(Source, Attributes);
            if (Is(Temp, OutputId)) { WindowsFileOperations.Writable(Temp); File.Delete(Temp); }
        }
        if (!Committed) { MediaIdentity.Invalidate(Source); MediaIdentity.Invalidate(Target); }
        File.Delete(Record(root));
    }

    internal static int Recover(string root)
    {
        int pending = 0;
        if (!Directory.Exists(root)) return 0;
        string[] records;
        try { records = Directory.GetFiles(root, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 1; }
        foreach (var file in records)
        {
            try
            {
                var j = JsonSerializer.Deserialize<ReplacementJournal>(File.ReadAllText(file))!;
                if (j == null || !Path.IsPathFullyQualified(j.Source) || j.Record(root) != file ||
                    j.Backup != j.Source + ".subbs_bak" || j.Target != Path.ChangeExtension(j.Source, Path.GetExtension(j.Target)) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(j.Temp, MediaReplacement.TempName(j.Source, Path.GetExtension(j.Target)))) throw new InvalidDataException();
                using var lease = Reserve(root, j.Source);
                using var target = j.Same ? null : Reserve(root, j.Target);
                if (File.Exists(file) && JsonSerializer.Deserialize<ReplacementJournal>(File.ReadAllText(file)) == j) j.Resolve(root);
            }
            catch (Exception) { pending++; }
        }
        return pending;
    }
}
