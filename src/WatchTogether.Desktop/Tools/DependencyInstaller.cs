using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal static class DependencyInstaller
{
    internal const string ZipName = "ffmpeg-master-latest-win64-lgpl.zip";
    const string Repo = "FFmpeg-Builds/FFmpeg-Builds";
    static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(2),
        DefaultRequestHeaders = { UserAgent = { new("WatchTogether", "4.5.0") } }
    };

    internal static string Checksum(string manifest, string asset)
    {
        var matches = Regex.Matches(manifest, @"(?m)^([a-fA-F0-9]{64}) [ *]" + Regex.Escape(asset) + @"\r?$");
        if (matches.Count != 1) throw new InvalidDataException("Missing or ambiguous release checksum.");
        return matches[0].Groups[1].Value.ToUpperInvariant();
    }

    internal static async Task<ToolPair> Install(string root, IProgress<(double Percent, string Text)> progress, CancellationToken cancel)
    {
        progress.Report((0, "Checking the latest LGPL release…"));
        using var release = JsonDocument.Parse(await Http.GetByteArrayAsync($"https://api.github.com/repos/{Repo}/releases/latest", cancel));
        var assets = release.RootElement.GetProperty("assets");
        (Uri Url, string Hash) Asset(string name)
        {
            var asset = assets.EnumerateArray().Single(a => a.GetProperty("name").GetString() == name);
            var uri = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            var digest = asset.GetProperty("digest").GetString() ?? "";
            if (uri.Scheme != "https" || uri.Host != "github.com" || !uri.AbsolutePath.StartsWith($"/{Repo}/releases/download/", StringComparison.Ordinal)
                || !uri.AbsolutePath.EndsWith("/" + name, StringComparison.Ordinal) || !Regex.IsMatch(digest, "^sha256:[0-9a-f]{64}$"))
                throw new InvalidDataException("Unexpected release asset.");
            return (uri, digest[7..].ToUpperInvariant());
        }
        var manifest = Asset("checksums.sha256");
        var zip = Asset(ZipName);
        var bytes = await Http.GetByteArrayAsync(manifest.Url, cancel);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != manifest.Hash ||
            Checksum(System.Text.Encoding.UTF8.GetString(bytes), ZipName) != zip.Hash)
            throw new InvalidDataException("Release changed or checksum mismatch. Retry the download.");

        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        var stage = Directory.CreateDirectory(Path.Combine(root, ".install-" + id));
        var target = Path.Combine(root, id);
        var archive = Path.Combine(stage.FullName, "download.zip");
        var payload = Path.Combine(stage.FullName, "bin");
        bool moved = false, activated = false;
        try
        {
            using var response = await Http.GetAsync(zip.Url, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            await using (var input = await response.Content.ReadAsStreamAsync(cancel))
            await using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var watch = Stopwatch.StartNew();
                byte[] buffer = new byte[131072];
                long total = 0, last = 0;
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    idle.CancelAfter(TimeSpan.FromSeconds(45));
                    int count = await input.ReadAsync(buffer, idle.Token);
                    if (count == 0) break;
                    total += count;
                    if (total > 512L * 1024 * 1024) throw new InvalidDataException("Unexpected archive size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancel);
                    if (watch.ElapsedMilliseconds - last < 150) continue;
                    last = watch.ElapsedMilliseconds;
                    var mib = total / 1048576d;
                    progress.Report((length > 0 ? 90d * total / length.Value : 0, $"{mib:F1} MiB   ·   {mib / watch.Elapsed.TotalSeconds:F1} MiB/s"));
                }
                if (Convert.ToHexString(hash.GetHashAndReset()) != zip.Hash) throw new InvalidDataException("FFmpeg SHA-256 mismatch.");
            }
            progress.Report((92, "Extracting verified binaries…"));
            await Extract(archive, payload, cancel);
            progress.Report((97, "Checking license and capabilities…"));
            var pair = await DependencyManager.Verify(payload, true, cancel);
            var pointer = Path.Combine(stage.FullName, "active");
            await File.WriteAllTextAsync(pointer, id, cancel);
            cancel.ThrowIfCancellationRequested();
            Directory.Move(payload, target);
            moved = true;
            File.Move(pointer, Path.Combine(root, "active"), true);
            activated = true;
            return pair with { Ffmpeg = ToolPlatform.Encoder(target), Ffprobe = ToolPlatform.Probe(target) };
        }
        finally
        {
            if (moved && !activated) Directory.Delete(target, true);
            stage.Delete(true);
        }
    }

    internal static async Task Extract(string archive, string payload, CancellationToken cancel)
    {
        Directory.CreateDirectory(payload);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var dest in new[] { ToolPlatform.Encoder(payload), ToolPlatform.Probe(payload) })
        {
            // Fixed destination names only. Never resolve a path supplied by the ZIP.
            var entries = zip.Entries.Where(e => Regex.IsMatch(e.FullName, @"^[A-Za-z0-9_-][A-Za-z0-9_.-]*/bin/" + Regex.Escape(Path.GetFileName(dest)) + "$")).ToArray();
            if (entries.Length != 1 || entries[0].Length is <= 0 or > 536870912) throw new InvalidDataException("Unexpected FFmpeg archive contents.");
            await using var input = entries[0].Open();
            await using var file = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(file, cancel);
            if (file.Length != entries[0].Length) throw new InvalidDataException("Incomplete extraction.");
        }
    }
}
