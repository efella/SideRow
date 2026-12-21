using System.Security.Cryptography;
using System.Text;

namespace WatchTogether.Desktop;

internal sealed class SubtitleCache : IDisposable
{
    private const int MaxSubtitleBytes = 16 * 1024 * 1024;
    private const int MaxCacheBytes = 64 * 1024 * 1024;
    private const int MaxCacheFiles = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly EncodingProvider LegacyEncodings = CodePagesEncodingProvider.Instance;
    private readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    private string? directory;
    private int cachedBytes;
    private bool disposed;

    public int CodePage { get; set; }

    public string ForPlayback(string path, string language,int percent=100)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".srt" or ".ass" or ".ssa" or ".vtt"))
            return path;

        try
        {
            using var input = File.OpenRead(path);
            var length = input.Length;
            if (length is 0 or > MaxSubtitleBytes)
                return path;

            var bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1)
                return path;

            var subtitle = Decode(bytes, language);
            if(percent!=100 && extension is ".ass" or ".ssa")
                subtitle=AssScaler.Scale(subtitle??StrictUtf8.GetString(bytes),percent);
            if (subtitle is null)
                return path;

            var utf8 = StrictUtf8.GetBytes(subtitle);
            var key = Convert.ToHexString(SHA256.HashData(utf8)) + extension;
            if (files.TryGetValue(key, out var cachedPath))
                return cachedPath;
            if (files.Count >= MaxCacheFiles || utf8.Length > MaxCacheBytes - cachedBytes)
                return path;

            directory ??= Directory.CreateTempSubdirectory("WatchTogether-subtitles-").FullName;
            // Keep the language suffix visible to VLC after transcoding.
            var code = Sidecar.Describe(path).Language;
            cachedPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(key) + "." + code + extension);
            try
            {
                File.WriteAllBytes(cachedPath, utf8);
            }
            catch
            {
                DeleteFile(cachedPath);
                throw;
            }
            files.Add(key, cachedPath);
            cachedBytes += utf8.Length;
            return cachedPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }

    private string? Decode(ReadOnlySpan<byte> bytes, string language)
    {
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 }))
            return new UTF32Encoding(false, false, true).GetString(bytes[4..]);
        if (bytes.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF }))
            return new UTF32Encoding(true, false, true).GetString(bytes[4..]);
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE }))
            return new UnicodeEncoding(false, false, true).GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xFE, 0xFF }))
            return new UnicodeEncoding(true, false, true).GetString(bytes[2..]);

        // A NUL without a recognized BOM may indicate a binary file or BOM-less UTF-16.
        if (bytes.Contains((byte)0))
            return null;

        try
        {
            StrictUtf8.GetCharCount(bytes);
            return null;
        }
        catch (DecoderFallbackException)
        {
            if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
                return null;
        }

        // These byte values are Turkish letters in CP1254 and uncommon
        // Icelandic letters or Y with acute in CP1252.
        var codePage = CodePage != 0 ? CodePage : language switch
        {
            "tr" => 1254,
            "is" => 1252,
            _ => bytes.IndexOfAny((ReadOnlySpan<byte>)[0xD0, 0xDD, 0xDE, 0xF0, 0xFD, 0xFE]) >= 0
                ? 1254 : 1252
        };
        return LegacyEncodings.GetEncoding(codePage)?.GetString(bytes);
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        foreach (var path in files.Values)
            DeleteFile(path);
        if (directory is not null)
        {
            try { Directory.Delete(directory); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
