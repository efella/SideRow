using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

namespace SideRow.Desktop;

public partial class MainWindow
{
    /// <summary>Unfinished downloads in the real windows, deleted by the real room engine.</summary>
    private async Task CheckPartialDownloads()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("Partial downloads: " + what); }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static async Task Answer(Window owner, bool accept)
        {
            await Until(() => owner.OwnedWindows.OfType<ConfirmWindow>().Any(w => w.ConfirmButton.IsEnabled), "partial question");
            var question = owner.OwnedWindows.OfType<ConfirmWindow>().Single();
            Check(question.Body.Text!.Length > 20, "the question explains nothing");
            Click(accept ? question.ConfirmButton : question.CancelButton);
            await Until(() => !owner.OwnedWindows.OfType<ConfirmWindow>().Any(), "partial answer");
        }

        var root = Directory.CreateDirectory(Path.GetFullPath($"artifacts/partials-{Guid.NewGuid():N}/SideRow")).FullName;
        File.WriteAllText(Path.Combine(root, ".siderow-library.json"), "{\"app\":\"SideRow\",\"version\":1}\n");
        string Partial(string title, int days)
        {
            var part = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Movies", title)).FullName, ".0123456789ab.0.part");
            File.WriteAllBytes(part, new byte[3 << 20]);
            File.WriteAllBytes(part + ".map", [1]);
            foreach (var file in new[] { part, part + ".map" }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-days));
            return part;
        }
        var (old, recent) = (Partial("Old film (2020)", 20), Partial("New film (2021)", 2));
        var other = Path.Combine(Path.GetDirectoryName(old)!, "holiday.part");
        File.WriteAllText(other, "not a download");

        var page = new PlayerPreferences(prefs, storage.Summary, Cleanup, false);
        page.ConfigurePartials([root]);
        page.Show(this);
        page.Sections.SelectedItem = page.Sections.Items.OfType<TabItem>().Single(t => t.GetLogicalDescendants().Contains(page.PartialRows));
        await Until(() => page.PartialRows.Children.Count == 1, "old partial download listed");
        Button Delete() => page.PartialRows.GetLogicalDescendants().OfType<Button>().Single();
        Click(Delete());
        await Answer(page, false);
        Check(File.Exists(old), "Cancel deleted it");
        Click(Delete());
        await Answer(page, true);
        await Until(() => page.PartialRows.Children.Count == 0 && page.PartialStatus.Text!.Contains("MiB"), "it is gone from the list");
        Check(!File.Exists(old) && !File.Exists(old + ".map") && File.Exists(other) && File.Exists(recent), "the wrong files were deleted");
        page.Close();

        // The same in the transfer card, for a download that has stopped.
        var shown = TransferCard.IsVisible;
        TransferCard.IsVisible = true;
        ShowTransfer(new("moving", Id: "test", Done: 1, Total: 2, Title: "New film"));
        Check(DeletePartialButton.IsVisible, "no button while it runs");
        ShowTransfer(new("moving", Id: "test", Done: 1, Total: 2, Title: "New film", Sender: true));
        Check(!DeletePartialButton.IsVisible, "a button for the sender");
        ShowTransfer(new("moving", Id: "test", Done: 1, Total: 2, Title: "New film"));
        ShowTransfer(new(Id: "test", Title: "New film", Reason: "missing", File: "New film.mkv", Partials: [recent]));
        Check(DeletePartialButton.IsVisible && TransferPanel.IsVisible && TransferInfo.Text!.Contains("New film.mkv"), "the reason is hidden");
        Click(DeletePartialButton);
        await Answer(this, true);
        await Until(() => !DeletePartialButton.IsVisible && TransferInfo.Text!.Contains("MiB"), "stopped download deleted");
        Check(!Directory.Exists(Path.GetDirectoryName(recent)), "its empty folder is still there");
        ShowTransfer(new());
        Check(!DeletePartialButton.IsVisible, "a button for nothing");
        TransferCard.IsVisible = shown;
    }
}
