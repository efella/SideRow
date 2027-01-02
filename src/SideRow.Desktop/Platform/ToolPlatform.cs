using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;

namespace SideRow.Desktop;

internal static partial class ToolPlatform
{
    private static OSPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;

    private static string ResolveXdgOrFallback(
        Func<string, string?> getEnv,
        string envName,
        Func<Environment.SpecialFolder, string> getFolder,
        params string[] fallbackSegments)
    {
        var envValue = getEnv(envName);
        if (!string.IsNullOrWhiteSpace(envValue) && IsAbsoluteUnixPath(envValue))
            return Path.Combine(envValue.Trim(), "SideRow");

        var home = getEnv("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = getFolder(Environment.SpecialFolder.UserProfile);

        var parts = new string[fallbackSegments.Length + 2];
        parts[0] = home;
        Array.Copy(fallbackSegments, 0, parts, 1, fallbackSegments.Length);
        parts[^1] = "SideRow";
        return Path.Combine(parts);
    }

    private static bool IsAbsoluteUnixPath(string path) => path.StartsWith('/');

    internal static string ResolveDataRoot(
        OSPlatform os,
        Func<string, string?> getEnv,
        Func<Environment.SpecialFolder, string> getFolder)
    {
        if (os == OSPlatform.OSX)
            return Path.Combine(getFolder(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "SideRow");
        if (os == OSPlatform.Linux)
            return ResolveXdgOrFallback(getEnv, "XDG_DATA_HOME", getFolder, ".local", "share");
        return Path.Combine(getFolder(Environment.SpecialFolder.LocalApplicationData), "SideRow");
    }

    internal static string ResolveConfigRoot(
        OSPlatform os,
        Func<string, string?> getEnv,
        Func<Environment.SpecialFolder, string> getFolder)
    {
        if (os == OSPlatform.OSX)
            return Path.Combine(getFolder(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "SideRow");
        if (os == OSPlatform.Linux)
            return ResolveXdgOrFallback(getEnv, "XDG_CONFIG_HOME", getFolder, ".config");
        return Path.Combine(getFolder(Environment.SpecialFolder.ApplicationData), "SideRow");
    }

    internal static string ResolveCacheRoot(
        OSPlatform os,
        Func<string, string?> getEnv,
        Func<Environment.SpecialFolder, string> getFolder)
    {
        if (os == OSPlatform.OSX)
            return Path.Combine(getFolder(Environment.SpecialFolder.UserProfile), "Library", "Caches", "SideRow");
        if (os == OSPlatform.Linux)
            return ResolveXdgOrFallback(getEnv, "XDG_CACHE_HOME", getFolder, ".cache");
        return Path.Combine(getFolder(Environment.SpecialFolder.LocalApplicationData), "SideRow", "Cache");
    }

    internal static string ResolveToolsRoot(
        OSPlatform os,
        Func<string, string?> getEnv,
        Func<Environment.SpecialFolder, string> getFolder) =>
        Path.Combine(ResolveDataRoot(os, getEnv, getFolder), "tools");

    internal static string DataRoot => TestRoot ?? ResolveDataRoot(CurrentPlatform, Environment.GetEnvironmentVariable, Environment.GetFolderPath);
    internal static string ConfigRoot => ResolveConfigRoot(CurrentPlatform, Environment.GetEnvironmentVariable, Environment.GetFolderPath);
    internal static string CacheRoot => TestRoot ?? ResolveCacheRoot(CurrentPlatform, Environment.GetEnvironmentVariable, Environment.GetFolderPath);
    /// <summary>Set by test builds, so that they neither read nor write what the person keeps in SideRow.</summary>
    internal static string? TestRoot { get; set; }
    internal static string ToolsRoot => Path.Combine(DataRoot, "tools");
    internal static string ThumbsRoot => Path.Combine(CacheRoot, "thumbs");
    internal static string Local => Path.Combine(DataRoot, "bin");
    internal static string Bundled => Path.Combine(AppContext.BaseDirectory, "bin");
    internal static string Core => TestCore ?? Path.Combine(Bundled, OperatingSystem.IsWindows() ? "subbs-core.exe" : "subbs-core");
    /// <summary>Set by tests that run without the packaged app.</summary>
    internal static string? TestCore { get; set; }
    internal static string Encoder(string folder) => Path.Combine(folder, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
    internal static string Probe(string folder) => Path.Combine(folder, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
    internal static IEnumerable<string> SearchPath => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().Trim('"'));

    internal static void RequireArm64(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[32];
        void Invalid() => throw new ToolException("tools.errorRun");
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
        if (image.PEHeaders.CoffHeader.Machine != Machine.Amd64) throw new ToolException("tools.errorRun");
    }

    /// <summary>Starts a program that must not wait for input.</summary>
    internal static Process Run(ProcessStartInfo start)
    {
        start.RedirectStandardInput = true;
        var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
        process.StandardInput.Close();
        return process;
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
