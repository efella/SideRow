namespace SideRow.Desktop;

/// <summary>The room engine reports in English. This finds the text in the app's language.</summary>
internal static class EngineText
{
    internal static readonly Dictionary<string, string> Keys = new()
    {
        ["Sharing subtitle…"] = "transfer.sharingSubtitle",
        ["Waiting for your partner to choose a folder."] = "transfer.waitingFolder",
        ["Preparing subtitle…"] = "transfer.preparing",
        ["Hashing the selected files…"] = "transfer.preparing",
        ["Disconnected. Ask the host to offer the file again."] = "transfer.disconnected",
        ["Connection lost. Verified chunks are saved."] = "transfer.connectionLost",
        ["Connection interrupted. Resuming verified chunks…"] = "transfer.connectionLost",
        ["Waiting for partner approval…"] = "transfer.waitingApproval",
        ["Trying a direct connection…"] = "room.connecting",
        ["Connecting…"] = "room.connecting",
        ["Connecting directly…"] = "room.connecting",
        ["Connecting with relay permission…"] = "room.connecting",
        ["Connected. Checking transfer…"] = "transfer.summaryChecking",
        ["Waiting for an upload slot…"] = "transfer.waitingSlot",
        ["Partner verified the download."] = "transfer.complete",
        ["Transfer paused. Verified chunks are saved."] = "transfer.paused",
        ["Season verified and saved."] = "transfer.saved",
        ["Subtitle received."] = "transfer.saved",
        ["Verified and saved."] = "transfer.saved",
        ["Checking subtitle…"] = "transfer.summaryChecking",
        ["Checking saved chunks…"] = "transfer.summaryChecking",
        ["Verifying complete files…"] = "transfer.summaryChecking",
        ["Looking for matching local episodes and subtitles…"] = "transfer.summaryChecking",
        ["Partner is busy. Offer the movie again."] = "transfer.partnerBusy",
        ["Partner stopped the transfer. Partial files kept."] = "transfer.partnerStopped",
        ["Incoming subtitle."] = "transfer.incomingSubtitle",
        ["Choose a folder to check for existing episodes and receive the season."] = "transfer.chooseDownloadDir",
        ["Choose a folder to receive this movie."] = "transfer.chooseDownloadDir",
        ["Stopped. Choose the same folder next time to resume."] = "transfer.stoppedResume",
        ["Stopped."] = "transfer.stopped",
        ["Stopped for replacement."] = "transfer.stopped",
        ["Insufficient disk space"] = "transfer.noSpace",
        ["This drive is formatted as FAT32, which can't hold files of 4 GiB or more"] = "transfer.fat32",
        ["Download already open"] = "transfer.partialBusy",
        ["No available recipients."] = "transfer.noRecipients",
        ["Room unavailable. Check invite, connection and HTTPS relay."] = "errors.roomUnavailable",
        ["Invite expired. Create a fresh room."] = "errors.inviteExpiredHost",
        ["Invite expired. Ask for a new code."] = "errors.inviteExpiredGuest",
        ["Could not join. Check the invite and relay settings."] = "errors.joinFailed"
    };

    /// <summary>Why a transfer stopped when the file that was being sent can't be read.</summary>
    /// <returns>An empty string for a reason that this version doesn't know.</returns>
    public static string SourceProblem(string? reason, string? file, bool sender)
    {
        if (string.IsNullOrEmpty(file)) return "";
        var key = reason switch
        {
            "missing" => "Missing", "disconnected" => "Disconnected", "changed" => "Changed", "unreadable" => "Unreadable", _ => ""
        };
        return key == "" ? "" : T((sender ? "transfer.source" : "transfer.partnerSource") + key, ("file", file));
    }

    public static string Translate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (Keys.TryGetValue(text, out var key)) return T(key);
        const string progress = "Preparing files… ";
        return text.StartsWith(progress, StringComparison.Ordinal) ? $"{T("transfer.preparing")} {text[progress.Length..]}" : text;
    }
}
