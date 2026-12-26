using LibVLCSharp.Shared;
using SideRow.Desktop.Localization;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

/// <summary>The host's saved position when a video is opened in a room. Only the host is asked, and
/// everyone else follows the answer.</summary>
public partial class MainWindow
{
    /// <summary>Someone who plays past this has started from the beginning.</summary>
    private const int ResumeOfferMs = 30_000;
    private long offeredPosition, chosenPosition = -1, chosenUntil, chosenSeek;

    private void SetupRoomResume()
    {
        ResumeForEveryone.Click += (_, _) => ChooseStart(offeredPosition);
        StartFromBeginning.Click += (_, _) => ChooseStart(0);
    }

    private void OfferSavedPosition(PlaybackMemory? saved)
    {
        chosenPosition = -1;
        offeredPosition = host && peer != null && saved != null ? saved.Position : 0;
        ResumeCard.IsVisible = false;
    }

    private void ChooseStart(long position)
    {
        offeredPosition = 0;
        ResumeCard.IsVisible = false;
        RestoreFocus();
        if (Math.Abs(player.Time - position) < 1000) return;
        chosenPosition = position;
        chosenUntil = Now + 5000;
        chosenSeek = 0;
        FollowChosenStart();
    }

    private void RoomResumeTick()
    {
        if (peer == null || !host) offeredPosition = 0;
        // Taken before playback has moved, so nobody has to rush the choice while the room gets ready.
        if (offeredPosition > 0 && Duration > 0 && (offeredPosition >= Duration || running && player.Time > ResumeOfferMs))
            offeredPosition = 0;
        var show = offeredPosition > 0 && Duration > 0 && Video.IsVisible && !browser.IsVisible && !miniPlayer;
        if (show && !ResumeCard.IsVisible)
        {
            ResumeTitle.Text = Display(MediaName);
            ResumeForEveryone.Content = Loc.Instance.Format("room.resumeForEveryone",
                ("time", Clock(offeredPosition, offeredPosition >= 3_600_000)));
        }
        ResumeCard.IsVisible = show;
        FollowChosenStart();
    }

    private void FollowChosenStart()
    {
        if (chosenPosition < 0) return;
        if (peer == null || !host || Now > chosenUntil) { chosenPosition = -1; return; }
        if (ready && BothReady)
        {
            var position = chosenPosition;
            chosenPosition = -1;
            Intent("seek", position);
            return;
        }
        // Nobody to tell yet. Whoever joins gets the host's position, so moving this player is enough.
        // VLC can drop a seek while it is still opening the file, hence the check and the retry.
        if (player.State == VLCState.Paused && Math.Abs(player.Time - chosenPosition) < 1000) { chosenPosition = -1; return; }
        if (chosenSeek != 0 && Now - chosenSeek < 600) return;
        SeekLocal(chosenPosition);
        chosenSeek = Now;
    }
}
