using Avalonia.Media;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private bool? transferChoice;
    private TransferSection.Summary transferSummary;

    private void SetupTransferSection() => TransferHeader.Click += (_, _) =>
    {
        transferChoice = !TransferPanel.IsVisible;
        RefreshTransferSection();
    };

    /// <summary>For actions that need the controls inside, whatever the summary says.</summary>
    private void OpenTransferSection()
    {
        RefreshTransferSection();
        transferChoice = true;
        RefreshTransferSection();
    }

    private void RefreshTransferSection()
    {
        if (!TransferCard.IsVisible) return;
        int others, matched;
        bool exact;
        if (host)
        {
            var present = guests.Values.Where(guest => !guest.Gone).ToArray();
            (others, matched) = (present.Length, present.Count(Matched));
            exact = present.All(guest => Tier(guest) == "Exact Match");
        }
        else
        {
            others = InRoom ? 1 : 0;
            matched = MatchKind is "Exact Match" or "Compatible" || localOverride && remoteOverride ? 1 : 0;
            exact = MatchKind == "Exact Match";
        }
        var summary = TransferSection.Describe(new(transfer.State, loaded, hashing != null, others, matched, exact,
            host || !Group, timelineOnly, IsUrlPlayback));
        if (summary != transferSummary)
        {
            transferSummary = summary;
            transferChoice = null;
        }
        var key = TransferSection.TextKey(summary);
        TransferSummary.Text = key == "" ? "" : T(key);
        TransferSummary.IsVisible = key != "";
        TransferSummary.Foreground = summary is TransferSection.Summary.EveryoneHasIt or TransferSection.Summary.EveryoneCanPlay
            ? Brushes.MediumSeaGreen : Brush.Parse("#ADADAD");
        TransferPanel.IsVisible = TransferSection.Expanded(summary, transferChoice ?? (PendingSeasonButton.IsVisible ? true : null));
        ((RotateTransform)TransferChevron.RenderTransform!).Angle = TransferPanel.IsVisible ? 90 : 0;
    }
}
