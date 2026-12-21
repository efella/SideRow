using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;

namespace WatchTogether.Desktop;

internal static partial class ToolPlatform
{
    internal static string DataRoot => Path.Combine(OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WatchTogether");
    internal static string ConfigRoot => Path.Combine(OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
        : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WatchTogether");
    internal static string CacheRoot => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "WatchTogether")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WatchTogether", "Cache");
    internal static string ThumbsRoot => Path.Combine(CacheRoot, "thumbs");
    internal static string Local => Path.Combine(DataRoot, "bin");
    internal static string Bundled => Path.Combine(AppContext.BaseDirectory, "bin");
    internal static string Core => Path.Combine(Bundled, OperatingSystem.IsMacOS() ? "subbs-core" : "subbs-core.exe");
    internal static string Encoder(string folder) => Path.Combine(folder, OperatingSystem.IsMacOS() ? "ffmpeg" : "ffmpeg.exe");
    internal static string Probe(string folder) => Path.Combine(folder, OperatingSystem.IsMacOS() ? "ffprobe" : "ffprobe.exe");
    internal static IEnumerable<string> SearchPath => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().Trim('"'));

    internal static void RequireArm64(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[32];
        void Invalid() => throw new InvalidDataException($"Expected a macOS ARM64 executable: {path}");
        const uint arm = 0x0100000c;
        static bool IsArm(ReadOnlySpan<byte> h) =>
            BinaryPrimitives.ReadUInt32LittleEndian(h) == 0xfeedfacf &&
            BinaryPrimitives.ReadUInt32LittleEndian(h[4..]) == arm &&
            BinaryPrimitives.ReadUInt32LittleEndian(h[12..]) == 2; // MH_EXECUTE

        file.ReadExactly(header);
        if (IsArm(header)) return;
        var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        var count = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        if (magic is not (0xcafebabe or 0xcafebabf) || count is 0 or > 64) Invalid();
        bool wide = magic == 0xcafebabf;
        file.Position = 8;
        for (int i = 0; i < count; i++)
        {
            file.ReadExactly(header[..(wide ? 32 : 20)]);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != arm) continue;
            var offset = wide ? BinaryPrimitives.ReadUInt64BigEndian(header[8..]) : BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
            var size = wide ? BinaryPrimitives.ReadUInt64BigEndian(header[16..]) : BinaryPrimitives.ReadUInt32BigEndian(header[12..]);
            if (size < 32 || offset > (ulong)file.Length || size > (ulong)file.Length - offset) Invalid();
            file.Position = (long)offset;
            file.ReadExactly(header);
            if (IsArm(header)) return;
            break;
        }
        Invalid();
    }

    internal static void RequireX64(string path)
    {
        using var stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        if (image.PEHeaders.CoffHeader.Machine != Machine.Amd64) throw new InvalidDataException("Expected Windows x64 binaries.");
    }

    internal static ProcessStartInfo Start(string file) => new(file)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };
}
