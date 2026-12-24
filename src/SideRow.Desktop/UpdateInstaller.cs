using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SideRow.Desktop;

internal enum UpdateInstallKind
{
    Unsupported,
    MicrosoftStore,
    WindowsInstaller,
    WindowsPortable,
    WindowsPortableReadOnly,
    MacAppBundle,
    MacAppBundleReadOnly,
    MacUnsupportedLocation,
    LinuxAppImage,
    LinuxAppImageReadOnly
}

internal sealed record UpdateInstallPlan(
    UpdateInstallKind Kind,
    bool CanAutoUpdate,
    UpdateAsset? PackageAsset,
    UpdateAsset? ChecksumsAsset,
    string? TargetPath,
    string? Subtext);

internal readonly record struct UpdateDownloadProgress(long BytesReceived, long? TotalBytes);

internal sealed record PreparedUpdate(
    UpdateInstallKind Kind,
    string Version,
    string StagingDirectory,
    string PackagePath,
    string? ExtractedDirectory,
    string? TargetPath,
    string? ScriptPath);

internal sealed class UpdateChecksumException(string message) : IOException(message);

internal static class UpdateInstaller
{
    private const long MaxChecksumsBytes = 1024L * 1024L;
    private const long MaxPackageBytes = 1024L * 1024L * 1024L;
    private const int MaxRedirects = 5;
    private static string ChecksumFailureMessage => Localization.Loc.Instance["updater.checksumFailed"];
    private static string MacWritableSubtext => Localization.Loc.Instance["updater.macWritableSubtext"];
    private static string MacReadOnlySubtext => Localization.Loc.Instance["updater.macReadOnlySubtext"];
    private static string MacUnsupportedSubtext => Localization.Loc.Instance["updater.macUnsupportedSubtext"];
    private static string LinuxWritableSubtext => Localization.Loc.Instance["updater.linuxWritableSubtext"];
    private static string LinuxReadOnlySubtext => Localization.Loc.Instance["updater.linuxReadOnlySubtext"];
    private static string MicrosoftStoreSubtext => Localization.Loc.Instance["updater.storeManaged"];
    private static string WinPortableWritableSubtext => Localization.Loc.Instance["updater.winPortableWritableSubtext"];
    private static string WinPortableReadOnlySubtext => Localization.Loc.Instance["updater.winPortableReadOnlySubtext"];

    private static readonly Regex Sha256LineRegex = new(@"^([0-9a-fA-F]{64}) ([ *])(.+)$", RegexOptions.Compiled);
    private static readonly Regex SafeVersionRegex = new(@"^[0-9A-Za-z._-]+\z", RegexOptions.Compiled);

    private static readonly HttpClient DownloadClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static string DefaultStagingRoot => Path.Combine(Path.GetTempPath(), "SideRow-Update");

    internal static void CleanupStaleStaging(string? stagingRoot = null)
    {
        var root = stagingRoot ?? DefaultStagingRoot;
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
            {
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var file in Directory.GetFiles(root))
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool IsDirectoryWritable(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) return false;
        var probe = Path.Combine(directoryPath, $".sr-write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static (bool Eligible, string? BundlePath, string? ParentDirectory, string? Reason) EvaluateMacBundleLocation(
        string baseDirectory,
        Func<string, bool>? isDirectoryWritable = null)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return (false, null, null, "not-bundle");

        var normalized = baseDirectory.Replace('\\', '/').TrimEnd('/');
        if (!normalized.StartsWith('/'))
            return (false, null, null, "not-bundle");

        if (normalized.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "translocation");

        if (normalized.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "mounted-volume");

        const string marker = "/Contents/MacOS";
        var markerIndex = normalized.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
            return (false, null, null, "not-bundle");

        var afterMarker = markerIndex + marker.Length;
        if (afterMarker < normalized.Length && normalized[afterMarker] != '/')
            return (false, null, null, "not-bundle");

        var bundlePath = normalized[..markerIndex];
        if (!bundlePath.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "not-bundle");

        if (bundlePath.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "translocation");

        if (bundlePath.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "mounted-volume");

        var lastSlash = bundlePath.LastIndexOf('/');
        if (lastSlash < 0)
            return (false, null, null, "not-bundle");

        var parentDir = lastSlash == 0 ? "/" : bundlePath[..lastSlash];
        var writableCheck = isDirectoryWritable ?? IsDirectoryWritable;
        if (!writableCheck(parentDir) || !writableCheck(bundlePath))
            return (false, bundlePath, parentDir, "read-only");

        return (true, bundlePath, parentDir, null);
    }

