using System.Globalization;
using Avalonia.Controls;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record TimingChoice(string Label, string? Path = null, int? Index = null)
    {
        public override string ToString() => Label;
    }

    private SubtitleTimingStore? timingStore;
    // Built on first use, after a test has chosen its own folder.
    private SubtitleTimingStore Timings => timingStore ??= new(
        Path.Combine(OwnFolder(ToolPlatform.DataRoot), "subtitle-timing.json"),
        Path.Combine(OwnFolder(ToolPlatform.CacheRoot), "timed-subtitles"));
    private readonly Dictionary<string, (long PrimaryUs, long SecondaryMs)> delaysBeforeTiming = new(PathNames);
    private static StringComparer PathNames => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private CancellationTokenSource? comparingTiming;
    private EmbeddedSubtitle[] embeddedSubtitles = [];
    private string timingListFor = "", embeddedFor = "";
    private bool fillingTimingLists;

    private void SetupSubtitleTiming()
    {
        AutoTimeButton.Click += async (_, _) => await FixTimingAsync();
        AutoTimeUndo.Click += (_, _) => UndoTiming();
        AutoTimeMenu.Click += async (_, _) =>
        {
            ShowInspector(1);
            RefreshTimingCard();
            AutoTimeCard.BringIntoView();
            if (AutoTimeButton.IsEnabled) await FixTimingAsync();
        };
        AutoTimeSubtitle.SelectionChanged += (_, _) =>
        {
            if (fillingTimingLists) return;
            AutoTimeStatus.IsVisible = false;
            FillTimingReferences();
        };
    }

    /// <summary>The corrected copy of a subtitle, or the file itself.</summary>
    private string TimedSubtitle(string path)
    {
        Timings.CodePage = prefs.Encoding;
        return Timings.Corrected(path);
    }

    private string[] TimingFiles => sidecars.Append(secondarySubPath).Where(p => p.Length > 0 && Aligner.Supports(p)).Distinct(PathNames).ToArray();

    /// <summary>Called on every refresh of the side panel, so it only does something when the subtitles changed.</summary>
    private void RefreshTimingCard()
    {
        if (!Inspector.IsVisible || Pages.SelectedIndex != 1) return;
        var files = TimingFiles;
        if (movie != embeddedFor)
        {
            embeddedFor = movie;
            embeddedSubtitles = [];
            if (movie != "") _ = ListEmbeddedSubtitles(movie);
        }
        var state = string.Join('|', [Loc.Instance.CurrentLanguage, movie, embeddedSubtitles.Length.ToString(), .. files]);
        if (state == timingListFor) return;
        timingListFor = state;
        fillingTimingLists = true;
        var before = (AutoTimeSubtitle.SelectedItem as TimingChoice)?.Path;
        var known = AutoTimeSubtitle.ItemsSource?.OfType<TimingChoice>().Select(c => c.Path).ToArray() ?? [];
        var choices = files.Select(p => new TimingChoice(Path.GetFileName(p), p)).ToArray();
        AutoTimeSubtitle.ItemsSource = choices;
        // A file that was just added is most often the one that needs help.
        AutoTimeSubtitle.SelectedItem = choices.LastOrDefault(c => !known.Contains(c.Path, PathNames)) ?? choices.FirstOrDefault(c => c.Path == before) ?? choices.LastOrDefault();
        AutoTimeLists.IsVisible = choices.Length > 0;
        AutoTimeEmpty.IsVisible = choices.Length == 0;
        fillingTimingLists = false;
        FillTimingReferences();
    }

    private void FillTimingReferences()
    {
        var subtitle = (AutoTimeSubtitle.SelectedItem as TimingChoice)?.Path;
        var before = AutoTimeReference.SelectedItem as TimingChoice;
        var english = Loc.Instance.CurrentLanguage == "en";
        TimingChoice[] choices =
        [
            new(T("timing.bestMatch")),
            .. embeddedSubtitles.Select(track => new TimingChoice(T("timing.insideVideo", ("track", EmbeddedName(track.Language, track.Name, track.Index, english))), Index: track.Index)),
            .. TimingFiles.Where(p => !PathNames.Equals(p, subtitle)).Select(p => new TimingChoice(Path.GetFileName(p), p))
        ];
        AutoTimeReference.ItemsSource = choices;
        AutoTimeReference.SelectedItem = choices.FirstOrDefault(c => c.Path == before?.Path && c.Index == before?.Index) ?? choices[0];
        AutoTimeButton.IsEnabled = subtitle != null && comparingTiming == null;
        AutoTimeUndo.IsVisible = subtitle != null && Timings.Get(subtitle) != null;
    }

    private static string EmbeddedName(string language, string name, int index, bool english)
    {
        var known = MediaDetails.Language(language, english);
        return known.Length == 0 ? name.Length > 0 ? name : T("player.trackNumber", ("number", index + 1))
            : name.Length > 0 && !name.Equals(known, StringComparison.OrdinalIgnoreCase) ? $"{known} · {name}" : known;
    }

    private async Task ListEmbeddedSubtitles(string video)
    {
        try
        {
            var found = await Aligner.Embedded(video, await toolDiscovery, CancellationToken.None);
            if (closed || movie != video) return;
            embeddedSubtitles = found;
            RefreshTimingCard();
        }
        // The list only offers a choice. Best match still works, or says why not.
        catch (Exception) { }
    }

    private async Task FixTimingAsync()
    {
        if (AutoTimeSubtitle.SelectedItem is not TimingChoice { Path: { } subtitle } || comparingTiming != null) return;
        var reference = AutoTimeReference.SelectedItem as TimingChoice;
        var text = T("timing.failed");
        ShowTimingStatus(T("timing.comparing"));
        AutoTimeButton.IsEnabled = false;
        var video = movie;
        try
        {
            var (result, tools) = await CompareTiming(subtitle, reference);
            if (closed || movie != video || !TimingFiles.Contains(subtitle, PathNames)) return;
            var delay = sidecars.Contains(subtitle, PathNames) ? player.SpuDelay / 1000 : -secondarySubOffsetMs;
            if (result.Status == AlignmentStatus.Aligned && !result.SameAs(Timings.Get(subtitle), delay))
                ApplyTiming(subtitle, result.Correction);
            else if (result.Status == AlignmentStatus.Aligned)
                result = result with { FirstShiftMs = 0, LastShiftMs = 0, FromFps = null };
            text = DescribeTiming(result, tools);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { }
        finally
        {
            comparingTiming = null;
            if (!closed) FillTimingReferences();
        }
        ShowTimingStatus(text);
    }

    private void ShowTimingStatus(string text)
    {
        AutoTimeStatus.Text = text;
        AutoTimeStatus.IsVisible = text.Length > 0;
    }

    private async Task<(AlignmentResult Result, ToolPair? Tools)> CompareTiming(string subtitle, TimingChoice? reference)
    {
        using var cancel = comparingTiming = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var tools = await toolDiscovery;
            var video = reference?.Path == null && movie != "" && File.Exists(movie) ? movie : null;
            // Another subtitle may have been corrected before, and then its corrected times count.
            var files = reference?.Path is { } only ? [only] : reference?.Index != null ? [] : TimingFiles.Where(p => !PathNames.Equals(p, subtitle));
            var references = files.Select(TimedSubtitle).ToArray();
            return (await Aligner.Align(subtitle, video, references, reference?.Index, tools, cancel.Token), tools);
        }
        finally { comparingTiming = null; }
    }

    private string DescribeTiming(AlignmentResult result, ToolPair? tools)
    {
        switch (result.Status)
        {
            case AlignmentStatus.NoMatch: return T("timing.noMatch");
            case AlignmentStatus.TooShort: return T("timing.tooShort");
            case AlignmentStatus.NoReference:
                return T(tools == null && movie != "" && !Aligner.ReadsWithoutFfmpeg(movie) ? "timing.needsFfmpeg" : "timing.noReference");
        }
        static string Seconds(long ms, string format = "0.0") => (ms / 1000d).ToString(format, CultureInfo.CurrentCulture);
        var reference = result.Reference!;
        var name = reference.Path != null ? Path.GetFileName(reference.Path)
            : EmbeddedName(reference.Language, reference.Name, reference.Index ?? 0, Loc.Instance.CurrentLanguage == "en");
        var lines = new List<string>
        {
            result.FromFps != null
                ? T("timing.rate", ("from", result.FromFps), ("to", result.ToFps), ("first", Seconds(result.FirstShiftMs, "+0.0;−0.0;0.0")), ("last", Seconds(result.LastShiftMs, "+0.0;−0.0;0.0")))
                : result.FirstShiftMs == 0 ? T("timing.alreadyRight")
                : T(result.FirstShiftMs < 0 ? "timing.earlier" : "timing.later", ("seconds", Seconds(Math.Abs(result.FirstShiftMs), "0.0#"))),
            T("timing.matched", ("percent", (int)Math.Floor(result.Matched * 100)), ("reference", name))
        };
        if (result.Uneven) lines.Add(T("timing.uneven"));
        else if (!result.Confident) lines.Add(T("timing.uncertain"));
        return Loc.Instance.Mark(string.Join(" ", lines));
    }

    /// <summary>Saves a correction, or removes it when it is null, and shows the subtitle with its new times.</summary>
    private void ApplyTiming(string subtitle, TimingCorrection? correction)
    {
        var primary = sidecars.Contains(subtitle, PathNames);
        var secondary = PathNames.Equals(secondarySubPath, subtitle);
        // A delay set by hand was for the old times.
        (long PrimaryUs, long SecondaryMs) before = default;
        if (correction == null) delaysBeforeTiming.Remove(subtitle, out before);
        else delaysBeforeTiming.TryAdd(subtitle, (primary ? player.SpuDelay : 0, secondary ? secondarySubOffsetMs : 0));
        Timings.Set(subtitle, correction);
        if (primary && loaded)
        {
            player.SetSpuDelay(before.PrimaryUs);
            _ = ReloadStyle();
        }
        if (secondary)
        {
            LoadSecondarySubtitle(subtitle, quiet: true);
            secondarySubOffsetMs = before.SecondaryMs;
            SyncDualSubtitleControlsUi();
        }
    }

    private void UndoTiming()
    {
        if (AutoTimeSubtitle.SelectedItem is not TimingChoice { Path: { } subtitle }) return;
        try
        {
            ApplyTiming(subtitle, null);
            ShowTimingStatus(T("timing.undone"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowTimingStatus(T("timing.failed")); }
        FillTimingReferences();
    }

    /// <summary>For a subtitle that was just downloaded. With the setting on, its timing is fixed before it is shown or sent.</summary>
    private async void ApplyDownloadedSubtitle(string path, string mode)
    {
        AlignmentResult? result = null;
        var tools = await toolDiscovery;
        var video = movie;
        try
        {
            if (prefs.AutoTimeDownloads && comparingTiming == null && Aligner.Supports(path) && Timings.Get(path) == null)
            {
                Notice(T("timing.comparing"));
                (result, tools) = await CompareTiming(path, null);
                if (closed || movie != video) return;
                if (result is { Status: AlignmentStatus.Aligned, Confident: true } && !result.SameAs(null, 0)) Timings.Set(path, result.Correction);
                else result = null;
            }
        }
        catch (Exception) { result = null; }
        if (closed) return;
        ApplyDownloadedOrTranslatedSubtitle(path, mode);
        if (result != null) Notice(DescribeTiming(result, tools));
        timingListFor = "";
    }
}
