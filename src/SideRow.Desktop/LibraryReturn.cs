namespace SideRow.Desktop;

/// <summary>Going back from the player to the Library.</summary>
internal static class LibraryReturn
{
    internal enum Step { Nothing, CloseVideo, Ask }

    /// <summary>Any open video has a way back, however it was opened. The mini-player has no header.</summary>
    public static bool ButtonVisible(bool loaded, bool miniPlayer) => loaded && !miniPlayer;

    /// <summary>Closing the video pauses a connected room for everyone, so the viewer decides first.</summary>
    public static Step Next(bool loaded, bool connected) =>
        !loaded ? Step.Nothing : connected ? Step.Ask : Step.CloseVideo;
}
