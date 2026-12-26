using SideRow.Desktop.Localization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;

namespace SideRow.Desktop;

internal sealed record MediaRow(string Label, string Value);
internal sealed record MediaTrackRow(string Name, string Details);
internal sealed record MediaSheet(string Title, string Path, MediaRow[] File, MediaRow[] Video, MediaTrackRow[] Audio, MediaTrackRow[] Subtitles, string Fingerprint)
{
    public bool Same(MediaSheet? other) => other != null && Title == other.Title && Path == other.Path && Fingerprint == other.Fingerprint &&
        File.SequenceEqual(other.File) && Video.SequenceEqual(other.Video) && Audio.SequenceEqual(other.Audio) && Subtitles.SequenceEqual(other.Subtitles);
}

public partial class MediaInfoPanel : UserControl
{
    private readonly DispatcherTimer copied = new() { Interval = TimeSpan.FromSeconds(2) };

    internal MediaSheet? Current { get; private set; }

    public MediaInfoPanel()
    {
        InitializeComponent();
        RevealButton.Click += (_, _) => { if (Current is { Path.Length: > 0 } sheet) PlatformFiles.RevealInFileManager(sheet.Path); };
        copied.Tick += (_, _) => { copied.Stop(); CopyFingerprint.Content = T("mediaInfo.copy"); };
        CopyFingerprint.Click += async (_, _) =>
        {
            if (Current == null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            try { await clipboard.SetTextAsync(Current.Fingerprint); }
            catch (Exception) { return; }
            CopyFingerprint.Content = T("mediaInfo.copied");
            copied.Stop();
            copied.Start();
        };
    }

    /// <summary>Called every second. The rows are only rebuilt when something changed, so text can be selected.</summary>
    internal void Show(MediaSheet? sheet)
    {
        Empty.IsVisible = sheet == null;
        Cards.IsVisible = sheet != null;
        if (sheet == null) { Current = null; return; }
        if (sheet.Same(Current)) return;
        Current = sheet;
        FileTitle.Text = sheet.Title;
        FolderText.Text = Path.GetDirectoryName(sheet.Path) ?? "";
        FolderText.IsVisible = FolderText.Text.Length > 0;
        ToolTip.SetTip(FolderText, FolderText.Text);
        RevealButton.IsVisible = sheet.Path.Length > 0;
        Fill(FileRows, sheet.File);
        Fill(VideoRows, sheet.Video);
        VideoCard.IsVisible = sheet.Video.Length > 0;
        Fill(AudioRows, sheet.Audio);
        AudioCard.IsVisible = sheet.Audio.Length > 0;
        Fill(SubtitleRows, sheet.Subtitles);
        SubtitleCard.IsVisible = sheet.Subtitles.Length > 0;
        FingerprintCard.IsVisible = sheet.Fingerprint.Length > 0;
        FingerprintText.Text = MediaDetails.Fingerprint(sheet.Fingerprint);
    }

    private static void Fill(StackPanel target, MediaRow[] rows)
    {
        target.Children.Clear();
        foreach (var row in rows.Where(row => row.Value.Length > 0))
        {
            var label = new TextBlock { Text = row.Label };
            label.Classes.Add("caption");
            var value = new SelectableTextBlock { Text = Loc.Instance.Mark(row.Value), FontSize = 12, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(value, 1);
            target.Children.Add(new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 10, Children = { label, value } });
        }
    }

    private static void Fill(StackPanel target, MediaTrackRow[] rows)
    {
        target.Children.Clear();
        foreach (var row in rows)
        {
            var details = new TextBlock { Text = Loc.Instance.Mark(row.Details), IsVisible = row.Details.Length > 0 };
            details.Classes.Add("caption");
            target.Children.Add(new StackPanel
            {
                Spacing = 1,
                Children = { new TextBlock { Text = row.Name, FontSize = 12, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap }, details }
            });
        }
    }
}
