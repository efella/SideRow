using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;

namespace WatchTogether.Desktop;

internal static class ToolPlatform
{
    internal static string Local => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WatchTogether", "bin");
    internal static string Bundled => Path.Combine(AppContext.BaseDirectory, "bin");
    internal static string Core => Path.Combine(Bundled, "subbs-core.exe");
    internal static string Encoder(string folder) => Path.Combine(folder, "ffmpeg.exe");
    internal static string Probe(string folder) => Path.Combine(folder, "ffprobe.exe");
    internal static IEnumerable<string> SearchPath => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().Trim('"'));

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
