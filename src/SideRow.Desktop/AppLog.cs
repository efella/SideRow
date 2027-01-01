using System.Globalization;

namespace SideRow.Desktop;

/// <summary>
/// A small text file with problems that have no place on screen. It stays on this computer. Two files of at most
/// 256 KB each are kept.
/// </summary>
internal static class AppLog
{
    private const long MaxBytes = 256 * 1024;
    private static readonly Lock Gate = new();

    internal static string Folder => Path.Combine(ToolPlatform.DataRoot, "logs");

    internal static void Write(string area, string message) => Write(Folder, area, message);

    internal static void Write(string folder, string area, string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {area}: {OneLine(message)}{Environment.NewLine}");
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, "siderow.log");
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
                    File.Move(file, Path.Combine(folder, "siderow.old.log"), overwrite: true);
                File.AppendAllText(file, line);
            }
        }
        // Playback goes on when the log can't be written, for example on a full disk.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Invite codes hold the key of a room, so they never reach the file.</summary>
    private static string OneLine(string text)
    {
        var line = string.Concat(DiscordInviteCodec.Redact(text).Select(c => char.IsControl(c) ? ' ' : c));
        return line.Length > 500 ? line[..500] + "…" : line;
    }
}
