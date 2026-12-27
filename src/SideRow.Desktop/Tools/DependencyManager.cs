using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

/// <summary>A problem with a program the user chose or downloaded, with its text in the app's language.</summary>
internal sealed class ToolException(string key) : IOException(T(key));

internal sealed record ToolPair(string Ffmpeg, string Ffprobe, string Version, bool BurnIn);

internal static class DependencyManager
{
    internal static IEnumerable<string> Candidates(string? preferred, string local, string bundled, IEnumerable<string> path)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) yield return preferred;
        string? active = null;
        try { active = File.ReadAllText(Path.Combine(local, "active")).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (Guid.TryParseExact(active, "N", out var id)) yield return Path.Combine(local, id.ToString("N"));
        if (!OperatingSystem.IsMacOS()) yield return local;
        yield return bundled;
        if (OperatingSystem.IsMacOS())
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
            yield return "/opt/local/bin";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/usr/bin";
            yield return "/usr/local/bin";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        }
        foreach (var dir in path) yield return dir;
    }

    internal static Task<ToolPair?> Discover(string? preferred) => Task.Run(() => Find(
        Candidates(preferred, ToolPlatform.Local, ToolPlatform.Bundled, ToolPlatform.SearchPath)));

    internal static async Task<ToolPair?> Find(IEnumerable<string> candidates)
    {
        foreach (var dir in candidates.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            if (!Path.IsPathFullyQualified(dir) || !File.Exists(ToolPlatform.Encoder(dir)) || !File.Exists(ToolPlatform.Probe(dir))) continue;
            try { return await Verify(dir, false, default); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or OperationCanceledException or BadImageFormatException)
            { }
        }
        return null;
    }

    internal static async Task<ToolPair> Verify(string dir, bool lgpl, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        async Task<string> Run(string file, string option)
        {
            var info = ToolPlatform.Start(file);
            info.ArgumentList.Add("-hide_banner");
            info.ArgumentList.Add(option);
            using var child = Process.Start(info)!;
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); throw; }
            var result = await stdout + await stderr;
            if (child.ExitCode != 0) throw new ToolException("tools.errorRun");
            return result;
        }
        var ff = ToolPlatform.Encoder(dir);
        var probe = ToolPlatform.Probe(dir);
        if (!File.Exists(ff) || !File.Exists(probe)) throw new ToolException("tools.notFound");
        string? version = null;
        foreach (var file in new[] { ff, probe })
        {
            if (OperatingSystem.IsMacOS()) ToolPlatform.RequireArm64(file);
            else if (lgpl) ToolPlatform.RequireX64(file);
            var report = await Run(file, "-version");
            var match = Regex.Match(report, "^" + Path.GetFileNameWithoutExtension(file) + @" version (\S+)");
            if (!match.Success || (version != null && version != match.Groups[1].Value))
                throw new ToolException("tools.errorPair");
            version = match.Groups[1].Value;
            if (lgpl && (report.Contains("--enable-gpl") || report.Contains("--enable-nonfree") ||
                !(await Run(file, "-L")).Contains("GNU Lesser General Public License")))
                throw new ToolException("tools.errorRelease");
        }
        var encoders = await Run(ff, "-encoders");
        var muxers = await Run(ff, "-muxers");
        static bool Has(string report, string name) => Regex.IsMatch(report, @"(?m)^\s*\S+\s+" + name + @"\s");
        if (!Has(encoders, "mov_text") || !Has(encoders, "srt") || !Has(muxers, "matroska") || !Has(muxers, "mp4"))
            throw new ToolException("tools.errorFormats");
        var burn = Has(encoders, "libx264") && Has(await Run(ff, "-filters"), "subtitles");
        return new(ff, probe, version!, burn);
    }
}
