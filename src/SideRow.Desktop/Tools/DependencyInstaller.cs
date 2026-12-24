using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal static partial class DependencyInstaller
{
    internal const string ZipName = "ffmpeg-master-latest-win64-lgpl.zip";
    const string Repo = "FFmpeg-Builds/FFmpeg-Builds";
    static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(2),
        DefaultRequestHeaders = { UserAgent = { new("SideRow", "1.0.0") } }
    };

    internal static string Checksum(string manifest, string asset)
    {
        var matches = Regex.Matches(manifest, @"(?m)^([a-fA-F0-9]{64}) [ *]" + Regex.Escape(asset) + @"\r?$");
        if (matches.Count != 1) throw new InvalidDataException("Missing or ambiguous release checksum.");
        return matches[0].Groups[1].Value.ToUpperInvariant();
    }

    internal static async Task<ToolPair> Install(string root, IProgress<(double Percent, string Text)> progress, CancellationToken cancel)
    {
        if (OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Install ffmpeg and ffprobe using your distribution package manager, then locate them in Preferences → Tools.");
        bool mac = OperatingSystem.IsMacOS();
        if (mac && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64)
            throw new PlatformNotSupportedException("Automatic setup requires Apple Silicon.");
        var assets = mac ? await MacRelease(progress, cancel) : new[] { await WindowsRelease(progress, cancel) };
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        var staging = Path.Combine(root, ".install-" + id);
        var stage = OperatingSystem.IsMacOS() ? Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)
            : Directory.CreateDirectory(staging);
        var target = Path.Combine(root, id);
        var archive = Path.Combine(stage.FullName, "download.zip");
        var payload = Path.Combine(stage.FullName, "bin");
        bool moved = false, activated = false;
        try
        {
            for (int i = 0; i < assets.Length; i++)
            {
                double span = 90d / assets.Length;
                await Download(mac ? MacHttp : Http, assets[i], archive, progress, i * span, span, cancel);
                progress.Report(((i + 1) * span, "Extracting verified binaries…"));
                if (mac) await ExtractMac(archive, payload, Path.GetFileNameWithoutExtension(assets[i].Url.LocalPath), cancel);
                else await Extract(archive, payload, cancel);
                File.Delete(archive);
            }
            progress.Report((97, mac ? "Checking versions and capabilities…" : "Checking license and capabilities…"));
            var pair = await DependencyManager.Verify(payload, !mac, cancel);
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

    static partial void UseTestRelease(ref byte[]? metadata);

    static async Task<(Uri Url, string Hash)> WindowsRelease(IProgress<(double Percent, string Text)> progress, CancellationToken cancel)
    {
        progress.Report((0, "Checking the latest LGPL release…"));
        byte[]? metadata = null;
        UseTestRelease(ref metadata);
        using var release = JsonDocument.Parse(metadata ?? await Http.GetByteArrayAsync($"https://api.github.com/repos/{Repo}/releases/latest", cancel));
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

        return zip;
    }

    static readonly HttpClient MacHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("https://ffmpeg.martin-riedl.de/"),
        Timeout = TimeSpan.FromMinutes(2)
    };

    static async Task<(Uri Url, string Hash)[]> MacRelease(IProgress<(double, string)> progress, CancellationToken cancel)
    {
        progress.Report((0, "Checking the latest Apple Silicon release…"));
        async Task<Uri> Resolve(string name)
        {
            using var response = await MacHttp.GetAsync($"redirect/latest/macos/arm64/release/{name}.zip",
                HttpCompletionOption.ResponseHeadersRead, cancel);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                response.Headers.Location is not { } location)
                throw new InvalidDataException("Missing FFmpeg release redirect.");
            var url = new Uri(response.RequestMessage!.RequestUri!, location);
            if (url.Scheme != "https" || url.Authority != MacHttp.BaseAddress!.Authority || url.UserInfo != "" ||
                !Regex.IsMatch(url.PathAndQuery, @"^/download/macos/arm64/[0-9]+_[a-zA-Z0-9._-]+/" + name + @"\.zip$") || url.Fragment != "")
                throw new InvalidDataException("Unexpected Apple Silicon release URL.");
            return url;
        }
        var encoder = await Resolve("ffmpeg");
        var probe = await Resolve("ffprobe");
        if (new Uri(encoder, ".") != new Uri(probe, "."))
            throw new InvalidDataException("Release changed during setup. Retry the download.");
        async Task<string> Digest(Uri url) => Checksum(await MacHttp.GetStringAsync(url.AbsoluteUri + ".sha256", cancel),
            Path.GetFileName(url.LocalPath));
        return [(encoder, await Digest(encoder)), (probe, await Digest(probe))];
    }

    static async Task Download(HttpClient client, (Uri Url, string Hash) zip, string archive,
        IProgress<(double, string)> progress, double start, double span, CancellationToken cancel)
    {
        using var response = await client.GetAsync(zip.Url, HttpCompletionOption.ResponseHeadersRead, cancel);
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
                progress.Report((start + (length > 0 ? span * total / length.Value : 0), $"{Path.GetFileName(zip.Url.LocalPath)}   ·   {mib:F1} MiB   ·   {mib / watch.Elapsed.TotalSeconds:F1} MiB/s"));
            }
            if (Convert.ToHexString(hash.GetHashAndReset()) != zip.Hash) throw new InvalidDataException("FFmpeg SHA-256 mismatch.");
        }
    }

    internal static async Task ExtractMac(string archive, string payload, string name, CancellationToken cancel)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (name is not ("ffmpeg" or "ffprobe")) throw new InvalidDataException("Unexpected tool name.");
        Directory.CreateDirectory(payload);
        using var zip = ZipFile.OpenRead(archive);
        var entries = zip.Entries.Where(e => e.FullName == name).ToArray();
        if (entries.Length != 1 || entries[0].Length is <= 0 or > 536870912)
            throw new InvalidDataException($"Unexpected {name} archive contents.");
        string dest = Path.Combine(payload, name);
        await using (var input = entries[0].Open())
        await using (var file = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await input.CopyToAsync(file, cancel);
            if (file.Length != entries[0].Length) throw new InvalidDataException("Incomplete extraction.");
        }
        ToolPlatform.RequireArm64(dest);
        File.SetUnixFileMode(dest, (UnixFileMode)0x1ed); // 0755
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
