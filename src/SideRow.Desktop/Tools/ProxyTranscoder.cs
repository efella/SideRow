using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SideRow.Desktop;

internal sealed record ProxyPreset(
    string Id,
    string LabelKey,
    int MaxHeight,
    string VideoBitrate,
    string MaxRate,
    string BufSize,
    string AudioBitrate,
    int ApproxTotalKbps)
{
    public static readonly ProxyPreset Fast1080p = new("1080p-fast", "proxy.preset1080pFast", 1080, "6000k", "7200k", "12000k", "160k", 6160);
    public static readonly ProxyPreset Light720p = new("720p-light", "proxy.preset720pLight", 720, "3000k", "3600k", "6000k", "160k", 3160);
    public static readonly ProxyPreset UltraLight720p = new("720p-ultralight", "proxy.preset720pUltra", 720, "1500k", "1800k", "3000k", "160k", 1660);

    public static readonly ProxyPreset[] All = [Fast1080p, Light720p, UltraLight720p];
}

internal sealed record ProxyTranscodeProgress(
    double Percent,
    string SpeedText,
    long CurrentBytes,
    long EstimatedTotalBytes,
    string Encoder,
    bool UsedSoftwareFallback);

internal sealed record ProxyTranscodeResult(
    string OutputPath,
    string Encoder,
    bool UsedSoftwareFallback,
    long OutputBytes);

internal sealed record ProxyCacheStats(int FileCount, long TotalBytes);

internal sealed class ProxyProgressParser
{
    private readonly long _durationMs;
    private readonly long _estimatedTotalBytes;
    private readonly string _encoder;
    private readonly bool _usedSoftwareFallback;

    private long _outTimeUs;
    private long _totalSize;
    private string _speed = "";

    public ProxyProgressParser(long durationMs, long estimatedTotalBytes, string encoder, bool usedSoftwareFallback)
    {
        _durationMs = durationMs;
        _estimatedTotalBytes = estimatedTotalBytes;
        _encoder = encoder;
        _usedSoftwareFallback = usedSoftwareFallback;
    }

    public ProxyTranscodeProgress? FeedLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var eq = line.IndexOf('=');
        if (eq <= 0) return null;

        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();

        switch (key)
        {
            case "out_time_us":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                    _outTimeUs = us;
                return null;
            case "out_time_ms":
                // Older FFmpeg reports microseconds under out_time_ms too.
                if (_outTimeUs == 0 && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var msOrUs) && msOrUs >= 0)
                    _outTimeUs = msOrUs;
                return null;
            case "total_size":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz) && sz >= 0)
                    _totalSize = sz;
                return null;
            case "speed":
                if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, "N/A", StringComparison.OrdinalIgnoreCase))
                    _speed = value;
                return null;
            case "progress":
                var pct = 0d;
                if (_durationMs > 0)
                {
                    var currentMs = _outTimeUs / 1000d;
                    pct = Math.Clamp(currentMs * 100d / _durationMs, 0d, 100d);
                }
                if (string.Equals(value, "end", StringComparison.OrdinalIgnoreCase))
                    pct = 100d;
                return new ProxyTranscodeProgress(pct, _speed, _totalSize, _estimatedTotalBytes, _encoder, _usedSoftwareFallback);
            default:
                return null;
        }
    }
}

internal static class ProxyTranscoder
{
    public const string SoftwareEncoder = "libx264";

    internal delegate Task<int> ProcessRunner(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        Action<string>? onStdoutLine,
        CancellationToken ct);

    public static string GetProxyCacheDirectory(string? cacheRoot = null) =>
        Path.Combine(cacheRoot ?? ToolPlatform.CacheRoot, "proxies");