    internal static (bool Eligible, string? AppImagePath, string? ParentDirectory, string? Reason) EvaluateLinuxAppImageLocation(
        string? appImageEnv,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? isDirectoryWritable = null)
    {
        if (string.IsNullOrWhiteSpace(appImageEnv))
            return (false, null, null, "not-appimage");

        var normalized = appImageEnv.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/'))
            return (false, null, null, "not-appimage");

        var exists = fileExists ?? File.Exists;
        if (!exists(normalized))
            return (false, normalized, null, "missing-appimage");

        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash < 0)
            return (false, normalized, null, "not-appimage");

        var parentDir = lastSlash == 0 ? "/" : normalized[..lastSlash];
        var writable = isDirectoryWritable ?? IsDirectoryWritable;
        if (!writable(parentDir))
            return (false, normalized, parentDir, "read-only");

        return (true, normalized, parentDir, null);
    }

    internal static UpdateInstallPlan ResolvePlan(
        UpdateRelease release,
        OSPlatform? os = null,
        Architecture? arch = null,
        string? baseDirectory = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? isDirectoryWritable = null,
        bool? isStorePackaged = null,
        string? appImagePath = null)
    {
        if (isStorePackaged ?? StorePackage.IsPackaged)
            return new(UpdateInstallKind.MicrosoftStore, false, null, null, null, MicrosoftStoreSubtext);

        var platform = os ?? (OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux);
        var architecture = arch ?? RuntimeInformation.ProcessArchitecture;
        var baseDir = baseDirectory ?? AppContext.BaseDirectory;
        var exists = fileExists ?? File.Exists;
        var writable = isDirectoryWritable ?? IsDirectoryWritable;

        var checksums = release.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, "SHA256SUMS", StringComparison.Ordinal) &&
            UpdateChecker.IsTrustedDownloadUrl(a.DownloadUrl));

        if (platform == OSPlatform.Windows)
        {
            if (architecture != Architecture.X64)
                return new(UpdateInstallKind.Unsupported, false, null, checksums, null, null);

            if (exists(Path.Combine(baseDir, "unins000.exe")))
            {
                var setupName = $"SideRow-{release.Version}-win-x64-Setup.exe";
                var setup = FindTrustedAsset(release.Assets, setupName);
                var canAuto = setup != null && checksums != null;
                return new(UpdateInstallKind.WindowsInstaller, canAuto, setup, checksums, baseDir, null);
            }

            if (!exists(Path.Combine(baseDir, "SideRow.Desktop.exe")))
                return new(UpdateInstallKind.Unsupported, false, null, checksums, null, null);

            if (!writable(baseDir))
                return new(UpdateInstallKind.WindowsPortableReadOnly, false, null, checksums, baseDir, WinPortableReadOnlySubtext);

            var zipName = $"SideRow-{release.Version}-win-x64.zip";
            var zip = FindTrustedAsset(release.Assets, zipName);
            var canPortable = zip != null && checksums != null;
            return new(UpdateInstallKind.WindowsPortable, canPortable, zip, checksums, baseDir, canPortable ? WinPortableWritableSubtext : null);
        }

        if (platform == OSPlatform.OSX)
        {
            if (architecture != Architecture.Arm64)
                return new(UpdateInstallKind.Unsupported, false, null, checksums, null, null);

            var macZip = SelectMacPackageAsset(release.Assets, release.Version);
            var mac = EvaluateMacBundleLocation(baseDir, writable);
            if (!mac.Eligible)
            {
                if (mac.Reason == "read-only" && macZip != null && checksums != null)
                    return new(UpdateInstallKind.MacAppBundleReadOnly, true, macZip, checksums, mac.BundlePath, MacReadOnlySubtext);
                return new(UpdateInstallKind.MacUnsupportedLocation, false, null, checksums, mac.BundlePath, MacUnsupportedSubtext);
            }

            var canMac = macZip != null && checksums != null;
            return new(UpdateInstallKind.MacAppBundle, canMac, macZip, checksums, mac.BundlePath, canMac ? MacWritableSubtext : null);
        }

        if (platform == OSPlatform.Linux)
        {
            if (architecture != Architecture.X64)
                return new(UpdateInstallKind.Unsupported, false, null, checksums, null, null);

            var appImage = SelectLinuxPackageAsset(release.Assets, release.Version);
            if (appImage == null || checksums == null)
                return new(UpdateInstallKind.Unsupported, false, null, checksums, null, null);

            var envPath = appImagePath ?? Environment.GetEnvironmentVariable("APPIMAGE");
            var linux = EvaluateLinuxAppImageLocation(envPath, exists, writable);
            if (linux.Eligible)
                return new(UpdateInstallKind.LinuxAppImage, true, appImage, checksums, linux.AppImagePath, LinuxWritableSubtext);

            return new(UpdateInstallKind.LinuxAppImageReadOnly, true, appImage, checksums, linux.AppImagePath, LinuxReadOnlySubtext);
        }

        return new(UpdateInstallKind.Unsupported, false, null, checksums, null, null);
    }

    internal static UpdateAsset? SelectLinuxPackageAsset(IReadOnlyList<UpdateAsset> assets, string version)
    {
        var exactName = $"SideRow-{version}-linux-x64.AppImage";
        var exact = FindTrustedAsset(assets, exactName);
        if (exact != null) return exact;
        return assets.FirstOrDefault(a =>
            a.Name.EndsWith("-linux-x64.AppImage", StringComparison.OrdinalIgnoreCase) &&
            UpdateChecker.IsTrustedDownloadUrl(a.DownloadUrl));
    }

    internal static UpdateAsset? SelectMacPackageAsset(IReadOnlyList<UpdateAsset> assets, string version)
    {
        var zipName = $"SideRow-{version}-macos-arm64.zip";
        var exactZip = FindTrustedAsset(assets, zipName);
        if (exactZip != null) return exactZip;
        return assets.FirstOrDefault(a =>
            a.Name.EndsWith("-macos-arm64.zip", StringComparison.OrdinalIgnoreCase) &&
            UpdateChecker.IsTrustedDownloadUrl(a.DownloadUrl));
    }

    private static UpdateAsset? FindTrustedAsset(IReadOnlyList<UpdateAsset> assets, string exactName) =>
        assets.FirstOrDefault(a =>
            string.Equals(a.Name, exactName, StringComparison.Ordinal) &&
            UpdateChecker.IsTrustedDownloadUrl(a.DownloadUrl));

    internal static bool TryParseSha256Sums(string content, string expectedFileName, out byte[] expectedHash, out string? error)
    {
        expectedHash = [];
        error = null;

        if (!UpdateChecker.IsSafeAssetFileName(expectedFileName))
        {
            error = "Invalid expected asset filename.";
            return false;
        }

        byte[]? found = null;
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            var match = Sha256LineRegex.Match(line);
            if (!match.Success) continue;

            var fileName = match.Groups[3].Value;
            if (fileName.StartsWith("./", StringComparison.Ordinal))
                fileName = fileName[2..];

            if (!UpdateChecker.IsSafeAssetFileName(fileName))
                continue;

            if (!string.Equals(fileName, expectedFileName, StringComparison.Ordinal))
                continue;

            if (found != null)
            {
                error = "Ambiguous checksum entry in SHA256SUMS.";
                return false;
            }

            found = Convert.FromHexString(match.Groups[1].Value);
        }

        if (found == null)
        {
            error = "Checksum entry not found in SHA256SUMS.";
            return false;
        }

        expectedHash = found;
        return true;
    }

    internal static async Task<bool> VerifyFileSha256Async(string filePath, byte[] expectedHash, CancellationToken token)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        var actual = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        return actual.Length == expectedHash.Length && CryptographicOperations.FixedTimeEquals(actual, expectedHash);
    }

    internal static async Task<(string StagingDir, string PackagePath)> DownloadAndVerifyAsync(
        UpdateRelease release,
        UpdateInstallPlan plan,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken token,
        HttpClient? httpClient = null,
        string? stagingRoot = null,
        Action? onVerifying = null)
    {
        if (!plan.CanAutoUpdate || plan.PackageAsset == null || plan.ChecksumsAsset == null)
            throw new InvalidOperationException("No auto-updatable release asset available.");

        if (string.IsNullOrWhiteSpace(release.Version) || release.Version is "." or ".." || !SafeVersionRegex.IsMatch(release.Version))
            throw new InvalidDataException("Invalid release version.");

        if (!UpdateChecker.IsSafeAssetFileName(plan.PackageAsset.Name))
            throw new InvalidDataException("Invalid release package filename.");

        var client = httpClient ?? DownloadClient;
        var root = stagingRoot ?? DefaultStagingRoot;
        var stagingDir = Path.Combine(root, release.Version);
        if (Directory.Exists(stagingDir))
        {
            try { Directory.Delete(stagingDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Directory.CreateDirectory(stagingDir);

        var partPath = Path.Combine(stagingDir, plan.PackageAsset.Name + ".part");
        var finalPath = Path.Combine(stagingDir, plan.PackageAsset.Name);

        try
        {
            string sumsContent;
            using (var sumsTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                sumsTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var sumsResponse = await SendWithValidatedRedirectsAsync(client, plan.ChecksumsAsset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, sumsTimeout.Token).ConfigureAwait(false);
                sumsResponse.EnsureSuccessStatusCode();
                await using var sumsStream = await sumsResponse.Content.ReadAsStreamAsync(sumsTimeout.Token).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var smallBuffer = new byte[8192];
                while (true)
                {
                    var read = await sumsStream.ReadAsync(smallBuffer, sumsTimeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (ms.Length + read > MaxChecksumsBytes)
                        throw new UpdateChecksumException(ChecksumFailureMessage);
                    ms.Write(smallBuffer, 0, read);
                }
                sumsContent = Encoding.UTF8.GetString(ms.ToArray());
            }

            if (!TryParseSha256Sums(sumsContent, plan.PackageAsset.Name, out var expectedHash, out _))
                throw new UpdateChecksumException(ChecksumFailureMessage);

            using (var response = await SendWithValidatedRedirectsAsync(client, plan.PackageAsset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength is > 0
                    ? response.Content.Headers.ContentLength
                    : (plan.PackageAsset.Size > 0 ? plan.PackageAsset.Size : null);

                progress?.Report(new UpdateDownloadProgress(0, totalBytes));

                await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                {
                    var buffer = new byte[131072];
                    long totalRead = 0;
                    long lastReportedMs = 0;
                    var watch = Stopwatch.StartNew();

                    while (true)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                        idle.CancelAfter(TimeSpan.FromSeconds(60));
                        var count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                        if (count == 0) break;

                        totalRead += count;
                        if (totalRead > MaxPackageBytes)
                            throw new InvalidDataException("Downloaded update exceeded maximum allowed size.");

                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        if (watch.ElapsedMilliseconds - lastReportedMs >= 120)
                        {
                            lastReportedMs = watch.ElapsedMilliseconds;
                            progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes));
                        }
                    }

                    progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes));
                }
            }

            onVerifying?.Invoke();
            var verified = await VerifyFileSha256Async(partPath, expectedHash, token).ConfigureAwait(false);
            if (!verified)
                throw new UpdateChecksumException(ChecksumFailureMessage);

            File.Move(partPath, finalPath, overwrite: true);
            return (stagingDir, finalPath);
        }
        catch
        {
            TryDeleteFile(partPath);
            TryDeleteFile(finalPath);
            throw;
        }
    }

    private static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient client,
        Uri initialUrl,
        HttpCompletionOption completionOption,
        CancellationToken token)
    {
        var current = initialUrl;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!UpdateChecker.IsTrustedDownloadUrl(current))
                throw new InvalidDataException("Untrusted download redirect.");

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("SideRow/" + UpdateChecker.CurrentVersion);
            var response = await client.SendAsync(request, completionOption, token).ConfigureAwait(false);

            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location == null)
                    throw new InvalidDataException("Download redirect missing Location header.");
                if (hop == MaxRedirects)
                    throw new InvalidDataException("Too many download redirects.");
                current = new Uri(current, location);
                if (!UpdateChecker.IsTrustedDownloadUrl(current))
                    throw new InvalidDataException("Untrusted download redirect.");
                continue;
            }

            return response;
        }

        throw new InvalidDataException("Too many download redirects.");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void SafeExtractZip(string zipPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var entryDest = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!entryDest.StartsWith(fullDest, comparison))
                throw new InvalidDataException($"Unsafe archive entry path: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(entryDest);
            }
            else
            {
                var parent = Path.GetDirectoryName(entryDest);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                entry.ExtractToFile(entryDest, overwrite: true);
            }
        }
    }

    internal static string? FindWindowsPortablePayloadRoot(string extractedDir)
    {
        if (File.Exists(Path.Combine(extractedDir, "SideRow.Desktop.exe")))
            return extractedDir;

        var subDirs = Directory.GetDirectories(extractedDir);
        if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "SideRow.Desktop.exe")))
            return subDirs[0];

        return null;
    }

    internal static bool VerifyMacInfoPlistVersion(string plistXml, string expectedVersion)
    {
        try
        {
            var expected = expectedVersion.Split('-')[0];
            var doc = XDocument.Parse(plistXml);
            var dict = doc.Root?.Element("dict");
            if (dict == null) return false;

            var elements = dict.Elements().ToList();
            for (var i = 0; i < elements.Count - 1; i++)
            {
                if (elements[i].Name == "key" &&
                    string.Equals(elements[i].Value.Trim(), "CFBundleShortVersionString", StringComparison.Ordinal))
                {
                    return elements[i + 1].Name == "string" &&
                        string.Equals(elements[i + 1].Value.Trim(), expected, StringComparison.Ordinal);
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or ArgumentException)
        {
            return false;
        }
    }

    internal static string QuotePosix(string value) =>
        "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    internal static string QuotePowerShell(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    internal static string BuildMacSwapScript(
        int oldPid,
        string targetAppPath,
        string stagedAppPath,
        string stagingDir,
        string zipStagingDir,
        string scriptPath,
        bool relaunch = true)
    {
        var backupAppPath = targetAppPath.TrimEnd('/') + ".update-backup";
        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("OLD_PID=").Append(oldPid).Append('\n');
        sb.Append("TARGET_APP=").Append(QuotePosix(targetAppPath)).Append('\n');
        sb.Append("STAGED_APP=").Append(QuotePosix(stagedAppPath)).Append('\n');
        sb.Append("BACKUP_APP=").Append(QuotePosix(backupAppPath)).Append('\n');
        sb.Append("STAGING_DIR=").Append(QuotePosix(stagingDir)).Append('\n');
        sb.Append("ZIP_STAGING=").Append(QuotePosix(zipStagingDir)).Append('\n');
        sb.Append("SCRIPT_PATH=").Append(QuotePosix(scriptPath)).Append('\n');
        sb.Append("cleanup() {\n");
        sb.Append("  rm -f \"$SCRIPT_PATH\"\n");
        sb.Append("}\n");
        sb.Append("trap cleanup EXIT\n");
        sb.Append("i=0\n");
        sb.Append("while kill -0 \"$OLD_PID\" 2>/dev/null; do\n");
        sb.Append("  i=$((i + 1))\n");
        sb.Append("  if [ \"$i\" -ge 150 ]; then\n");
        sb.Append("    exit 1\n");
        sb.Append("  fi\n");
        sb.Append("  sleep 0.1\n");
        sb.Append("done\n");
        sb.Append("rm -rf \"$BACKUP_APP\" 2>/dev/null || true\n");
        sb.Append("mv \"$TARGET_APP\" \"$BACKUP_APP\" || exit 1\n");
        sb.Append("if ! mv \"$STAGED_APP\" \"$TARGET_APP\"; then\n");
        sb.Append("  rm -rf \"$TARGET_APP\" 2>/dev/null || true\n");
        sb.Append("  mv \"$BACKUP_APP\" \"$TARGET_APP\" 2>/dev/null || true\n");
        sb.Append("  exit 1\n");
        sb.Append("fi\n");
        sb.Append("rm -rf \"$BACKUP_APP\" \"$STAGING_DIR\" \"$ZIP_STAGING\" 2>/dev/null || true\n");
        if (relaunch)
        {
            sb.Append("open -n \"$TARGET_APP\" || open -n -a \"$TARGET_APP\" || true\n");
        }
        return sb.ToString();
    }

    internal static string BuildLinuxAppImageSwapScript(
        int oldPid,
        string targetAppImage,
        string stagedAppImage,
        string stagingDir,
        string scriptPath,
        bool relaunch = true)
    {
        var backupPath = targetAppImage + ".update-backup";
        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("OLD_PID=").Append(oldPid).Append('\n');
        sb.Append("TARGET=").Append(QuotePosix(targetAppImage)).Append('\n');
        sb.Append("STAGED=").Append(QuotePosix(stagedAppImage)).Append('\n');
        sb.Append("BACKUP=").Append(QuotePosix(backupPath)).Append('\n');
        sb.Append("STAGING_DIR=").Append(QuotePosix(stagingDir)).Append('\n');
        sb.Append("SCRIPT_PATH=").Append(QuotePosix(scriptPath)).Append('\n');
        sb.Append("cleanup() {\n");
        sb.Append("  rm -f \"$SCRIPT_PATH\"\n");
        sb.Append("}\n");
        sb.Append("trap cleanup EXIT\n");
        sb.Append("i=0\n");
        sb.Append("while kill -0 \"$OLD_PID\" 2>/dev/null; do\n");
        sb.Append("  i=$((i + 1))\n");
        sb.Append("  if [ \"$i\" -ge 150 ]; then\n");
        sb.Append("    exit 1\n");
        sb.Append("  fi\n");
        sb.Append("  sleep 0.1\n");
        sb.Append("done\n");
        sb.Append("rm -f \"$BACKUP\" 2>/dev/null || true\n");
        sb.Append("mv \"$TARGET\" \"$BACKUP\" || exit 1\n");
        sb.Append("if ! cp \"$STAGED\" \"$TARGET\"; then\n");
        sb.Append("  rm -f \"$TARGET\" 2>/dev/null || true\n");
        sb.Append("  mv \"$BACKUP\" \"$TARGET\" 2>/dev/null || true\n");
        sb.Append("  exit 1\n");
        sb.Append("fi\n");
        sb.Append("chmod 0755 \"$TARGET\" || true\n");
        sb.Append("rm -f \"$BACKUP\" 2>/dev/null || true\n");
        sb.Append("rm -rf \"$STAGING_DIR\" 2>/dev/null || true\n");
        if (relaunch)
        {
            sb.Append("nohup \"$TARGET\" </dev/null >/dev/null 2>&1 &\n");
        }
        return sb.ToString();
    }

    internal static string BuildWindowsPortableSwapScript(
        int oldPid,
        string appDir,
        string stagedDir,
        string cleanupDir,
        string scriptPath,
        bool relaunch = true)
    {
        var backupName = $".sr-update-backup-{oldPid}";
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.Append("$oldPid = ").Append(oldPid).AppendLine();
        sb.Append("$appDir = ").Append(QuotePowerShell(appDir)).AppendLine();
        sb.Append("$stagedDir = ").Append(QuotePowerShell(stagedDir)).AppendLine();
        sb.Append("$cleanupDir = ").Append(QuotePowerShell(cleanupDir)).AppendLine();
        sb.Append("$scriptPath = ").Append(QuotePowerShell(scriptPath)).AppendLine();
        sb.Append("$backupName = ").Append(QuotePowerShell(backupName)).AppendLine();
        sb.AppendLine("$backupDir = Join-Path $appDir $backupName");
        sb.AppendLine("$exitCode = 0");
        sb.AppendLine("try {");
        sb.AppendLine("  for ($i = 0; $i -lt 200; $i++) {");
        sb.AppendLine("    if (-not (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 100");
        sb.AppendLine("  }");
        sb.AppendLine("  if (Get-Process -Id $oldPid -ErrorAction SilentlyContinue) { throw 'Process did not exit.' }");
        sb.AppendLine("  if (Test-Path -LiteralPath $backupDir) { Remove-Item -LiteralPath $backupDir -Recurse -Force }");
        sb.AppendLine("  New-Item -ItemType Directory -Path $backupDir -Force | Out-Null");
        sb.AppendLine("  $movedToBackup = $false");
        sb.AppendLine("  try {");
        sb.AppendLine("    $existing = @(Get-ChildItem -LiteralPath $appDir -Force | Where-Object { $_.Name -ne $backupName })");
        sb.AppendLine("    foreach ($item in $existing) {");
        sb.AppendLine("      for ($try = 0; $try -lt 10; $try++) {");
        sb.AppendLine("        try { Move-Item -LiteralPath $item.FullName -Destination (Join-Path $backupDir $item.Name) -Force; break }");
        sb.AppendLine("        catch { if ($try -eq 9) { throw }; Start-Sleep -Milliseconds 150 }");
        sb.AppendLine("      }");
        sb.AppendLine("    }");
        sb.AppendLine("    $movedToBackup = $true");
        sb.AppendLine("    $incoming = @(Get-ChildItem -LiteralPath $stagedDir -Force)");
        sb.AppendLine("    foreach ($item in $incoming) {");
        sb.AppendLine("      Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $appDir $item.Name) -Recurse -Force");
        sb.AppendLine("    }");
        sb.AppendLine("    if (-not (Test-Path -LiteralPath (Join-Path $appDir 'SideRow.Desktop.exe') -PathType Leaf)) {");
        sb.AppendLine("      throw 'Extracted payload missing SideRow.Desktop.exe.'");
        sb.AppendLine("    }");
        sb.AppendLine("  } catch {");
        sb.AppendLine("    if ($movedToBackup) {");
        sb.AppendLine("      $partial = @(Get-ChildItem -LiteralPath $appDir -Force | Where-Object { $_.Name -ne $backupName })");
        sb.AppendLine("      foreach ($item in $partial) { Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction SilentlyContinue }");
        sb.AppendLine("    }");
        sb.AppendLine("    $saved = @(Get-ChildItem -LiteralPath $backupDir -Force -ErrorAction SilentlyContinue)");
        sb.AppendLine("    foreach ($item in $saved) {");
        sb.AppendLine("      Move-Item -LiteralPath $item.FullName -Destination (Join-Path $appDir $item.Name) -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    }");
        sb.AppendLine("    Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    throw");
        sb.AppendLine("  }");
        sb.AppendLine("  Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("  if ($cleanupDir -and (Test-Path -LiteralPath $cleanupDir)) {");
        sb.AppendLine("    Remove-Item -LiteralPath $cleanupDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("  }");
        if (relaunch)
        {
            sb.AppendLine("  Start-Process -FilePath (Join-Path $appDir 'SideRow.Desktop.exe') -WorkingDirectory $appDir");
        }
        sb.AppendLine("} catch {");
        sb.AppendLine("  $exitCode = 1");
        sb.AppendLine("} finally {");
        sb.AppendLine("  Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        sb.AppendLine("exit $exitCode");
        return sb.ToString();
    }

    internal static bool TryExtractMacBundleExecutable(string plistXml, out string? executable)
    {
        executable = null;
        try
        {
            var doc = XDocument.Parse(plistXml);
            var dict = doc.Root?.Element("dict");
            if (dict == null) return false;

            var elements = dict.Elements().ToList();
            for (var i = 0; i < elements.Count - 1; i++)
            {
                if (elements[i].Name == "key" &&
                    string.Equals(elements[i].Value.Trim(), "CFBundleExecutable", StringComparison.Ordinal))
                {
                    if (elements[i + 1].Name == "string" && !string.IsNullOrWhiteSpace(elements[i + 1].Value))
                    {
                        executable = elements[i + 1].Value.Trim();
                        return true;
                    }
                    return false;
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or ArgumentException)
        {
            return false;
        }
    }

    internal static async Task<PreparedUpdate> PrepareAsync(
        UpdateInstallPlan plan,
        string version,
        string stagingDir,
        string packagePath,
        CancellationToken token)
    {
        if (plan.Kind == UpdateInstallKind.WindowsInstaller)
        {
            var info = new FileInfo(packagePath);
            if (!info.Exists || info.Length <= 0)
                throw new IOException("Downloaded installer is missing or empty.");
            return new(plan.Kind, version, stagingDir, packagePath, null, plan.TargetPath, null);
        }

        if (plan.Kind == UpdateInstallKind.WindowsPortable)
        {
            var extractedDir = Path.Combine(stagingDir, "extracted");
            if (Directory.Exists(extractedDir))
                Directory.Delete(extractedDir, recursive: true);

            await Task.Run(() => SafeExtractZip(packagePath, extractedDir), token).ConfigureAwait(false);
            var payloadRoot = FindWindowsPortablePayloadRoot(extractedDir)
                ?? throw new InvalidDataException("Portable update archive is missing SideRow.Desktop.exe.");

            ToolPlatform.RequireX64(Path.Combine(payloadRoot, "SideRow.Desktop.exe"));

            var scriptPath = Path.Combine(Path.GetTempPath(), $"sr-apply-update-{Environment.ProcessId}-{Guid.NewGuid():N}.ps1");
            var script = BuildWindowsPortableSwapScript(Environment.ProcessId, plan.TargetPath!, payloadRoot, stagingDir, scriptPath, relaunch: true);
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), token).ConfigureAwait(false);
            return new(plan.Kind, version, stagingDir, packagePath, payloadRoot, plan.TargetPath, scriptPath);
        }

        if (plan.Kind is UpdateInstallKind.MacAppBundle or UpdateInstallKind.MacAppBundleReadOnly)
        {
            var macStaging = $"/tmp/sr-update-{Environment.ProcessId}";
            if (Directory.Exists(macStaging))
                Directory.Delete(macStaging, recursive: true);
            Directory.CreateDirectory(macStaging);

            await RunProcessCheckedAsync("/usr/bin/ditto", ["-x", "-k", packagePath, macStaging], "ditto extraction failed.", token).ConfigureAwait(false);

            var stagedApp = Path.Combine(macStaging, "SideRow.app");
            var plistPath = Path.Combine(stagedApp, "Contents", "Info.plist");
            if (!Directory.Exists(stagedApp) || !File.Exists(plistPath))
                throw new InvalidDataException("Extracted macOS app bundle is incomplete.");

            var plistXml = await File.ReadAllTextAsync(plistPath, token).ConfigureAwait(false);
            if (!VerifyMacInfoPlistVersion(plistXml, version))
                throw new InvalidDataException("Extracted app bundle version does not match release.");

            if (TryExtractMacBundleExecutable(plistXml, out var bundleExe) && !string.IsNullOrEmpty(bundleExe))
            {
                var exePath = Path.Combine(stagedApp, "Contents", "MacOS", bundleExe);
                if (!File.Exists(exePath))
                    throw new InvalidDataException("Extracted macOS app bundle executable is missing.");
            }

            await RunProcessCheckedAsync("/usr/bin/codesign", ["--verify", "--deep", "--strict", stagedApp], "App bundle signature verification failed.", token).ConfigureAwait(false);

            if (plan.Kind == UpdateInstallKind.MacAppBundleReadOnly)
                return new(plan.Kind, version, stagingDir, packagePath, stagedApp, plan.TargetPath, null);

            var scriptPath = $"/tmp/sr-apply-update-{Environment.ProcessId}.sh";
            var script = BuildMacSwapScript(Environment.ProcessId, plan.TargetPath!, stagedApp, macStaging, stagingDir, scriptPath, relaunch: true);
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return new(plan.Kind, version, stagingDir, packagePath, macStaging, plan.TargetPath, scriptPath);
        }

        if (plan.Kind is UpdateInstallKind.LinuxAppImage or UpdateInstallKind.LinuxAppImageReadOnly)
        {
            var info = new FileInfo(packagePath);
            if (!info.Exists || info.Length <= 0)
                throw new IOException("Downloaded AppImage is missing or empty.");

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(packagePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            if (plan.Kind == UpdateInstallKind.LinuxAppImageReadOnly)
                return new(plan.Kind, version, stagingDir, packagePath, null, plan.TargetPath, null);

            var scriptPath = Path.Combine(Path.GetTempPath(), $"sr-apply-update-{Environment.ProcessId}.sh");
            var script = BuildLinuxAppImageSwapScript(Environment.ProcessId, plan.TargetPath!, packagePath, stagingDir, scriptPath, relaunch: true);
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return new(plan.Kind, version, stagingDir, packagePath, null, plan.TargetPath, scriptPath);
        }

        throw new NotSupportedException($"Unsupported update install kind: {plan.Kind}");
    }

    private static async Task RunProcessCheckedAsync(string fileName, string[] args, string errorMessage, CancellationToken token)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new IOException(errorMessage);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidDataException(errorMessage);
    }

    internal static string BuildWindowsInstallerArguments(bool autoLaunch = true) =>
        autoLaunch
            ? "/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /AUTOLAUNCH=1"
            : "/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";

    internal static ProcessStartInfo BuildWindowsInstallerStartInfo(string setupPath, bool autoLaunch = true) =>
        new(setupPath, BuildWindowsInstallerArguments(autoLaunch))
        {
            UseShellExecute = true
        };

    internal static async Task<bool> ExecuteInstallHandoffAsync(
        Func<Task> prepareForExitAsync,
        Action launchInstaller,
        Action? onLaunchFailed = null)
    {
        await prepareForExitAsync();
        try
        {
            launchInstaller();
            return true;
        }
        catch (Exception)
        {
            onLaunchFailed?.Invoke();
            return false;
        }
    }

    internal static void LaunchPreparedUpdate(PreparedUpdate prepared)
    {
        if (prepared.Kind == UpdateInstallKind.WindowsInstaller)
        {
            var psi = BuildWindowsInstallerStartInfo(prepared.PackagePath, autoLaunch: true);
            _ = Process.Start(psi) ?? throw new IOException("Could not start installer.");
            return;
        }

        if (prepared.Kind == UpdateInstallKind.WindowsPortable)
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(prepared.ScriptPath!);
            _ = Process.Start(psi) ?? throw new IOException("Could not start update helper.");
            return;
        }

        if (prepared.Kind is UpdateInstallKind.MacAppBundle or UpdateInstallKind.LinuxAppImage)
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("nohup /bin/sh \"$1\" </dev/null >/dev/null 2>&1 &");
            psi.ArgumentList.Add("_");
            psi.ArgumentList.Add(prepared.ScriptPath!);
            using var wrapper = Process.Start(psi) ?? throw new IOException("Could not start update helper.");
            wrapper.StandardInput.Close();
            if (!wrapper.WaitForExit(5000) || wrapper.ExitCode != 0)
                throw new IOException("Could not detach update helper.");
            return;
        }

        throw new NotSupportedException($"Unsupported update install kind: {prepared.Kind}");
    }

    internal static void CleanupPreparedUpdate(PreparedUpdate? prepared)
    {
        if (prepared == null) return;
        try
        {
            if (!string.IsNullOrEmpty(prepared.ScriptPath) && File.Exists(prepared.ScriptPath))
                File.Delete(prepared.ScriptPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            if (!string.IsNullOrEmpty(prepared.ExtractedDirectory) && Directory.Exists(prepared.ExtractedDirectory))
                Directory.Delete(prepared.ExtractedDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            if (!string.IsNullOrEmpty(prepared.StagingDirectory) && Directory.Exists(prepared.StagingDirectory))
                Directory.Delete(prepared.StagingDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
