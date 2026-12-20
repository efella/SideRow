using System.Security.Cryptography;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private static async Task CheckFingerprints()
    {
        static void Check(bool passed, string message)
        {
            if (!passed)
                throw new InvalidOperationException(message);
        }

        const int edge = 64 * 1024;
        var directory = Directory.CreateTempSubdirectory("WatchTogether-fingerprints-");
        var source = Path.Combine(directory.FullName, "source.mkv");
        var renamed = Path.Combine(directory.FullName, "renamed.mkv");
        var small = Path.Combine(directory.FullName, "small.mkv");
        try
        {
            var first = new byte[edge];
            var last = new byte[edge];
            Random.Shared.NextBytes(first);
            Random.Shared.NextBytes(last);
            await File.WriteAllBytesAsync(source, [.. first, 99, 98, 97, .. last]);
            byte[] expectedInput = [3, 0, 2, 0, 0, 0, 0, 0, .. first, .. last];
            var expected = Convert.ToHexString(SHA256.HashData(expectedInput));
            var fingerprint = await MediaIdentity.ComputeAsync(source, CancellationToken.None);
            Check(fingerprint == expected, "The fingerprint must use the little-endian length and the first and last 64 KiB.");
            Check(MediaIdentity.Cached(source) == fingerprint && MediaIdentity.Locate(fingerprint) == source,
                "A computed fingerprint should be cached and locatable.");

            File.Move(source, renamed);
            Check(MediaIdentity.Cached(source) == "" && MediaIdentity.Locate(fingerprint) == null,
                "The old path should become unavailable after a rename.");
            Check(await MediaIdentity.ComputeAsync(renamed, CancellationToken.None) == fingerprint
                && MediaIdentity.Locate(fingerprint) == renamed, "The fingerprint should survive a rename.");

            var previousWriteTime = File.GetLastWriteTimeUtc(renamed);
            first[0] ^= 0xff;
            await File.WriteAllBytesAsync(renamed, [.. first, 99, 98, 97, .. last]);
            File.SetLastWriteTimeUtc(renamed, previousWriteTime.AddMinutes(2));
            Check(MediaIdentity.Cached(renamed) == "" && MediaIdentity.Locate(fingerprint) == null,
                "A timestamp change should invalidate a cached result even when the file size is unchanged.");
            var updated = await MediaIdentity.ComputeAsync(renamed, CancellationToken.None);
            Check(updated != fingerprint && MediaIdentity.Locate(updated) == renamed,
                "Recomputing changed media should update the fingerprint and its lookup.");

            var stamp=File.GetLastWriteTimeUtc(renamed);
            first[0]^=0xff;
            await File.WriteAllBytesAsync(renamed, [.. first, 99, 98, 97, .. last]);
            File.SetLastWriteTimeUtc(renamed,stamp);
            MediaIdentity.Invalidate(renamed);
            Check(MediaIdentity.Locate(updated)==null && MediaIdentity.Cached(renamed)=="",
                "Explicit invalidation must evict a same-size, same-time replacement.");
            Check(await MediaIdentity.ComputeAsync(renamed,CancellationToken.None)==fingerprint,
                "The replacement must be fingerprinted again.");

            await File.WriteAllBytesAsync(small, [8, 9, 10]);
            byte[] smallInput = [3, 0, 0, 0, 0, 0, 0, 0, 8, 9, 10];
            Check(await MediaIdentity.ComputeAsync(small, CancellationToken.None)
                == Convert.ToHexString(SHA256.HashData(smallInput)),
                "The fingerprint should include every byte of a small file once.");
            previousWriteTime = File.GetLastWriteTimeUtc(small);
            await File.WriteAllBytesAsync(small, [8, 9, 10, 11]);
            File.SetLastWriteTimeUtc(small, previousWriteTime);
            Check(MediaIdentity.Cached(small) == "", "A size change should invalidate a cached result at the same timestamp.");

            Check(MediaIdentity.Match("", updated, "", "", 10_000, 10_000, 25, 25) == "Waiting",
                "An unavailable fingerprint should wait for identification.");
            Check(MediaIdentity.Match(fingerprint, fingerprint, "", "", 0, 0, 0, 0) == "Exact Match",
                "Equal fingerprints should match without duration or frame-rate metadata.");
            var manifest = new string('A', 64);
            Check(MediaIdentity.Match(fingerprint, updated, manifest, manifest, 10_000, 10_000, 0, 0) == "Exact Match"
                && MediaIdentity.Match("", "", manifest, manifest, 10_000, 10_000, 0, 0) == "Exact Match",
                "Equal manifests should identify matching media when fingerprints differ or are unavailable.");
            Check(MediaIdentity.Match(fingerprint, updated, "", "", 10_000, 11_500, 25, 25.05) == "Compatible",
                "Compatibility should include a 1,500 ms and 0.05 fps difference.");
            foreach (var difference in new[] { 1_501, 2_000 })
                Check(MediaIdentity.Match(fingerprint, updated, "", "", 10_000, 10_000 + difference, 25, 25) == "Mismatch",
                    $"A {difference} ms difference should be a mismatch.");
            Check(MediaIdentity.Match(fingerprint, updated, "", "", 10_000, 10_000, 25, 25.051) == "Mismatch",
                "A frame-rate difference above 0.05 fps should be a mismatch.");
            Check(MediaIdentity.Match("short", "short", "", "", 10_000, 10_000, 25, 25) == "Waiting",
                "Invalid fingerprint lengths should wait for identification.");
            Check(MediaIdentity.Match(fingerprint, updated, "", "", 0, 0, 25, 25) == "Mismatch"
                && MediaIdentity.Match(fingerprint, updated, "", "", 10_000, 10_000, 0, 0) == "Mismatch",
                "Compatibility should require positive durations and frame rates.");
        }
        finally
        {
            File.Delete(source);
            File.Delete(renamed);
            File.Delete(small);
            directory.Delete();
        }
    }
}
