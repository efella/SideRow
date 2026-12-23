using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal readonly record struct CropRect(int Width, int Height, int X, int Y)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public string ToVlcGeometry() => $"{Width}:{Height}";
}

internal readonly record struct CropDetectResult(
    bool Detected,
    CropRect? Crop,
    int SourceWidth,
    int SourceHeight,
    bool FfmpegMissing = false)
{
    public string? Geometry => Detected && Crop is { } c ? c.ToVlcGeometry() : null;
}

internal static class VideoCropDetector
{
    private static readonly Regex CropRegex = new(
        @"crop=(?<w>\d+):(?<h>\d+):(?<x>\d+):(?<y>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SourceDimsRegex = new(
        @"Stream #.*Video:.*?,\s*(?<w>\d{2,5})x(?<h>\d{2,5})(?:\s|,|\[|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly double[] SampleFractions = [0.12, 0.26, 0.42, 0.58, 0.74, 0.88];

    internal static CropRect[] ParseCropSamples(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return [];
        var list = new List<CropRect>();
        foreach (Match m in CropRegex.Matches(stderr))
        {
            if (int.TryParse(m.Groups["w"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var w) &&
                int.TryParse(m.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var h) &&
                int.TryParse(m.Groups["x"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var x) &&
                int.TryParse(m.Groups["y"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var y) &&
                w > 0 && h > 0 && x >= 0 && y >= 0)
            {
                list.Add(new CropRect(w, h, x, y));
            }
        }
        return list.ToArray();
    }

    internal static (int Width, int Height) ParseSourceDimensions(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return (0, 0);
        var m = SourceDimsRegex.Match(stderr);
        if (m.Success &&
            int.TryParse(m.Groups["w"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var w) &&
            int.TryParse(m.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var h) &&
            w > 0 && h > 0)
        {
            return (w, h);
        }
        return (0, 0);
    }

    internal static CropRect? ComputeUnion(IReadOnlyList<CropRect> samples, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || samples.Count == 0) return null;

        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxR = 0;
        var maxB = 0;
        var validCount = 0;

        foreach (var s in samples)
        {
            if (s.X < 0 || s.Y < 0 || s.Width <= 0 || s.Height <= 0) continue;
            if (s.Right > sourceWidth || s.Bottom > sourceHeight) continue;
            if (s.Width < sourceWidth * 0.40 || s.Height < sourceHeight * 0.40) continue;

            if (s.X < minX) minX = s.X;
            if (s.Y < minY) minY = s.Y;
            if (s.Right > maxR) maxR = s.Right;
            if (s.Bottom > maxB) maxB = s.Bottom;
            validCount++;
        }

        if (validCount == 0) return null;

        var topBar = Math.Max(0, minY);
        var bottomBar = Math.Max(0, sourceHeight - maxB);
        var leftBar = Math.Max(0, minX);
        var rightBar = Math.Max(0, sourceWidth - maxR);

        var trimY = Math.Min(topBar, bottomBar) & ~1;
        var trimX = Math.Min(leftBar, rightBar) & ~1;

        var croppedW = sourceWidth - 2 * trimX;
        var croppedH = sourceHeight - 2 * trimY;

        if ((sourceWidth - croppedW) + (sourceHeight - croppedH) < 16) return null;
        if (croppedW < sourceWidth * 0.40 || croppedH < sourceHeight * 0.40) return null;

        return new CropRect(croppedW, croppedH, trimX, trimY);
    }

    internal static async Task<string?> ResolveFfmpegAsync(Task<ToolPair?> discovery, string? preferredToolFolder)
    {
        try
        {
            if (await discovery.ConfigureAwait(false) is { } pair && File.Exists(pair.Ffmpeg))
                return pair.Ffmpeg;
        }
        catch (Exception) { }

        foreach (var dir in DependencyManager.Candidates(preferredToolFolder, ToolPlatform.Local, ToolPlatform.Bundled, ToolPlatform.SearchPath))
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir)) continue;
                var candidate = ToolPlatform.Encoder(dir);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }

    internal static async Task<CropDetectResult> DetectAsync(
        string mediaPath,
        double durationSeconds,
        int sourceWidth,
        int sourceHeight,
        string? ffmpegPath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            return new CropDetectResult(false, null, sourceWidth, sourceHeight, FfmpegMissing: true);

        var timestamps = durationSeconds <= 1.0
            ? new[] { 0.0 }
            : SampleFractions.Select(f => Math.Max(0.0, durationSeconds * f)).ToArray();

        var allSamples = new List<CropRect>();
        var detectedW = sourceWidth;
        var detectedH = sourceHeight;

        foreach (var ts in timestamps)
        {
            ct.ThrowIfCancellationRequested();
            var stderr = await RunSampleAsync(ffmpegPath, mediaPath, ts, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(stderr)) continue;

            if (detectedW <= 0 || detectedH <= 0)
            {
                var (w, h) = ParseSourceDimensions(stderr);
                if (w > 0 && h > 0)
                {
                    detectedW = w;
                    detectedH = h;
                }
            }
            allSamples.AddRange(ParseCropSamples(stderr));
        }

        var union = ComputeUnion(allSamples, detectedW, detectedH);
        return new CropDetectResult(union.HasValue, union, detectedW, detectedH, FfmpegMissing: false);
    }

    private static async Task<string> RunSampleAsync(string ffmpegPath, string mediaPath, double seekSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var psi = ToolPlatform.Start(ffmpegPath);
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-nostdin");
            if (seekSeconds > 0.0)
            {
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(seekSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mediaPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("cropdetect=18:2:0");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("null");
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc == null) return "";

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            try
            {
                await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (Exception) { }
                try { await proc.WaitForExitAsync().ConfigureAwait(false); } catch (Exception) { }
                if (ct.IsCancellationRequested) throw;
                return "";
            }

            _ = await stdoutTask.ConfigureAwait(false);
            return await stderrTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return "";
        }
    }
}
