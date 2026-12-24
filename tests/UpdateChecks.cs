using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SideRow.Desktop;

internal static class UpdateChecks
{
    private sealed class FakeAssetsHandler(string jsonBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            });
    }

    private sealed class LoopbackRewriteHandler(int port) : DelegatingHandler(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("Missing URI");
            if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                var rewritten = new UriBuilder(uri)
                {
                    Scheme = Uri.UriSchemeHttp,
                    Host = "127.0.0.1",
                    Port = port
                }.Uri;
                request.RequestUri = rewritten;
                return base.SendAsync(request, token);
            }
            throw new InvalidOperationException($"Unexpected outbound host in test: {uri}");
        }
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception("UpdateChecks failed: " + name);
    }

    internal static async Task Run()
    {
        await CheckSha256SumsParsingAndVerification();
        await CheckAssetAndUrlSelection();
        CheckMacEligibilityAndPlist();
        await CheckLoopbackDownloadAndVerification();
        await CheckSwapScriptsAndDryRuns();
        await CheckWindowsInstallerArgumentsAndHandoff();
        CheckStorePackageMode();
        CheckLinuxPlatformAndUpdates();
    }

    private static async Task CheckSha256SumsParsingAndVerification()
    {
        var tempDir = Directory.CreateTempSubdirectory("sr-sha-test-");
        try
        {
            var data = Encoding.UTF8.GetBytes("SideRow update payload check");
            var hexLower = Convert.ToHexStringLower(SHA256.HashData(data));
            var hexUpper = hexLower.ToUpperInvariant();
            var expectedBytes = SHA256.HashData(data);

            var payloadPath = Path.Combine(tempDir.FullName, "SideRow-6.0.0-win-x64.zip");
            await File.WriteAllBytesAsync(payloadPath, data);

            // Valid LF double-space
            var lf = $"\n{hexLower}  SideRow-6.0.0-win-x64.zip\n{hexLower}  other.zip\n";
            Require(UpdateInstaller.TryParseSha256Sums(lf, "SideRow-6.0.0-win-x64.zip", out var parsed, out _) &&
                parsed.AsSpan().SequenceEqual(expectedBytes), "SHA256SUMS LF double-space");

            // Valid CRLF binary marker (*) + ./ prefix + uppercase hex
            var crlf = $"  \r\n{hexUpper} *./SideRow-6.0.0-win-x64.zip\r\n";
            Require(UpdateInstaller.TryParseSha256Sums(crlf, "SideRow-6.0.0-win-x64.zip", out parsed, out _) &&
                parsed.AsSpan().SequenceEqual(expectedBytes), "SHA256SUMS CRLF star ./");

            // File hash match & mismatch
            Require(await UpdateInstaller.VerifyFileSha256Async(payloadPath, expectedBytes, CancellationToken.None), "hash verify match");
            var wrong = (byte[])expectedBytes.Clone();
            wrong[0] ^= 0xFF;
            Require(!await UpdateInstaller.VerifyFileSha256Async(payloadPath, wrong, CancellationToken.None), "hash verify mismatch");

            // Missing asset
            Require(!UpdateInstaller.TryParseSha256Sums($"{hexLower}  other.zip\n", "SideRow-6.0.0-win-x64.zip", out _, out _), "missing entry");

            // Duplicate asset
            var dup = $"{hexLower}  SideRow-6.0.0-win-x64.zip\n{hexUpper} *SideRow-6.0.0-win-x64.zip\n";
            Require(!UpdateInstaller.TryParseSha256Sums(dup, "SideRow-6.0.0-win-x64.zip", out _, out _), "duplicate entry");

            // Traversal and invalid filenames rejected
            var traversal = $"{hexLower}  ../SideRow-6.0.0-win-x64.zip\n" +
                            $"{hexLower}  sub/SideRow-6.0.0-win-x64.zip\n" +
                            $"{hexLower}  sub\\SideRow-6.0.0-win-x64.zip\n";
            Require(!UpdateInstaller.TryParseSha256Sums(traversal, "SideRow-6.0.0-win-x64.zip", out _, out _), "traversal entries ignored");
            Require(!UpdateInstaller.TryParseSha256Sums(lf, "../SideRow-6.0.0-win-x64.zip", out _, out _), "traversal expected filename");
            Require(!UpdateInstaller.TryParseSha256Sums("abc123  SideRow-6.0.0-win-x64.zip\n", "SideRow-6.0.0-win-x64.zip", out _, out _), "bad hex length");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static async Task CheckAssetAndUrlSelection()
    {
        const string json = """
        {
          "draft": false,
          "prerelease": false,
          "tag_name": "v6.0.0",
          "html_url": "https://github.com/efella/SideRow/releases/tag/v6.0.0",
          "assets": [
            { "name": "SHA256SUMS", "browser_download_url": "https://github.com/efella/SideRow/releases/download/v6.0.0/SHA256SUMS", "size": 512 },
            { "name": "SideRow-6.0.0-win-x64-Setup.exe", "browser_download_url": "https://github.com/efella/SideRow/releases/download/v6.0.0/SideRow-6.0.0-win-x64-Setup.exe", "size": 1000000 },
            { "name": "SideRow-6.0.0-win-x64.zip", "browser_download_url": "https://objects.githubusercontent.com/github-production-release-asset/SideRow-6.0.0-win-x64.zip", "size": 2000000 },
            { "name": "SideRow-6.0.0-macos-arm64.zip", "browser_download_url": "https://github.com/efella/SideRow/releases/download/v6.0.0/SideRow-6.0.0-macos-arm64.zip", "size": 3000000 },
            { "name": "http.zip", "browser_download_url": "http://github.com/efella/SideRow/releases/download/v6.0.0/http.zip", "size": 100 },
            { "name": "evil.zip", "browser_download_url": "https://evil.example.com/evil.zip", "size": 100 },
            { "name": "fakehost.zip", "browser_download_url": "https://notgithubusercontent.com/fakehost.zip", "size": 100 },
            { "name": "userinfo.zip", "browser_download_url": "https://user:pass@github.com/userinfo.zip", "size": 100 },
            { "name": "../escape.zip", "browser_download_url": "https://github.com/efella/SideRow/releases/download/v6.0.0/escape.zip", "size": 100 }
          ]
        }
        """;

        using var client = new HttpClient(new FakeAssetsHandler(json));
        var release = await UpdateChecker.CheckAsync(client);
        Require(release != null && release.Version == "6.0.0", "release parsed");
        Require(release!.Assets.Count == 4, $"expected 4 trusted assets, got {release.Assets.Count}");

        // URL validator direct checks
        Require(UpdateChecker.IsTrustedDownloadUrl(new Uri("https://github.com/a/b")), "github.com trusted");
        Require(UpdateChecker.IsTrustedDownloadUrl(new Uri("https://objects.githubusercontent.com/a/b")), "objects.githubusercontent.com trusted");
        Require(!UpdateChecker.IsTrustedDownloadUrl(new Uri("http://github.com/a/b")), "http rejected");
        Require(!UpdateChecker.IsTrustedDownloadUrl(new Uri("https://githubusercontent.com/a/b")), "bare githubusercontent rejected");
        Require(!UpdateChecker.IsTrustedDownloadUrl(new Uri("https://notgithubusercontent.com/a/b")), "suffix spoof rejected");
        Require(!UpdateChecker.IsTrustedDownloadUrl(new Uri("https://evil.example.com/a/b")), "evil host rejected");

        // Windows installed
        var winInstall = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Windows,
            Architecture.X64,
            @"C:\Program Files\SideRow",
            fileExists: p => p.EndsWith("unins000.exe", StringComparison.OrdinalIgnoreCase),
            isDirectoryWritable: _ => false,
            isStorePackaged: false);
        Require(winInstall.Kind == UpdateInstallKind.WindowsInstaller && winInstall.CanAutoUpdate &&
            winInstall.PackageAsset?.Name == "SideRow-6.0.0-win-x64-Setup.exe" &&
            winInstall.ChecksumsAsset?.Name == "SHA256SUMS", "windows installer plan");

        // Windows portable writable
        var winPortable = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Windows,
            Architecture.X64,
            @"D:\Apps\SideRow",
            fileExists: p => p.EndsWith("SideRow.Desktop.exe", StringComparison.OrdinalIgnoreCase),
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(winPortable.Kind == UpdateInstallKind.WindowsPortable && winPortable.CanAutoUpdate &&
            winPortable.PackageAsset?.Name == "SideRow-6.0.0-win-x64.zip" &&
            !string.IsNullOrEmpty(winPortable.Subtext), "windows portable writable plan");

        // Windows portable read-only
        var winReadOnly = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Windows,
            Architecture.X64,
            @"C:\Locked\SideRow",
            fileExists: p => p.EndsWith("SideRow.Desktop.exe", StringComparison.OrdinalIgnoreCase),
            isDirectoryWritable: _ => false,
            isStorePackaged: false);
        Require(winReadOnly.Kind == UpdateInstallKind.WindowsPortableReadOnly && !winReadOnly.CanAutoUpdate &&
            winReadOnly.Subtext?.Contains("read-only", StringComparison.OrdinalIgnoreCase) == true, "windows portable read-only plan");

        // macOS arm64 eligible bundle
        var macPlan = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.OSX,
            Architecture.Arm64,
            "/Applications/SideRow.app/Contents/MacOS/",
            fileExists: _ => true,
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(macPlan.Kind == UpdateInstallKind.MacAppBundle && macPlan.CanAutoUpdate &&
            macPlan.PackageAsset?.Name == "SideRow-6.0.0-macos-arm64.zip" &&
            macPlan.TargetPath == "/Applications/SideRow.app" &&
            macPlan.Subtext?.Contains("macOS", StringComparison.Ordinal) == true, "macOS arm64 plan");

        // macOS x64 unsupported
        var macX64 = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.OSX,
            Architecture.X64,
            "/Applications/SideRow.app/Contents/MacOS/",
            fileExists: _ => true,
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(macX64.Kind == UpdateInstallKind.Unsupported && !macX64.CanAutoUpdate, "macOS x64 unsupported");

        // macOS prefers .zip over .dmg even when both are present
        var bothMacRelease = release with
        {
            Assets =
            [
                ..release.Assets,
                new UpdateAsset("SideRow-6.0.0-macos-arm64.dmg", new Uri("https://github.com/efella/SideRow/releases/download/v6.0.0/SideRow-6.0.0-macos-arm64.dmg"), 4000000)
            ]
        };
        var macPreferZip = UpdateInstaller.ResolvePlan(
            bothMacRelease,
            OSPlatform.OSX,
            Architecture.Arm64,
            "/Applications/SideRow.app/Contents/MacOS/",
            fileExists: _ => true,
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(macPreferZip.Kind == UpdateInstallKind.MacAppBundle &&
            macPreferZip.CanAutoUpdate &&
            macPreferZip.PackageAsset?.Name == "SideRow-6.0.0-macos-arm64.zip", "macOS prefers zip over dmg");

        // macOS read-only directory falls back to Finder reveal with verified zip
        var macReadOnly = UpdateInstaller.ResolvePlan(
            bothMacRelease,
            OSPlatform.OSX,
            Architecture.Arm64,
            "/Applications/SideRow.app/Contents/MacOS/",
            fileExists: _ => true,
            isDirectoryWritable: _ => false,
            isStorePackaged: false);
        Require(macReadOnly.Kind == UpdateInstallKind.MacAppBundleReadOnly &&
            macReadOnly.CanAutoUpdate &&
            macReadOnly.PackageAsset?.Name == "SideRow-6.0.0-macos-arm64.zip" &&
            macReadOnly.Subtext?.Contains("Finder", StringComparison.OrdinalIgnoreCase) == true, "macOS read-only fallback plan");

        // macOS dmg-only cannot auto-update in-place
        var dmgOnlyRelease = release with
        {
            Assets =
            [
                new UpdateAsset("SHA256SUMS", new Uri("https://github.com/efella/SideRow/releases/download/v6.0.0/SHA256SUMS"), 512),
                new UpdateAsset("SideRow-6.0.0-macos-arm64.dmg", new Uri("https://github.com/efella/SideRow/releases/download/v6.0.0/SideRow-6.0.0-macos-arm64.dmg"), 4000000)
            ]
        };
        var macDmgOnly = UpdateInstaller.ResolvePlan(
            dmgOnlyRelease,
            OSPlatform.OSX,
            Architecture.Arm64,
            "/Applications/SideRow.app/Contents/MacOS/",
            fileExists: _ => true,
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(!macDmgOnly.CanAutoUpdate, "macOS dmg-only disables auto-update");

        // Missing SHA256SUMS falls back
        var noSums = release with { Assets = release.Assets.Where(a => a.Name != "SHA256SUMS").ToArray() };
        var noSumsPlan = UpdateInstaller.ResolvePlan(
            noSums,
            OSPlatform.Windows,
            Architecture.X64,
            @"C:\Program Files\SideRow",
            fileExists: p => p.EndsWith("unins000.exe", StringComparison.OrdinalIgnoreCase),
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(!noSumsPlan.CanAutoUpdate, "missing SHA256SUMS disables auto-update");

        // Missing platform asset falls back
        var onlySums = release with { Assets = release.Assets.Where(a => a.Name == "SHA256SUMS").ToArray() };
        var noAssetPlan = UpdateInstaller.ResolvePlan(
            onlySums,
            OSPlatform.OSX,
            Architecture.Arm64,
            "/Applications/SideRow.app/Contents/MacOS/",
            fileExists: _ => true,
            isDirectoryWritable: _ => true,
            isStorePackaged: false);
        Require(!noAssetPlan.CanAutoUpdate, "missing macOS asset disables auto-update");
    }

    private static void CheckMacEligibilityAndPlist()
    {
        var ok = UpdateInstaller.EvaluateMacBundleLocation("/Applications/SideRow.app/Contents/MacOS/", _ => true);
        Require(ok.Eligible && ok.BundlePath == "/Applications/SideRow.app" && ok.ParentDirectory == "/Applications", "mac eligible /Applications");

        var dmg = UpdateInstaller.EvaluateMacBundleLocation("/Volumes/SideRow/SideRow.app/Contents/MacOS/", _ => true);
        Require(!dmg.Eligible && dmg.Reason == "mounted-volume", "mac reject /Volumes/");

        var transloc = UpdateInstaller.EvaluateMacBundleLocation(
            "/private/var/folders/ab/cd/T/AppTranslocation/12345678-ABCD/d/SideRow.app/Contents/MacOS/",
            _ => true);
        Require(!transloc.Eligible && transloc.Reason == "translocation", "mac reject AppTranslocation");

        var dev = UpdateInstaller.EvaluateMacBundleLocation("/Users/dev/SideRow/bin/Release/net10.0/osx-arm64/", _ => true);
        Require(!dev.Eligible && dev.Reason == "not-bundle", "mac reject dev path");

        var roParent = UpdateInstaller.EvaluateMacBundleLocation(
            "/Applications/SideRow.app/Contents/MacOS/",
            dir => dir != "/Applications");
        Require(!roParent.Eligible && roParent.Reason == "read-only", "mac reject read-only parent");

        var roBundle = UpdateInstaller.EvaluateMacBundleLocation(
            "/Applications/SideRow.app/Contents/MacOS/",
            dir => dir != "/Applications/SideRow.app");
        Require(!roBundle.Eligible && roBundle.Reason == "read-only", "mac reject read-only bundle");

        const string plist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
            <key>CFBundleExecutable</key><string>SideRow.Desktop</string>
            <key>CFBundleShortVersionString</key><string>6.0.0</string>
            </dict></plist>
            """;
        Require(UpdateInstaller.VerifyMacInfoPlistVersion(plist, "6.0.0"), "plist match");
        Require(!UpdateInstaller.VerifyMacInfoPlistVersion(plist, "6.0.1"), "plist mismatch");
        Require(!UpdateInstaller.VerifyMacInfoPlistVersion("<broken", "6.0.0"), "plist malformed");
    }

    private static async Task CheckLoopbackDownloadAndVerification()
    {
        var payload = new byte[256 * 1024];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);
        var validHash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var wrongHash = new string('0', 64);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var reqBuf = new byte[4096];
                        var n = await stream.ReadAsync(reqBuf, serverCts.Token);
                        if (n <= 0) return;
                        var firstLine = Encoding.ASCII.GetString(reqBuf, 0, n).Split("\r\n")[0];
                        var parts = firstLine.Split(' ');
                        if (parts.Length < 2) return;
                        var path = parts[1];

                        async Task WriteBytesAsync(string header, byte[] body, bool slow = false)
                        {
                            var headBytes = Encoding.ASCII.GetBytes(header);
                            await stream.WriteAsync(headBytes, serverCts.Token);
                            if (!slow)
                            {
                                await stream.WriteAsync(body, serverCts.Token);
                                return;
                            }
                            for (var offset = 0; offset < body.Length; offset += 16384)
                            {
                                var len = Math.Min(16384, body.Length - offset);
                                await stream.WriteAsync(body.AsMemory(offset, len), serverCts.Token);
                                await Task.Delay(120, serverCts.Token);
                            }
                        }

                        try
                        {
                            switch (path)
                            {
                                case "/sums-valid":
                                    {
                                        var body = Encoding.UTF8.GetBytes($"{validHash}  SideRow-6.0.0-win-x64.zip\n");
                                        await WriteBytesAsync($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", body);
                                        break;
                                    }
                                case "/sums-wrong":
                                    {
                                        var body = Encoding.UTF8.GetBytes($"{wrongHash}  SideRow-6.0.0-win-x64.zip\n");
                                        await WriteBytesAsync($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n", body);
                                        break;
                                    }
                                case "/payload-known":
                                    await WriteBytesAsync($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n", payload);
                                    break;
                                case "/payload-unknown":
                                    await WriteBytesAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n", payload);
                                    break;
                                case "/redirect-ok":
                                    await WriteBytesAsync("HTTP/1.1 302 Found\r\nLocation: https://objects.githubusercontent.com/payload-known\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []);
                                    break;
                                case "/redirect-bad":
                                    await WriteBytesAsync("HTTP/1.1 302 Found\r\nLocation: https://evil.example.com/payload-known\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []);
                                    break;
                                case "/payload-slow":
                                    await WriteBytesAsync($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n", payload, slow: true);
                                    break;
                                default:
                                    await WriteBytesAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []);
                                    break;
                            }
                        }
                        catch { /* Client cancelled or closed early */ }
                    }
                });
            }
        });

        var stagingRoot = Directory.CreateTempSubdirectory("wt-dl-test-");
        try
        {
            using var http = new HttpClient(new LoopbackRewriteHandler(port));

            UpdateInstallPlan MakePlan(string sumsPath, string pkgPath, long pkgSize = 0)
            {
                var sumsAsset = new UpdateAsset("SHA256SUMS", new Uri("https://github.com" + sumsPath), 0);
                var pkgAsset = new UpdateAsset("SideRow-6.0.0-win-x64.zip", new Uri("https://github.com" + pkgPath), pkgSize);
                return new UpdateInstallPlan(UpdateInstallKind.WindowsPortable, true, pkgAsset, sumsAsset, @"C:\Temp\App", null);
            }

            var release = new UpdateRelease("6.0.0", new Uri("https://github.com/efella/SideRow/releases/tag/v6.0.0"));

            // (a) Known Content-Length + progress + verifying callback + pass
            var reports = new List<UpdateDownloadProgress>();
            var sawVerifying = false;
            var progress = new SyncProgress<UpdateDownloadProgress>(p => reports.Add(p));
            var (dirA, fileA) = await UpdateInstaller.DownloadAndVerifyAsync(
                release, MakePlan("/sums-valid", "/payload-known", payload.Length), progress, CancellationToken.None, http, stagingRoot.FullName, () => sawVerifying = true);
            Require(sawVerifying, "onVerifying invoked");
            Require(reports.Count >= 2 && reports[^1].BytesReceived == payload.Length && reports[^1].TotalBytes == payload.Length, "known progress reported");
            Require(File.Exists(fileA) && !File.Exists(fileA + ".part"), "final file present without .part");
            Require((await File.ReadAllBytesAsync(fileA)).AsSpan().SequenceEqual(payload), "downloaded payload exact match");
            Directory.Delete(dirA, recursive: true);

            // (b) Unknown Content-Length reports null TotalBytes and succeeds
            var unknownReports = new List<UpdateDownloadProgress>();
            var (dirB, fileB) = await UpdateInstaller.DownloadAndVerifyAsync(
                release, MakePlan("/sums-valid", "/payload-unknown", 0), new SyncProgress<UpdateDownloadProgress>(p => unknownReports.Add(p)), CancellationToken.None, http, stagingRoot.FullName);
            Require(unknownReports.Count >= 1 && unknownReports.All(r => r.TotalBytes == null), "unknown content-length TotalBytes is null");
            Require(File.Exists(fileB), "unknown length file verified");
            Directory.Delete(dirB, recursive: true);

            // (c) Redirect to objects.githubusercontent.com succeeds
            var (dirC, fileC) = await UpdateInstaller.DownloadAndVerifyAsync(
                release, MakePlan("/sums-valid", "/redirect-ok", payload.Length), null, CancellationToken.None, http, stagingRoot.FullName);
            Require(File.Exists(fileC), "trusted redirect succeeded");
            Directory.Delete(dirC, recursive: true);

            // (c2) Redirect to evil.example.com rejected
            var badRedirectFailed = false;
            try
            {
                await UpdateInstaller.DownloadAndVerifyAsync(
                    release, MakePlan("/sums-valid", "/redirect-bad", payload.Length), null, CancellationToken.None, http, stagingRoot.FullName);
            }
            catch (InvalidDataException) { badRedirectFailed = true; }
            Require(badRedirectFailed, "untrusted redirect rejected");

            // (d) Mismatched checksum throws UpdateChecksumException and cleans up files
            var mismatchFailed = false;
            try
            {
                await UpdateInstaller.DownloadAndVerifyAsync(
                    release, MakePlan("/sums-wrong", "/payload-known", payload.Length), null, CancellationToken.None, http, stagingRoot.FullName);
            }
            catch (UpdateChecksumException) { mismatchFailed = true; }
            Require(mismatchFailed, "checksum mismatch threw");
            var mismatchDir = Path.Combine(stagingRoot.FullName, "6.0.0");
            Require(!Directory.Exists(mismatchDir) || Directory.GetFiles(mismatchDir).Length == 0, "checksum failure deleted downloaded files");

            // (e) Cancellation mid-download cleans up .part file
            using var cancelCts = new CancellationTokenSource();
            var cancelProgress = new SyncProgress<UpdateDownloadProgress>(p =>
            {
                if (p.BytesReceived > 0) cancelCts.Cancel();
            });
            var cancelled = false;
            try
            {
                await UpdateInstaller.DownloadAndVerifyAsync(
                    release, MakePlan("/sums-valid", "/payload-slow", payload.Length), cancelProgress, cancelCts.Token, http, stagingRoot.FullName);
            }
            catch (OperationCanceledException) { cancelled = true; }
            Require(cancelled, "cancellation threw OperationCanceledException");
            Require(!Directory.Exists(mismatchDir) || Directory.GetFiles(mismatchDir).Length == 0, "cancel failure cleaned up files");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            stagingRoot.Delete(recursive: true);
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private static async Task CheckSwapScriptsAndDryRuns()
    {
        // Static validation of macOS swap script
        var macScript = UpdateInstaller.BuildMacSwapScript(
            12345,
            "/Applications/SideRow.app",
            "/tmp/sr-update-12345/SideRow.app",
            "/tmp/sr-update-12345",
            "/tmp/SideRow-Update/6.0.0",
            "/tmp/sr-apply-update-12345.sh",
            relaunch: true);
        Require(!macScript.Contains('\r'), "mac script LF-only");
        Require(macScript.Contains("'/Applications/SideRow.app'", StringComparison.Ordinal), "mac script quotes spaces");
        Require(macScript.Contains("'/Applications/SideRow.app.update-backup'", StringComparison.Ordinal), "mac script backup path");
        Require(macScript.Contains("kill -0 \"$OLD_PID\"", StringComparison.Ordinal), "mac script waits for PID");
        Require(macScript.Contains("mv \"$BACKUP_APP\" \"$TARGET_APP\"", StringComparison.Ordinal), "mac script rollback");
        Require(macScript.Contains("open -n \"$TARGET_APP\"", StringComparison.Ordinal), "mac script relaunch");

        // Static validation of single-quote escaping
        var quotedMac = UpdateInstaller.BuildMacSwapScript(
            123, "/Applications/O'Brien's SideRow.app", "/tmp/s/App.app", "/tmp/s", "/tmp/z", "/tmp/run.sh", relaunch: false);
        Require(quotedMac.Contains("'/Applications/O'\"'\"'Brien'\"'\"'s SideRow.app'", StringComparison.Ordinal), "mac script single-quote escape");

        var quotedWin = UpdateInstaller.BuildWindowsPortableSwapScript(
            123, @"C:\O'Brien\SideRow Portable", @"C:\Temp\Staged", @"C:\Temp\Cleanup", @"C:\Temp\run.ps1", relaunch: false);
        Require(quotedWin.Contains(@"'C:\O''Brien\SideRow Portable'", StringComparison.Ordinal), "win script single-quote escape");
        Require(quotedWin.Contains(".sr-update-backup-123", StringComparison.Ordinal), "win script backup dir");

        if (OperatingSystem.IsWindows())
        {
            await DryRunWindowsPortableSwapAsync();
        }
        else if (OperatingSystem.IsMacOS())
        {
            await DryRunMacSwapAsync();
        }
    }

    private static int GetExitedPid()
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        proc.WaitForExit(5000);
        return proc.Id;
    }

    private static async Task<int> RunPowerShellScriptAsync(string scriptPath)
    {
        using var proc = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        await proc.WaitForExitAsync();
        return proc.ExitCode;
    }

    private static async Task DryRunWindowsPortableSwapAsync()
    {
        var root = Directory.CreateTempSubdirectory("sr-swap-win-");
        try
        {
            var deadPid = GetExitedPid();

            // Happy path
            var appDir = Directory.CreateDirectory(Path.Combine(root.FullName, "SideRow Portable")).FullName;
            var stagedDir = Directory.CreateDirectory(Path.Combine(root.FullName, "staged ok")).FullName;
            var cleanupDir = Directory.CreateDirectory(Path.Combine(root.FullName, "cleanup ok")).FullName;
            var scriptPath = Path.Combine(root.FullName, "apply ok.ps1");

            await File.WriteAllTextAsync(Path.Combine(appDir, "SideRow.Desktop.exe"), "old-exe");
            await File.WriteAllTextAsync(Path.Combine(appDir, "old.txt"), "remove-me");
            await File.WriteAllTextAsync(Path.Combine(stagedDir, "SideRow.Desktop.exe"), "new-exe");
            await File.WriteAllTextAsync(Path.Combine(stagedDir, "new.txt"), "fresh");
            await File.WriteAllTextAsync(Path.Combine(cleanupDir, "temp.zip"), "zip");

            var okScript = UpdateInstaller.BuildWindowsPortableSwapScript(deadPid, appDir, stagedDir, cleanupDir, scriptPath, relaunch: false);
            await File.WriteAllTextAsync(scriptPath, okScript, new UTF8Encoding(false));
            var okExit = await RunPowerShellScriptAsync(scriptPath);

            Require(okExit == 0, $"win swap happy exit {okExit}");
            Require(await File.ReadAllTextAsync(Path.Combine(appDir, "SideRow.Desktop.exe")) == "new-exe", "win swap replaced exe");
            Require(await File.ReadAllTextAsync(Path.Combine(appDir, "new.txt")) == "fresh", "win swap copied new file");
            Require(!File.Exists(Path.Combine(appDir, "old.txt")), "win swap removed stale file");
            Require(!Directory.Exists(Path.Combine(appDir, $".sr-update-backup-{deadPid}")), "win swap removed backup");
            Require(!Directory.Exists(cleanupDir), "win swap removed cleanup dir");
            Require(!File.Exists(scriptPath), "win swap self-deleted script");

            // Failure / rollback path (staged payload missing SideRow.Desktop.exe)
            var badAppDir = Directory.CreateDirectory(Path.Combine(root.FullName, "SideRow Rollback")).FullName;
            var badStagedDir = Directory.CreateDirectory(Path.Combine(root.FullName, "staged bad")).FullName;
            var badCleanupDir = Directory.CreateDirectory(Path.Combine(root.FullName, "cleanup bad")).FullName;
            var badScriptPath = Path.Combine(root.FullName, "apply bad.ps1");

            await File.WriteAllTextAsync(Path.Combine(badAppDir, "SideRow.Desktop.exe"), "keep-old-exe");
            await File.WriteAllTextAsync(Path.Combine(badAppDir, "keep.txt"), "keep-me");
            await File.WriteAllTextAsync(Path.Combine(badStagedDir, "partial.txt"), "should-rollback");

            var badScript = UpdateInstaller.BuildWindowsPortableSwapScript(deadPid, badAppDir, badStagedDir, badCleanupDir, badScriptPath, relaunch: false);
            await File.WriteAllTextAsync(badScriptPath, badScript, new UTF8Encoding(false));
            var badExit = await RunPowerShellScriptAsync(badScriptPath);

            Require(badExit != 0, "win swap rollback returned non-zero");
            Require(await File.ReadAllTextAsync(Path.Combine(badAppDir, "SideRow.Desktop.exe")) == "keep-old-exe", "win rollback restored exe");
            Require(await File.ReadAllTextAsync(Path.Combine(badAppDir, "keep.txt")) == "keep-me", "win rollback restored file");
            Require(!File.Exists(Path.Combine(badAppDir, "partial.txt")), "win rollback removed partial file");
            Require(!Directory.Exists(Path.Combine(badAppDir, $".sr-update-backup-{deadPid}")), "win rollback cleaned backup");
            Require(!File.Exists(badScriptPath), "win rollback self-deleted script");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task DryRunMacSwapAsync()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var root = Directory.CreateTempSubdirectory("sr-swap-mac-");
        try
        {
            var deadPid = 999999;

            // Happy path
            var targetApp = Path.Combine(root.FullName, "SideRow.app");
            var stagingDir = Path.Combine(root.FullName, "staging ok");
            var stagedApp = Path.Combine(stagingDir, "SideRow.app");
            var zipStaging = Path.Combine(root.FullName, "zip ok");
            var scriptPath = Path.Combine(root.FullName, "apply-ok.sh");
            Directory.CreateDirectory(targetApp);
            Directory.CreateDirectory(stagedApp);
            Directory.CreateDirectory(zipStaging);
            await File.WriteAllTextAsync(Path.Combine(targetApp, "marker"), "old");
            await File.WriteAllTextAsync(Path.Combine(stagedApp, "marker"), "new");

            var script = UpdateInstaller.BuildMacSwapScript(deadPid, targetApp, stagedApp, stagingDir, zipStaging, scriptPath, relaunch: false);
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false));
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using (var check = Process.Start(new ProcessStartInfo("/bin/sh", ["-n", scriptPath]) { UseShellExecute = false })!)
            {
                await check.WaitForExitAsync();
                Require(check.ExitCode == 0, "mac script syntax valid");
            }

            using (var run = Process.Start(new ProcessStartInfo("/bin/sh", [scriptPath]) { UseShellExecute = false })!)
            {
                await run.WaitForExitAsync();
                Require(run.ExitCode == 0, "mac swap happy exit");
            }

            Require(await File.ReadAllTextAsync(Path.Combine(targetApp, "marker")) == "new", "mac swap replaced app");
            Require(!Directory.Exists(targetApp + ".update-backup"), "mac swap removed backup");
            Require(!Directory.Exists(stagingDir), "mac swap removed staging");
            Require(!File.Exists(scriptPath), "mac swap self-deleted script");

            // Rollback path (missing stagedApp)
            var badTarget = Path.Combine(root.FullName, "SideRow Rollback.app");
            var badScriptPath = Path.Combine(root.FullName, "apply-bad.sh");
            Directory.CreateDirectory(badTarget);
            await File.WriteAllTextAsync(Path.Combine(badTarget, "marker"), "keep");
            var badScript = UpdateInstaller.BuildMacSwapScript(deadPid, badTarget, Path.Combine(root.FullName, "does-not-exist.app"), Path.Combine(root.FullName, "s2"), Path.Combine(root.FullName, "z2"), badScriptPath, relaunch: false);
            await File.WriteAllTextAsync(badScriptPath, badScript, new UTF8Encoding(false));
            File.SetUnixFileMode(badScriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using (var run = Process.Start(new ProcessStartInfo("/bin/sh", [badScriptPath]) { UseShellExecute = false })!)
            {
                await run.WaitForExitAsync();
                Require(run.ExitCode != 0, "mac rollback non-zero exit");
            }

            Require(await File.ReadAllTextAsync(Path.Combine(badTarget, "marker")) == "keep", "mac rollback restored app");
            Require(!Directory.Exists(badTarget + ".update-backup"), "mac rollback cleaned backup");
            Require(!File.Exists(badScriptPath), "mac rollback self-deleted script");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckWindowsInstallerArgumentsAndHandoff()
    {
        const string expectedSilentArgs = "/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /AUTOLAUNCH=1";
        var autoArgs = UpdateInstaller.BuildWindowsInstallerArguments(autoLaunch: true);
        Require(autoArgs == expectedSilentArgs, $"expected '{expectedSilentArgs}', got '{autoArgs}'");
        Require(!autoArgs.Contains("/VERYSILENT", StringComparison.OrdinalIgnoreCase), "must never use /VERYSILENT");

        var externalArgs = UpdateInstaller.BuildWindowsInstallerArguments(autoLaunch: false);
        Require(externalArgs == "/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            $"unexpected non-autolaunch args '{externalArgs}'");
        Require(!externalArgs.Contains("AUTOLAUNCH", StringComparison.OrdinalIgnoreCase), "external args omit AUTOLAUNCH");

        const string setupPath = @"C:\Temp\SideRow-1.0.0-win-x64-Setup.exe";
        var psi = UpdateInstaller.BuildWindowsInstallerStartInfo(setupPath);
        Require(psi.FileName == setupPath && psi.Arguments == expectedSilentArgs && psi.UseShellExecute,
            "BuildWindowsInstallerStartInfo fields");

        var happyOrder = new List<string>();
        var happyOk = await UpdateInstaller.ExecuteInstallHandoffAsync(
            prepareForExitAsync: async () =>
            {
                await Task.Yield();
                happyOrder.Add("shutdown");
            },
            launchInstaller: () => happyOrder.Add("launch"),
            onLaunchFailed: () => happyOrder.Add("failed"));
        Require(happyOk && happyOrder.SequenceEqual(["shutdown", "launch"]),
            $"handoff happy order was [{string.Join(", ", happyOrder)}]");

        var failOrder = new List<string>();
        var failOk = await UpdateInstaller.ExecuteInstallHandoffAsync(
            prepareForExitAsync: () =>
            {
                failOrder.Add("shutdown");
                return Task.CompletedTask;
            },
            launchInstaller: () =>
            {
                failOrder.Add("launch");
                throw new IOException("launch failed");
            },
            onLaunchFailed: () => failOrder.Add("failed"));
        Require(!failOk && failOrder.SequenceEqual(["shutdown", "launch", "failed"]),
            $"handoff fail order was [{string.Join(", ", failOrder)}]");
    }

    private static void CheckStorePackageMode()
    {
        Require(StorePackage.IsPackagedResult(0), "ERROR_SUCCESS means packaged");
        Require(StorePackage.IsPackagedResult(122), "ERROR_INSUFFICIENT_BUFFER means packaged");
        Require(!StorePackage.IsPackagedResult(15700), "APPMODEL_ERROR_NO_PACKAGE means unpackaged");
        Require(!StorePackage.IsPackagedResult(5), "unexpected error means unpackaged");
        Require(!StorePackage.DetectPackaged(), "test process runs unpackaged");

        var now = DateTimeOffset.UtcNow;
        var duePrefs = new AppPreferences { CheckForUpdatesOnStartup = true, LastUpdateCheckUtc = now.AddDays(-2) };
        var release = new UpdateRelease(
            "2.0.0",
            new Uri("https://github.com/efella/SideRow/releases/tag/v2.0.0"),
            [
                new UpdateAsset("SHA256SUMS", new Uri("https://github.com/efella/SideRow/releases/download/v2.0.0/SHA256SUMS"), 100),
                new UpdateAsset("SideRow-2.0.0-win-x64-Setup.exe", new Uri("https://github.com/efella/SideRow/releases/download/v2.0.0/SideRow-2.0.0-win-x64-Setup.exe"), 1000),
                new UpdateAsset("SideRow-2.0.0-win-x64.zip", new Uri("https://github.com/efella/SideRow/releases/download/v2.0.0/SideRow-2.0.0-win-x64.zip"), 1000),
                new UpdateAsset("SideRow-2.0.0-macos-arm64.zip", new Uri("https://github.com/efella/SideRow/releases/download/v2.0.0/SideRow-2.0.0-macos-arm64.zip"), 1000)
            ]);

        try
        {
            StorePackage.OverrideDetector = () => true;
            Require(StorePackage.IsPackaged, "OverrideDetector true");
            Require(!UpdateChecker.Due(duePrefs, now), "Due returns false when packaged via override");
            Require(!UpdateChecker.Due(duePrefs, now, isStorePackaged: true), "Due returns false when explicit packaged");

            var fileExistsCalled = false;
            var writableCalled = false;
            var storePlan = UpdateInstaller.ResolvePlan(
                release,
                OSPlatform.Windows,
                Architecture.X64,
                @"C:\Program Files\WindowsApps\SideRow",
                fileExists: _ => { fileExistsCalled = true; return true; },
                isDirectoryWritable: _ => { writableCalled = true; return true; });
            Require(storePlan.Kind == UpdateInstallKind.MicrosoftStore &&
                !storePlan.CanAutoUpdate &&
                storePlan.PackageAsset == null &&
                storePlan.ChecksumsAsset == null &&
                storePlan.Subtext == "Updates are managed by Microsoft Store.",
                "Microsoft Store plan returned");
            Require(!fileExistsCalled && !writableCalled, "Store plan must not probe baseDir");

            StorePackage.OverrideDetector = () => false;
            Require(!StorePackage.IsPackaged, "OverrideDetector false");
            Require(UpdateChecker.Due(duePrefs, now), "Due returns true when unpackaged");

            var winPlan = UpdateInstaller.ResolvePlan(
                release,
                OSPlatform.Windows,
                Architecture.X64,
                @"D:\Apps\SideRow",
                fileExists: p => p.EndsWith("SideRow.Desktop.exe", StringComparison.OrdinalIgnoreCase),
                isDirectoryWritable: _ => true);
            Require(winPlan.Kind == UpdateInstallKind.WindowsPortable && winPlan.CanAutoUpdate, "unpackaged Windows plan");

            var macPlan = UpdateInstaller.ResolvePlan(
                release,
                OSPlatform.OSX,
                Architecture.Arm64,
                "/Applications/SideRow.app/Contents/MacOS/",
                fileExists: _ => true,
                isDirectoryWritable: _ => true);
            Require(macPlan.Kind == UpdateInstallKind.MacAppBundle && macPlan.CanAutoUpdate, "unpackaged macOS plan");
        }
        finally
        {
            StorePackage.OverrideDetector = null;
        }
    }

    private static void CheckLinuxPlatformAndUpdates()
    {
        // Store package is always unpackaged on Linux
        Require(!StorePackage.IsPackaged || !OperatingSystem.IsLinux(), "Linux is never Store-packaged");

        // XDG path resolution
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = "/home/alex",
            ["XDG_DATA_HOME"] = "/custom/data",
            ["XDG_CONFIG_HOME"] = "/custom/config",
            ["XDG_CACHE_HOME"] = "relative/ignored"
        };
        string? GetEnv(string k) => env.GetValueOrDefault(k);
        string GetFolder(Environment.SpecialFolder f) => "/home/alex";

        Require(ToolPlatform.ResolveDataRoot(OSPlatform.Linux, GetEnv, GetFolder).Replace('\\', '/') == "/custom/data/SideRow",
            "XDG_DATA_HOME honored");
        Require(ToolPlatform.ResolveConfigRoot(OSPlatform.Linux, GetEnv, GetFolder).Replace('\\', '/') == "/custom/config/SideRow",
            "XDG_CONFIG_HOME honored");
        Require(ToolPlatform.ResolveCacheRoot(OSPlatform.Linux, GetEnv, GetFolder).Replace('\\', '/') == "/home/alex/.cache/SideRow",
            "relative XDG_CACHE_HOME falls back to ~/.cache");
        Require(ToolPlatform.ResolveToolsRoot(OSPlatform.Linux, GetEnv, GetFolder).Replace('\\', '/') == "/custom/data/SideRow/tools",
            "Linux tools root uses XDG data home");

        // Linux AppImage update plans
        var release = new UpdateRelease(
            "2.0.0",
            new Uri("https://github.com/efella/SideRow/releases/tag/v2.0.0"),
            [
                new UpdateAsset("SHA256SUMS", new Uri("https://github.com/efella/SideRow/releases/download/v2.0.0/SHA256SUMS"), 100),
                new UpdateAsset("SideRow-2.0.0-linux-x64.AppImage", new Uri("https://github.com/efella/SideRow/releases/download/v2.0.0/SideRow-2.0.0-linux-x64.AppImage"), 50_000_000)
            ]);

        var writablePlan = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Linux,
            Architecture.X64,
            "/tmp/.mount_SideRow/usr/bin",
            fileExists: p => p.Replace('\\', '/') == "/home/alex/Apps/SideRow.AppImage",
            isDirectoryWritable: p => p.Replace('\\', '/') == "/home/alex/Apps",
            isStorePackaged: false,
            appImagePath: "/home/alex/Apps/SideRow.AppImage");
        Require(writablePlan.Kind == UpdateInstallKind.LinuxAppImage && writablePlan.CanAutoUpdate &&
                writablePlan.PackageAsset?.Name == "SideRow-2.0.0-linux-x64.AppImage" &&
                writablePlan.TargetPath == "/home/alex/Apps/SideRow.AppImage", "Linux writable AppImage plan");

        var readOnlyPlan = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Linux,
            Architecture.X64,
            "/tmp/.mount_SideRow/usr/bin",
            fileExists: p => p.Replace('\\', '/') == "/opt/SideRow/SideRow.AppImage",
            isDirectoryWritable: _ => false,
            isStorePackaged: false,
            appImagePath: "/opt/SideRow/SideRow.AppImage");
        Require(readOnlyPlan.Kind == UpdateInstallKind.LinuxAppImageReadOnly && readOnlyPlan.CanAutoUpdate &&
                readOnlyPlan.PackageAsset?.Name == "SideRow-2.0.0-linux-x64.AppImage", "Linux read-only AppImage fallback plan");

        var noEnvPlan = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Linux,
            Architecture.X64,
            "/usr/local/bin",
            fileExists: _ => false,
            isDirectoryWritable: _ => false,
            isStorePackaged: false,
            appImagePath: "");
        Require(noEnvPlan.Kind == UpdateInstallKind.LinuxAppImageReadOnly && noEnvPlan.CanAutoUpdate, "Linux non-AppImage reveal fallback");

        var arm64Plan = UpdateInstaller.ResolvePlan(
            release,
            OSPlatform.Linux,
            Architecture.Arm64,
            "/usr/local/bin",
            fileExists: _ => false,
            isDirectoryWritable: _ => false,
            isStorePackaged: false,
            appImagePath: "");
        Require(arm64Plan.Kind == UpdateInstallKind.Unsupported && !arm64Plan.CanAutoUpdate, "Linux arm64 unsupported");

        // Linux AppImage swap script structure
        var script = UpdateInstaller.BuildLinuxAppImageSwapScript(
            12345,
            "/home/alex/My Apps/SideRow.AppImage",
            "/tmp/SideRow-Update/2.0.0/SideRow-2.0.0-linux-x64.AppImage",
            "/tmp/SideRow-Update/2.0.0",
            "/tmp/sr-apply-update-12345.sh",
            relaunch: true);
        Require(!script.Contains('\r'), "linux swap script LF-only");
        Require(script.Contains("'/home/alex/My Apps/SideRow.AppImage'", StringComparison.Ordinal), "linux swap script quotes target");
        Require(script.Contains("chmod 0755 \"$TARGET\"", StringComparison.Ordinal), "linux swap script sets +x");
        Require(script.Contains("mv \"$BACKUP\" \"$TARGET\"", StringComparison.Ordinal), "linux swap script rollback");
        Require(script.Contains("nohup \"$TARGET\"", StringComparison.Ordinal), "linux swap script relaunch");

        // Missing LibVLC error message includes actionable install instructions
        var vlcErr = App.FormatLinuxLibVlcError(new DllNotFoundException("libvlc.so.5"));
        Require(vlcErr.Contains("apt install", StringComparison.Ordinal) &&
                vlcErr.Contains("dnf install", StringComparison.Ordinal) &&
                vlcErr.Contains("pacman -S", StringComparison.Ordinal), "Linux libvlc actionable diagnostic");
    }
}
