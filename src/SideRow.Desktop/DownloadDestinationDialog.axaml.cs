using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SideRow.Desktop;

internal sealed record DownloadDestinationResult(string ChosenPath, bool SetAsDefault);

public partial class DownloadDestinationDialog : Window
{
    private readonly string _fileName;
    private readonly bool _isSeason;

    public DownloadDestinationDialog() : this("", "", false, "", false) { }

    internal DownloadDestinationDialog(string title, string sizeText, bool isSeason, string initialFolder, bool defaultChecked)
    {
        InitializeComponent();
        FlowDirection = Localization.Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);
        _fileName = title;
        _isSeason = isSeason;
        ItemSummary.Text = string.IsNullOrEmpty(sizeText) ? title : $"{title}  ·  {sizeText}";
        PathBox.Text = initialFolder;
        DefaultFolderCheck.IsChecked = defaultChecked;
        UpdatePreview();

        PathBox.TextChanged += (_, _) =>
        {
            ErrorText.Text = "";
            UpdatePreview();
        };
        BrowseButton.Click += async (_, _) =>
        {
            try
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new()
                {
                    Title = "Choose download directory",
                    AllowMultiple = false
                });
                if (folders.FirstOrDefault()?.TryGetLocalPath() is string dir)
                {
                    PathBox.Text = dir;
                    ErrorText.Text = "";
                }
            }
            catch (Exception) { ErrorText.Text = "Unable to open folder picker."; }
        };
        CancelButton.Click += (_, _) => Close(null);
        ConfirmButton.Click += (_, _) =>
        {
            var raw = PathBox.Text?.Trim() ?? "";
            if (raw.Length == 0 || !Path.IsPathFullyQualified(raw) || raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                ErrorText.Text = "Choose an absolute folder path.";
                PathBox.Focus();
                return;
            }
            Close(new DownloadDestinationResult(raw, DefaultFolderCheck.IsChecked == true));
        };
    }

    private void UpdatePreview()
    {
        var raw = PathBox.Text?.Trim() ?? "";
        if (raw.Length == 0 || !Path.IsPathFullyQualified(raw))
        {
            PreviewLabel.IsVisible = false;
            PreviewText.Text = "Downloads are organized inside a SideRow folder (Movies/ and Series/).";
            ToolTip.SetTip(PreviewBox, null);
            return;
        }
        var target = DownloadOrganizer.PreviewTargetDirectory(raw, _fileName, _isSeason);
        if (target.Length > 0)
        {
            PreviewLabel.IsVisible = true;
            var formatted = DownloadOrganizer.FormatPathPreview(target, 68);
            PreviewText.Text = DownloadOrganizer.InsertPathWrapHints(formatted);
            ToolTip.SetTip(PreviewBox, target);
        }
        else
        {
            PreviewLabel.IsVisible = false;
            PreviewText.Text = "Downloads are organized inside a SideRow folder (Movies/ and Series/).";
            ToolTip.SetTip(PreviewBox, null);
        }
    }
}