    public static string BuildOutputPath(string inputPath, ProxyPreset preset, string? cacheRoot = null)
    {
        var dir = GetProxyCacheDirectory(cacheRoot);
        var stem = Path.GetFileNameWithoutExtension(inputPath);
        if (string.IsNullOrWhiteSpace(stem)) stem = "video";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(stem.Length, 48));
        foreach (var ch in stem)
        {
            if (sb.Length >= 48) break;
            if (char.IsControl(ch) || invalid.Contains(ch) || ch is '.' or ' ')
                sb.Append('_');
            else
                sb.Append(ch);
        }
        var safeStem = sb.ToString().Trim('_');
        if (safeStem.Length == 0) safeStem = "video";

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(inputPath + "|" + preset.Id));
        var hash8 = Convert.ToHexString(hashBytes.AsSpan(0, 4)).ToLowerInvariant();
        var fileName = $"{safeStem}.{preset.Id}.{hash8}.mp4";

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        var candidate = Path.GetFullPath(Path.Combine(rootFull, fileName));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(candidate) ?? "");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (!comparer.Equals(parent, rootFull))
            throw new InvalidOperationException("Proxy output path escaped cache directory.");
        return candidate;
    }

    public static string[] GetHardwareEncoderCandidates(OSPlatform? osOverride = null)
    {
        var os = osOverride ?? (
            OperatingSystem.IsWindows() ? OSPlatform.Windows :
            OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux);

        if (os == OSPlatform.Windows)
            return ["h264_nvenc", "h264_qsv", "h264_amf"];
        if (os == OSPlatform.OSX)
            return ["h264_videotoolbox"];
        return ["h264_nvenc", "h264_vaapi"];
    }

    public static string[] BuildProbeArguments(string encoder)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        if (string.Equals(encoder, "h264_vaapi", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-vaapi_device", "/dev/dri/renderD128"]);
        }
        args.AddRange(["-f", "lavfi", "-i", "color=c=black:s=64x64:d=0.1"]);
        if (string.Equals(encoder, "h264_vaapi", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-vf", "format=nv12,hwupload"]);
        args.AddRange(["-frames:v", "1", "-c:v", encoder, "-f", "null", "-"]);
        return args.ToArray();
    }

    public static string[] BuildEncodeArguments(string inputPath, string partOutputPath, ProxyPreset preset, string encoder)
    {
        var isVaapi = string.Equals(encoder, "h264_vaapi", StringComparison.OrdinalIgnoreCase);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y"
        };
        if (isVaapi)
            args.AddRange(["-vaapi_device", "/dev/dri/renderD128"]);

        args.AddRange(["-i", inputPath, "-map", "0:v:0", "-map", "0:a:0?"]);

        var scaleFilter = $"scale=-2:min(ih\\,{preset.MaxHeight})";
        if (isVaapi)
            scaleFilter += ",format=nv12,hwupload";
        args.AddRange(["-vf", scaleFilter]);

        args.AddRange(["-c:v", encoder]);
        switch (encoder.ToLowerInvariant())
        {
            case "h264_nvenc":
                args.AddRange(["-preset", "p4", "-rc", "vbr"]);
                break;
            case "h264_qsv":
                args.AddRange(["-preset", "veryfast"]);
                break;
            case "h264_amf":
                args.AddRange(["-quality", "speed"]);
                break;
            case "h264_videotoolbox":
                args.AddRange(["-allow_sw", "1"]);
                break;
            case "libx264":
                args.AddRange(["-preset", "veryfast"]);
                break;
        }

        args.AddRange(["-b:v", preset.VideoBitrate, "-maxrate", preset.MaxRate, "-bufsize", preset.BufSize]);
        if (!isVaapi)
            args.AddRange(["-pix_fmt", "yuv420p"]);

        args.AddRange([
            "-c:a", "aac", "-ac", "2", "-b:a", preset.AudioBitrate,
            "-sn",
            "-movflags", "+faststart",
            "-progress", "pipe:1", "-nostats",
            "-f", "mp4", partOutputPath
        ]);
        return args.ToArray();
    }

    public static long EstimateOutputBytes(long durationMs, ProxyPreset preset)
    {
        if (durationMs <= 0) return 0;
        var seconds = durationMs / 1000d;
        return (long)Math.Round(seconds * preset.ApproxTotalKbps * 1000d / 8d);
    }

    public static async Task<string> ProbeBestEncoderAsync(
        string ffmpegPath,
        CancellationToken ct = default,
        OSPlatform? osOverride = null,
        ProcessRunner? runner = null)
    {
        var run = runner ?? RunProcessAsync;
        foreach (var candidate in GetHardwareEncoderCandidates(osOverride))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var code = await run(ffmpegPath, BuildProbeArguments(candidate), null, timeout.Token).ConfigureAwait(false);
                if (code == 0)
                    return candidate;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Hardware probe failed — try next candidate or fall back to libx264.
            }
        }
        return SoftwareEncoder;
    }

    public static async Task<ProxyTranscodeResult> TranscodeAsync(
        string ffmpegPath,
        string inputPath,
        long durationMs,
        ProxyPreset preset,
        IProgress<ProxyTranscodeProgress>? progress = null,
        CancellationToken ct = default,
        string? cacheRoot = null,
        OSPlatform? osOverride = null,
        ProcessRunner? runner = null)
    {
        var run = runner ?? RunProcessAsync;
        var finalPath = BuildOutputPath(inputPath, preset, cacheRoot);
        var dir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(dir);
        var partPath = finalPath + ".part.mp4";
        var estimatedBytes = EstimateOutputBytes(durationMs, preset);

        var encoder = await ProbeBestEncoderAsync(ffmpegPath, ct, osOverride, run).ConfigureAwait(false);
        var usedFallback = false;

        try
        {
            TryDeleteFile(partPath);
            var parser = new ProxyProgressParser(durationMs, estimatedBytes, encoder, usedFallback);
            var args = BuildEncodeArguments(inputPath, partPath, preset, encoder);
            var exitCode = await run(ffmpegPath, args, line =>
            {
                var p = parser.FeedLine(line);
                if (p != null) progress?.Report(p);
            }, ct).ConfigureAwait(false);

            if (exitCode != 0 && !ct.IsCancellationRequested && !string.Equals(encoder, SoftwareEncoder, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                encoder = SoftwareEncoder;
                usedFallback = true;
                var swParser = new ProxyProgressParser(durationMs, estimatedBytes, encoder, usedFallback);
                var swArgs = BuildEncodeArguments(inputPath, partPath, preset, SoftwareEncoder);
                exitCode = await run(ffmpegPath, swArgs, line =>
                {
                    var p = swParser.FeedLine(line);
                    if (p != null) progress?.Report(p);
                }, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (exitCode != 0)
                throw new InvalidOperationException($"FFmpeg proxy encode failed (exit {exitCode}).");
            if (!File.Exists(partPath))
                throw new IOException("FFmpeg completed without writing the proxy output file.");

            File.Move(partPath, finalPath, overwrite: true);
            var size = new FileInfo(finalPath).Length;
            progress?.Report(new ProxyTranscodeProgress(100, "", size, estimatedBytes, encoder, usedFallback));
            return new ProxyTranscodeResult(finalPath, encoder, usedFallback, size);
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    public static ProxyCacheStats GetCacheStats(string? cacheRoot = null)
    {
        var dir = GetProxyCacheDirectory(cacheRoot);
        if (!Directory.Exists(dir)) return new ProxyCacheStats(0, 0);
        try
        {
            var files = Directory.EnumerateFiles(dir, "*.mp4", SearchOption.TopDirectoryOnly).ToArray();
            long bytes = 0;
            foreach (var f in files)
            {
                try { bytes += new FileInfo(f).Length; }
                catch (IOException) { }
            }
            return new ProxyCacheStats(files.Length, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ProxyCacheStats(0, 0);
        }
    }

    public static int ClearCache(string? cacheRoot = null)
    {
        var dir = GetProxyCacheDirectory(cacheRoot);
        if (!Directory.Exists(dir)) return 0;
        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.mp4", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return deleted;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<int> RunProcessAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        Action<string>? onStdoutLine,
        CancellationToken ct)
    {
        var info = ToolPlatform.Start(ffmpegPath);
        foreach (var arg in arguments)
            info.ArgumentList.Add(arg);

        using var proc = Process.Start(info) ?? throw new IOException("Could not start FFmpeg.");
        var stdoutTask = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                onStdoutLine?.Invoke(line);
        });
        var stderrTask = proc.StandardError.ReadToEndAsync();

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            try { await proc.WaitForExitAsync().ConfigureAwait(false); } catch { }
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return proc.ExitCode;
    }
}
