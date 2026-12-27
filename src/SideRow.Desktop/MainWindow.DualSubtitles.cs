using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer dualSubTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private SubtitleTrack? secondarySubTrack;
    private string secondarySubPath = "";
    private long secondarySubOffsetMs;
    private string lastRenderedDualCue = "";
    private bool syncingDualSubUi;

    private void SetupDualSubtitles()
    {
        dualSubTimer.Tick += (_, _) => UpdateDualSubtitleCue();

        LoadSecondarySubMenu.Click += async (_, _) => await PickSecondarySubtitleAsync();
        ClearSecondarySubMenu.Click += (_, _) => ClearSecondarySubtitle();
        DualPosTopMenu.Click += (_, _) => SetDualSubtitlePosition("Top");
        DualPosAboveMenu.Click += (_, _) => SetDualSubtitlePosition("AbovePrimary");
        DualOffsetMinusMenu.Click += (_, _) => AdjustSecondarySubtitleOffset(-100);
        DualOffsetPlusMenu.Click += (_, _) => AdjustSecondarySubtitleOffset(100);
        DualOffsetResetMenu.Click += (_, _) => AdjustSecondarySubtitleOffset(0);

        LoadSecondarySubButton.Click += async (_, _) => await PickSecondarySubtitleAsync();
        ClearSecondarySubButton.Click += (_, _) => ClearSecondarySubtitle();
        SecondarySubMinus.Click += (_, _) => AdjustSecondarySubtitleOffset(-100);
        SecondarySubPlus.Click += (_, _) => AdjustSecondarySubtitleOffset(100);
        SecondarySubReset.Click += (_, _) => AdjustSecondarySubtitleOffset(0);

        DualSubPosCombo.SelectionChanged += (_, _) =>
        {
            if (syncingDualSubUi || DualSubPosCombo.SelectedIndex < 0) return;
            SetDualSubtitlePosition(DualSubPosCombo.SelectedIndex == 1 ? "AbovePrimary" : "Top");
        };
        DualSubScaleSlider.ValueChanged += (_, _) =>
        {
            if (syncingDualSubUi) return;
            var scaleVal = Math.Clamp((int)Math.Round(DualSubScaleSlider.Value), 60, 200);
            ScheduleSaveSettings(prefs with { DualSubFontScale = scaleVal });
            ApplyDualSubtitleStyle();
        };
        DualSubOpacitySlider.ValueChanged += (_, _) =>
        {
            if (syncingDualSubUi) return;
            var opacityVal = Math.Clamp((int)Math.Round(DualSubOpacitySlider.Value), 0, 255);
            ScheduleSaveSettings(prefs with { DualSubOpacity = opacityVal });
            ApplyDualSubtitleStyle();
        };

        SearchSubtitlesMenu.Click += async (_, _) => await OpenSubtitleSearchAsync();
        TranslateSubMenu.Click += async (_, _) => await OpenSubtitleTranslateAsync(initialPath: null);

        ApplyDualSubtitleStyle();
        SyncDualSubtitleControlsUi();
    }

    private void StopDualSubtitleTimer()
    {
        dualSubTimer.Stop();
        lastRenderedDualCue = "";
        DualSubtitleHost.IsVisible = false;
    }

    private async Task PickSecondarySubtitleAsync()
    {
        var items = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = Loc.Instance["dualSub.pickTitle"],
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(T("mediaInfo.subtitles"))
            {
                Patterns = SubtitleExtensions.Select(ext => "*" + ext).ToArray()
            }]
        });
        var path = items.FirstOrDefault()?.TryGetLocalPath();
        if (!closed && !string.IsNullOrEmpty(path))
            LoadSecondarySubtitle(path);
    }

    internal void LoadSecondarySubtitle(string filePath, bool quiet = false)
    {
        try
        {
            var lang = Sidecar.Describe(filePath).Language;
            var track = SubtitleParser.ParseFile(TimedSubtitle(filePath), prefs.Encoding, lang);
            if (track.Count == 0)
            {
                Notice(Loc.Instance["dualSub.noCues"]);
                return;
            }
            secondarySubTrack = track;
            secondarySubPath = filePath;
            lastRenderedDualCue = "\0";
            ApplyDualSubtitleStyle();
            SyncDualSubtitleControlsUi();
            if (loaded && !closed)
                dualSubTimer.Start();
            UpdateDualSubtitleCue(force: true);
            if (!quiet) Notice(Loc.Instance.Format("dualSub.loadedNotice", ("name", Path.GetFileName(filePath))));
        }
        catch (Exception)
        {
            Notice(Loc.Instance["dualSub.loadFailed"]);
        }
    }

    internal void ClearSecondarySubtitle()
    {
        secondarySubTrack = null;
        secondarySubPath = "";
        secondarySubOffsetMs = 0;
        lastRenderedDualCue = "";
        dualSubTimer.Stop();
        DualSubtitleHost.IsVisible = false;
        DualSubtitleText.Text = "";
        SyncDualSubtitleControlsUi();
        Notice(Loc.Instance["dualSub.clearedNotice"]);
    }

    private void AdjustSecondarySubtitleOffset(long deltaMs)
    {
        secondarySubOffsetMs = deltaMs == 0
            ? 0
            : Math.Clamp(secondarySubOffsetMs + deltaMs, -600000, 600000);
        SyncDualSubtitleControlsUi();
        UpdateDualSubtitleCue(force: true);
        Notice(Loc.Instance.Format("dualSub.offsetNotice", ("offset", $"{secondarySubOffsetMs:+0;-0;0} ms")));
    }

    private void SetDualSubtitlePosition(string position)
    {
        var normalized = string.Equals(position, "AbovePrimary", StringComparison.OrdinalIgnoreCase)
            ? "AbovePrimary"
            : "Top";
        SaveSettings(prefs with { DualSubPosition = normalized });
        ApplyDualSubtitleStyle();
        SyncDualSubtitleControlsUi();
    }

    private void ApplyDualSubtitleStyle()
    {
        var isAbove = string.Equals(prefs.DualSubPosition, "AbovePrimary", StringComparison.OrdinalIgnoreCase);
        var scalePct = Math.Clamp(prefs.DualSubFontScale <= 0 ? 100 : prefs.DualSubFontScale, 60, 200);
        var opacityByte = (byte)Math.Clamp(prefs.DualSubOpacity, 0, 255);
        var fontSize = Math.Round(20d * scalePct / 100d, 1);

        DualSubtitleText.FontSize = fontSize;
        DualSubtitleText.LineHeight = Math.Round(fontSize * 1.3, 1);
        DualSubtitleHost.Background = new SolidColorBrush(Color.FromArgb(opacityByte, 0x10, 0x12, 0x16));
        DualSubtitleHost.VerticalAlignment = isAbove ? Avalonia.Layout.VerticalAlignment.Bottom : Avalonia.Layout.VerticalAlignment.Top;
        UpdateDualSubtitleMargin();
    }

    private void UpdateDualSubtitleMargin()
    {
        var isAbove = string.Equals(prefs.DualSubPosition, "AbovePrimary", StringComparison.OrdinalIgnoreCase);
        if (isAbove)
        {
            var bottom = FloatingBar.IsVisible
                ? Math.Max(148, FloatingBar.Bounds.Height + 108)
                : 96;
            DualSubtitleHost.Margin = new Thickness(28, 0, 28, bottom);
        }
        else
        {
            var top = OsdBox.IsVisible ? 68 : 34;
            DualSubtitleHost.Margin = new Thickness(28, top, 28, 0);
        }
    }

    private void SyncDualSubtitleControlsUi()
    {
        syncingDualSubUi = true;
        var L = Loc.Instance;
        var hasTrack = secondarySubTrack != null;
        var isAbove = string.Equals(prefs.DualSubPosition, "AbovePrimary", StringComparison.OrdinalIgnoreCase);

        ClearSecondarySubMenu.IsEnabled = hasTrack;
        ClearSecondarySubButton.IsEnabled = hasTrack;
        DualOffsetMinusMenu.IsEnabled = hasTrack;
        DualOffsetPlusMenu.IsEnabled = hasTrack;
        DualOffsetResetMenu.IsEnabled = hasTrack;
        SecondarySubMinus.IsEnabled = hasTrack;
        SecondarySubPlus.IsEnabled = hasTrack;
        SecondarySubReset.IsEnabled = hasTrack;

        DualPosTopMenu.IsChecked = !isAbove;
        DualPosAboveMenu.IsChecked = isAbove;

        DualSubPosCombo.ItemsSource = new[]
        {
            L["dualSub.positionTop"],
            L["dualSub.positionAbovePrimary"]
        };
        DualSubPosCombo.SelectedIndex = isAbove ? 1 : 0;

        SecondarySubName.Text = hasTrack ? Path.GetFileName(secondarySubPath) : L["dualSub.noneLoaded"];
        SecondarySubOffset.Text = $"{secondarySubOffsetMs:+0;-0;0} ms";
        DualSubScaleSlider.Value = Math.Clamp(prefs.DualSubFontScale <= 0 ? 100 : prefs.DualSubFontScale, 60, 200);
        DualSubOpacitySlider.Value = Math.Clamp(prefs.DualSubOpacity, 0, 255);
        syncingDualSubUi = false;
    }

    private void UpdateDualSubtitleCue(bool force = false)
    {
        if (closed || !loaded || secondarySubTrack == null)
        {
            if (DualSubtitleHost.IsVisible)
            {
                DualSubtitleHost.IsVisible = false;
                lastRenderedDualCue = "";
            }
            return;
        }

        UpdateDualSubtitleMargin();
        var text = secondarySubTrack.GetActiveText(Math.Max(0, player.Time), secondarySubOffsetMs);
        if (!force && string.Equals(text, lastRenderedDualCue, StringComparison.Ordinal))
            return;

        lastRenderedDualCue = text;
        if (text.Length == 0)
        {
            DualSubtitleHost.IsVisible = false;
            DualSubtitleText.Text = "";
            return;
        }

        DualSubtitleText.FlowDirection = SubtitleParser.IsRtlText(text)
            ? FlowDirection.RightToLeft
            : FlowDirection.LeftToRight;
        DualSubtitleText.Text = text;
        DualSubtitleHost.IsVisible = true;
    }

    private void OnDualSubtitleLoadedChanged(bool isLoaded)
    {
        if (isLoaded && secondarySubTrack != null && !closed)
        {
            if (!dualSubTimer.IsEnabled) dualSubTimer.Start();
            UpdateDualSubtitleCue(force: true);
        }
        else
        {
            dualSubTimer.Stop();
            lastRenderedDualCue = "";
            DualSubtitleHost.IsVisible = false;
        }
    }

    private string SubtitlesDownloadRoot => Path.Combine(testStorage ?? ToolPlatform.DataRoot, "subtitles");

    private void ApplyDownloadedOrTranslatedSubtitle(string filePath, string mode)
    {
        if (closed || string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;
        switch (mode)
        {
            case "primary":
                if (!loaded)
                {
                    Notice(Loc.Instance["openSub.loadVideoFirst"]);
                    return;
                }
                if (!sidecars.Contains(filePath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    if (player.AddSlave(LibVLCSharp.Shared.MediaSlaveType.Subtitle, new Uri(PlaybackPath(filePath)).AbsoluteUri, true))
                    {
                        chooseSubs = false;
                        sidecars.Add(filePath);
                        Notice(Loc.Instance.Format("openSub.loadedPrimary", ("name", Path.GetFileName(filePath))));
                    }
                    else
                    {
                        Notice(Loc.Instance["dualSub.loadFailed"]);
                    }
                }
                break;

            case "secondary":
                LoadSecondarySubtitle(filePath);
                break;

            case "share":
                if (CanShareSubtitle)
                    SendSubtitleFile(filePath, excludePeerId: null);
                else
                    Notice(Loc.Instance["errors.shareSubtitleBusy"]);
                break;
        }
    }

    private async Task OpenSubtitleSearchAsync()
    {
        var query = "";
        int? season = null, episode = null;
        string? movieHash = null;
        if (!string.IsNullOrEmpty(movie) && File.Exists(movie))
        {
            var ep = Episode.Parse(movie);
            query = !string.IsNullOrWhiteSpace(ep.Series) ? ep.Series : ep.Title;
            if (string.IsNullOrWhiteSpace(query))
                query = Path.GetFileNameWithoutExtension(movie);
            season = ep.Season;
            episode = ep.Number;
            try { movieHash = await Task.Run(() => OpenSubtitlesClient.ComputeMovieHash(movie)); }
            catch { movieHash = null; }
        }

        if (closed) return;
        var dialog = new SubtitleSearchDialog(
            prefs,
            movieHash,
            query,
            season,
            episode,
            SubtitlesDownloadRoot,
            canShareToRoom: () => CanShareSubtitle,
            onApply: ApplyDownloadedSubtitle,
            onOpenPreferences: () => _ = Settings("subtitles"),
            onTranslate: path => _ = OpenSubtitleTranslateAsync(path));
        await dialog.ShowDialog(this);
        RestoreFocus();
    }

    private async Task OpenSubtitleTranslateAsync(string? initialPath)
    {
        var sourcePath = initialPath;
        if (string.IsNullOrEmpty(sourcePath))
        {
            sourcePath = sidecars.LastOrDefault(p => File.Exists(p) &&
                Path.GetExtension(p).ToLowerInvariant() is ".srt" or ".vtt" or ".ass" or ".ssa");
        }
        if (string.IsNullOrEmpty(sourcePath))
        {
            var items = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = Loc.Instance["translate.pickSourceTitle"],
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(T("mediaInfo.subtitles")) { Patterns = ["*.srt", "*.vtt", "*.ass", "*.ssa"] }]
            });
            sourcePath = items.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrEmpty(sourcePath) || closed) return;
        }

        var dialog = new SubtitleTranslateDialog(
            // The translation gets the corrected times, since it starts out as a file of its own.
            TimedSubtitle(sourcePath),
            prefs,
            SubtitlesDownloadRoot,
            canShareToRoom: () => CanShareSubtitle,
            onApply: ApplyDownloadedOrTranslatedSubtitle,
            onOpenPreferences: () => _ = Settings("subtitles"));
        await dialog.ShowDialog(this);
        RestoreFocus();
    }
}
