namespace SideRow.Desktop;

/// <summary>When the Transfer section of the side panel is open, and what its one-line summary says.</summary>
internal static class TransferSection
{
    internal enum Summary
    {
        None, InProgress, Checking, NoVideo, WaitingForGuests, EveryoneHasIt, EveryoneCanPlay, SomeoneNeedsIt, HostSends, PlaybackOnly, Link
    }

    /// <param name="CanSend">In a group only the host sends files.</param>
    /// <param name="Exact">Every file is the same one, not just a version that plays in step.</param>
    internal readonly record struct Room(string State, bool VideoOpen, bool Checking, int Others, int Matched, bool Exact,
        bool CanSend = true, bool PlaybackOnly = false, bool Link = false);

    /// <summary>A file on its way, or an offer that waits for an answer.</summary>
    public static bool Running(string state) => state is not ("idle" or "sent" or "received");

    public static Summary Describe(Room room) =>
        Running(room.State) ? Summary.InProgress :
        room.State == "received" ? Summary.None :
        room.PlaybackOnly ? Summary.PlaybackOnly :
        room.Link ? Summary.Link :
        !room.VideoOpen ? Summary.NoVideo :
        room.Checking ? Summary.Checking :
        room.Others == 0 ? Summary.WaitingForGuests :
        room.Matched >= room.Others ? room.Exact ? Summary.EveryoneHasIt : Summary.EveryoneCanPlay :
        room.CanSend ? Summary.SomeoneNeedsIt : Summary.HostSends;

    /// <summary>A running transfer is always shown. Otherwise the viewer's click counts until the summary changes.</summary>
    public static bool Expanded(Summary summary, bool? chosen) =>
        summary == Summary.InProgress || (chosen ?? summary is Summary.None or Summary.SomeoneNeedsIt);

    public static string TextKey(Summary summary) => summary switch
    {
        Summary.Checking => "transfer.summaryChecking",
        Summary.NoVideo => "transfer.summaryNoVideo",
        Summary.WaitingForGuests => "room.waitingForGuests",
        Summary.EveryoneHasIt => "transfer.summaryEveryoneHasIt",
        Summary.EveryoneCanPlay => "transfer.summaryEveryoneCanPlay",
        Summary.SomeoneNeedsIt => "transfer.summarySomeoneNeedsIt",
        Summary.HostSends => "room.hostSendsInGroup",
        Summary.PlaybackOnly => "transfer.summaryPlaybackOnly",
        Summary.Link => "transfer.summaryLink",
        _ => ""
    };
}
