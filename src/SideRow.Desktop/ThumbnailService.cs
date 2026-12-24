using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;

namespace SideRow.Desktop;

internal sealed class ThumbnailService : IDisposable
{
    private static readonly string[] ArtworkNames = ["poster", "cover", "folder", "backdrop"];
    private static readonly string[] ArtworkExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private const int MaxMemoryBitmaps = 120;
    private const int DecodeWidth = 440;

    private readonly string _cacheDirectory;
    private readonly Func<Task<ToolPair?>> _getTools;
    private readonly SemaphoreSlim _extractGate = new(3, 3);
    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.Ordinal);
    private readonly object _bitmapLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Image)>> _bitmaps = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, Bitmap Image)> _lru = new();
    private bool _disposed;

    public ThumbnailService() : this(ToolPlatform.ThumbsRoot, () => Task.FromResult<ToolPair?>(null)) { }

    internal ThumbnailService(string cacheDirectory, Func<Task<ToolPair?>> getTools)
    {
        _cacheDirectory = cacheDirectory;
        _getTools = getTools;
    }

    public string CacheDirectory => _cacheDirectory;

    public static string CacheKey(string mediaPath, long fileSize, long lastWriteTicks)
    {
        var full = Path.GetFullPath(mediaPath);
        var normalized = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        var input = $"{normalized}|{fileSize}|{lastWriteTicks}|v1";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    public static double ComputeSeekSeconds(double durationSeconds)
    {
        if (double.IsNaN(durationSeconds) || double.IsInfinity(durationSeconds) || durationSeconds <= 0)
            return 15.0;
        if (durationSeconds < 5.0)
            return Math.Max(0.0, durationSeconds * 0.12);
        return Math.Clamp(durationSeconds * 0.12, 2.0, Math.Max(2.0, durationSeconds - 2.0));
    }

    public static string? FindFolderArtwork(string mediaPath, string? showRoot = null)
    {
        var dirs = new List<string>(2);
        var mediaDir = Path.GetDirectoryName(mediaPath);
        if (!string.IsNullOrEmpty(mediaDir)) dirs.Add(mediaDir);
        if (!string.IsNullOrEmpty(showRoot) &&
            !string.Equals(showRoot, mediaDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            dirs.Add(showRoot);

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var baseName in ArtworkNames)
            {
                foreach (var ext in ArtworkExtensions)
                {
                    var candidate = Path.Combine(dir, baseName + ext);
                    try
                    {
                        var info = new FileInfo(candidate);
                        if (info.Exists && info.Length > 0 && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                            return candidate;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
            }
        }
        return null;
    }

    public async Task<string?> GetThumbnailPathAsync(string mediaPath, bool preferFolderArtwork = true,
        string? showRoot = null, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mediaPath)) return null;
        if (preferFolderArtwork && FindFolderArtwork(mediaPath, showRoot) is string artwork)
            return artwork;

        FileInfo info;
        try { info = new FileInfo(mediaPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        if (!info.Exists || info.Length == 0) return null;

        var key = CacheKey(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        var cachePath = Path.Combine(_cacheDirectory, key + ".jpg");
        if (File.Exists(cachePath))
        {
            try
            {
                if (new FileInfo(cachePath).Length > 0) return cachePath;
            }
            catch (IOException) { }
        }

        var task = _inflight.GetOrAdd(key, _ => ExtractAndCacheAsync(info.FullName, cachePath, key));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<Bitmap?> LoadBitmapAsync(string mediaPath, bool preferFolderArtwork = true,
        string? showRoot = null, CancellationToken ct = default)
    {
        if (_disposed) return null;
        var path = await GetThumbnailPathAsync(mediaPath, preferFolderArtwork, showRoot, ct).ConfigureAwait(false);
        if (path == null || ct.IsCancellationRequested || _disposed) return null;

        lock (_bitmapLock)
        {
            if (_bitmaps.TryGetValue(path, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Image;
            }
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (bytes.Length == 0 || _disposed || ct.IsCancellationRequested) return null;
            using var ms = new MemoryStream(bytes);
            var bitmap = Bitmap.DecodeToWidth(ms, DecodeWidth);
            lock (_bitmapLock)
            {
                if (_disposed)
                {
                    bitmap.Dispose();
                    return null;
                }
                if (_bitmaps.TryGetValue(path, out var existing))
                {
                    bitmap.Dispose();
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    return existing.Value.Image;
                }
                var added = _lru.AddFirst((path, bitmap));
                _bitmaps[path] = added;
                while (_lru.Count > MaxMemoryBitmaps && _lru.Last is { } oldest)
                {
                    _lru.RemoveLast();
                    _bitmaps.Remove(oldest.Value.Key);
                    oldest.Value.Image.Dispose();
                }
                return bitmap;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<string?> ExtractAndCacheAsync(string mediaPath, string cachePath, string key)
    {
        await _extractGate.WaitAsync().ConfigureAwait(false);
        string? tempPath = null;
        try
        {
            if (_disposed) return null;
            if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0) return cachePath;

            var (ffmpeg, ffprobe) = await ResolveBinariesAsync().ConfigureAwait(false);
            if (ffmpeg == null) return null;

            Directory.CreateDirectory(_cacheDirectory);
            double duration = ffprobe != null ? await ProbeDurationAsync(ffprobe, mediaPath).ConfigureAwait(false) : 0;
            double seek = ComputeSeekSeconds(duration);

            tempPath = Path.Combine(_cacheDirectory, $"{key}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp.jpg");
            var ok = await RunFfmpegFrameAsync(ffmpeg, mediaPath, seek, tempPath).ConfigureAwait(false);
            if (!ok && seek > 0.0)
                ok = await RunFfmpegFrameAsync(ffmpeg, mediaPath, 0.0, tempPath).ConfigureAwait(false);
            if (!ok || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                return null;

            File.Move(tempPath, cachePath, overwrite: true);
            tempPath = null;
            return cachePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (tempPath != null)
            {
                try { File.Delete(tempPath); } catch (IOException) { }
            }
            _inflight.TryRemove(key, out _);
            _extractGate.Release();
        }
    }

    private async Task<(string? Ffmpeg, string? Ffprobe)> ResolveBinariesAsync()
    {
        try
        {
            if (await _getTools().ConfigureAwait(false) is { } pair)
                return (pair.Ffmpeg, pair.Ffprobe);
        }
        catch (Exception) { }

        var dirs = new List<string>();
        if (Directory.Exists(ToolPlatform.Local))
        {
            var activeFile = Path.Combine(ToolPlatform.Local, "active");
            if (File.Exists(activeFile))
            {
                try
                {
                    var guid = File.ReadAllText(activeFile).Trim();
                    if (guid.Length > 0) dirs.Add(Path.Combine(ToolPlatform.Local, guid));
                }
                catch (IOException) { }
            }
            dirs.Add(ToolPlatform.Local);
        }
        dirs.Add(ToolPlatform.Bundled);
        if (OperatingSystem.IsMacOS())
        {
            dirs.Add("/opt/homebrew/bin");
            dirs.Add("/usr/local/bin");
            dirs.Add("/opt/local/bin");
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        }
        else if (OperatingSystem.IsLinux())
        {
            dirs.Add("/usr/bin");
            dirs.Add("/usr/local/bin");
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        }
        dirs.AddRange(ToolPlatform.SearchPath);

        string? foundFfmpeg = null;
        string? foundFfprobe = null;
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var enc = ToolPlatform.Encoder(dir);
            if (foundFfmpeg == null && File.Exists(enc))
            {
                foundFfmpeg = enc;
                var prb = ToolPlatform.Probe(dir);
                if (File.Exists(prb)) foundFfprobe = prb;
                break;
            }
        }
        return (foundFfmpeg, foundFfprobe);
    }

    private static async Task<double> ProbeDurationAsync(string ffprobe, string mediaPath)
    {
        try
        {
            var psi = ToolPlatform.Start(ffprobe);
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("format=duration");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("default=nw=1:nk=1");
            psi.ArgumentList.Add(mediaPath);
            using var proc = Process.Start(psi);
            if (proc == null) return 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var text = (await stdoutTask.ConfigureAwait(false)).Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                ? seconds : 0;
        }
        catch (Exception) { return 0; }
    }

    private static async Task<bool> RunFfmpegFrameAsync(string ffmpeg, string mediaPath, double seekSeconds, string outputPath)
    {
        try
        {
            var psi = ToolPlatform.Start(ffmpeg);
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-y");
            if (seekSeconds > 0.0)
            {
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(seekSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mediaPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add($"scale={DecodeWidth}:-2:force_original_aspect_ratio=decrease");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("4");
            psi.ArgumentList.Add(outputPath);
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_bitmapLock)
        {
            foreach (var item in _lru) item.Image.Dispose();
            _lru.Clear();
            _bitmaps.Clear();
        }
        _extractGate.Dispose();
    }
}
