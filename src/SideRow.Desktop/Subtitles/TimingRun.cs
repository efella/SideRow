using System.ComponentModel;

namespace SideRow.Desktop;

/// <summary>
/// One comparison of a subtitle. Its result may only be used while the person still waits for it, the same movie is open,
/// and the subtitle file has not changed.
/// </summary>
internal sealed class TimingRun : IDisposable
{
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    private readonly CancellationTokenSource cancel;
    private readonly (long, DateTime) file;

    internal TimingRun(string subtitle, string movie, TimeSpan? limit = null)
    {
        (Subtitle, Movie, file) = (subtitle, movie, Stamp(subtitle));
        cancel = new(limit ?? Limit);
        Token = cancel.Token;
    }

    internal string Subtitle { get; }
    internal string Movie { get; }
    internal CancellationToken Token { get; }
    /// <summary>Ended by the person, or because the movie or the room changed. Otherwise a cancelled run took too long.</summary>
    internal bool Stopped { get; private set; }

    /// <summary>Ends the helper and its programs at once. Safe to call at any time.</summary>
    internal void Stop()
    {
        Stopped = true;
        try { cancel.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal bool CanUse(string movie, IEnumerable<string> subtitles) =>
        !Stopped && !Token.IsCancellationRequested && movie == Movie && subtitles.Contains(Subtitle) && Stamp(Subtitle) == file;

    private static (long, DateTime) Stamp(string path) =>
        new FileInfo(path) is { Exists: true } info ? (info.Length, info.LastWriteTimeUtc) : default;

    public void Dispose() => cancel.Dispose();

    /// <summary>The key of the message for a result that changes nothing.</summary>
    internal static string Message(AlignmentStatus status) => status switch
    {
        AlignmentStatus.NoMatch => "timing.noMatch",
        AlignmentStatus.TooShort => "timing.tooShort",
        AlignmentStatus.NoReference => "timing.noReference",
        AlignmentStatus.NoSound => "timing.noSound",
        AlignmentStatus.LittleSpeech => "timing.littleSpeech",
        AlignmentStatus.VideoTooShort => "timing.videoTooShort",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    /// <summary>The key of the message for a comparison that could not finish.</summary>
    internal string Message(Exception problem, bool hasFfmpeg) => problem switch
    {
        // The helper may also end in the middle of a line then, which looks like another problem.
        _ when Token.IsCancellationRequested || problem is OperationCanceledException => Stopped ? "timing.cancelled" : "timing.tooSlow",
        SubbsException { Code: "subtitle" } => "timing.subtitleUnreadable",
        SubbsException { Code: "reference" } => "timing.referenceUnreadable",
        SubbsException { Code: "video" } => "timing.videoUnreadable",
        SubbsException { Code: "tools" } => hasFfmpeg ? "timing.toolFailed" : "timing.needsFfmpeg",
        SubbsException { Code: SubbsException.Crashed } => "timing.crashed",
        // The helper is missing or blocked.
        Win32Exception or FileNotFoundException => "timing.crashed",
        _ => "timing.failed"
    };
}
