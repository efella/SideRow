using System.Globalization;
using Avalonia.Controls;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record TimingChoice(string Label, string? Path = null, int? Index = null, bool Sound = false)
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
    private TimingRun? timingRun;
    private EmbeddedSubtitle[] embeddedSubtitles = [];
    private CancellationTokenSource? listingEmbedded;
    private string timingListFor = "", embeddedFor = "";
    private bool fillingTimingLists;

    private void SetupSubtitleTiming()
    {
        AutoTimeButton.Click += async (_, _) => await FixTimingAsync();
        AutoTimeUndo.Click += (_, _) => UndoTiming();
        AutoTimeCancel.Click += (_, _) => timingRun?.Stop();
        AutoTimeFfmpeg.Click += async (_, _) =>
        {
            try { if (await ToolsOrSetup(T("timing.title")) != null && !closed) await FixTimingAsync(); }
            catch (Exception ex) { if (!closed) Notice(ErrorText.Describe(ex)); }
        };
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
            timingRun?.Stop();
            ShowTimingStatus("");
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
        // The movie changes in several places, and this runs five times a second.
        if (timingRun is { } run && run.Movie != movie) run.Stop();
        if (!Inspector.IsVisible || Pages.SelectedIndex != 1) return;
        var files = TimingFiles;
        if (movie != embeddedFor)
        {
            embeddedFor = movie;
            embeddedSubtitles = [];
            listingEmbedded?.Cancel();
            listingEmbedded = null;
            if (movie != "") _ = ListEmbeddedSubtitles(movie, (listingEmbedded = new()).Token);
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
            .. TimingFiles.Where(p => !PathNames.Equals(p, subtitle)).Select(p => new TimingChoice(Path.GetFileName(p), p)),
            .. movie != "" ? [new TimingChoice(T("timing.sound"), Sound: true)] : Array.Empty<TimingChoice>()
        ];
        AutoTimeReference.ItemsSource = choices;
        AutoTimeReference.SelectedItem = choices.FirstOrDefault(c => c.Path == before?.Path && c.Index == before?.Index && c.Sound == before?.Sound) ?? choices[0];
        ShowTimingButtons();
    }

    private static string EmbeddedName(string language, string name, int index, bool english)
    {
        var known = MediaDetails.Language(language, english);
        return known.Length == 0 ? name.Length > 0 ? name : T("player.trackNumber", ("number", index + 1))
            : name.Length > 0 && !name.Equals(known, StringComparison.OrdinalIgnoreCase) ? $"{known} · {name}" : known;
    }

    private async Task ListEmbeddedSubtitles(string video, CancellationToken cancel)
    {
        try
        {
            var found = await Aligner.Embedded(video, await toolDiscovery, cancel);
            if (closed || movie != video) return;
            embeddedSubtitles = found;
            RefreshTimingCard();
        }
        // The list only offers a choice. Best match still works, or says why not.
        catch (Exception e) { if (!cancel.IsCancellationRequested) AppLog.Write("Subtitle timing", $"The subtitles in the video could not be listed: {e.Message}"); }
    }

    private void ShowTimingButtons()
    {
        var subtitle = (AutoTimeSubtitle.SelectedItem as TimingChoice)?.Path;
        AutoTimeButton.IsVisible = timingRun == null;
        AutoTimeButton.IsEnabled = subtitle != null;
        AutoTimeCancel.IsVisible = timingRun != null;
        AutoTimeUndo.IsVisible = timingRun == null && subtitle != null && Timings.Get(subtitle) != null;
    }

    private async Task FixTimingAsync()
    {
        if (AutoTimeSubtitle.SelectedItem is not TimingChoice { Path: { } subtitle } || timingRun != null) return;
        ShowTimingStatus(T("timing.comparing"));
        var video = movie;
        var (message, needsFfmpeg) = await CompareTiming(subtitle, AutoTimeReference.SelectedItem as TimingChoice, ShowTimingStatus, result =>
        {
            var delay = sidecars.Contains(subtitle, PathNames) ? player.SpuDelay / 1000 : -secondarySubOffsetMs;
            if (!result.SameAs(Timings.Get(subtitle), delay)) ApplyTiming(subtitle, result.Correction);
            else result = result with { FirstShiftMs = 0, LastShiftMs = 0, FromFps = null };
            return DescribeTiming(result);
        });
        if (closed) return;
        // What is said about the last movie means nothing for the next one.
        ShowTimingStatus(movie == video && (AutoTimeSubtitle.SelectedItem as TimingChoice)?.Path == subtitle ? message : "");
        AutoTimeFfmpeg.IsVisible = needsFfmpeg && AutoTimeStatus.IsVisible;
    }

    private void ShowTimingStatus(string text)
    {
        AutoTimeStatus.Text = text;
        AutoTimeStatus.IsVisible = text.Length > 0;
        AutoTimeFfmpeg.IsVisible = false;
    }

    /// <summary>
    /// Compares the times and gives a match to <paramref name="apply"/>, unless the run was cancelled or the movie has changed.
    /// Returns what to tell the person. The cause of a problem goes to the log.
    /// </summary>
    /// <param name="adding">The subtitle is not one of the movie's subtitles yet.</param>
    private async Task<(string Message, bool NeedsFfmpeg)> CompareTiming(string subtitle, TimingChoice? reference, Action<string> status, Func<AlignmentResult, string> apply,
        bool adding = false)
    {
        using var run = timingRun = new TimingRun(subtitle, movie);
        ShowTimingButtons();
        ToolPair? tools = null;
        try
        {
            tools = await toolDiscovery.WaitAsync(run.Token);
            var only = reference?.Path != null || reference?.Index != null;
            var video = reference is { Path: null, Sound: false } or null && movie != "" ? movie : null;
            // Another subtitle may have been corrected before, and then its corrected times count.
            var files = reference?.Path is { } file ? [file] : only || reference?.Sound == true ? [] : TimingFiles.Where(p => !PathNames.Equals(p, subtitle));
            var result = await Aligner.Align(subtitle, video, files.Select(TimedSubtitle).ToArray(), reference?.Index, only ? null : PlayingSound(), tools, run.Token,
                percent => { if (!run.Stopped) status(T("timing.listening", ("percent", (int)percent))); });
            if (!run.CanUse(movie, adding ? [subtitle] : TimingFiles))
            {
                if (!run.Token.IsCancellationRequested) AppLog.Write("Subtitle timing", "Not used: the movie or the subtitle changed meanwhile.");
                run.Token.ThrowIfCancellationRequested();
                run.Stop();
                throw new OperationCanceledException();
            }
            if (result.Status == AlignmentStatus.Aligned)
            {
                try { return (apply(result), false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    AppLog.Write("Subtitle timing", $"Not saved: {e.Message}");
                    return (T("timing.notSaved"), false);
                }
            }
            AppLog.Write("Subtitle timing", $"Not changed: {result.Status}");
            return (T(TimingRun.Message(result.Status)), false);
        }
        catch (Exception problem)
        {
            var key = run.Message(problem, tools != null);
            if (!run.Stopped) AppLog.Write("Subtitle timing", $"{key}: {problem.Message}");
            return (T(key), key == "timing.needsFfmpeg");
        }
        finally
        {
            timingRun = null;
            if (!closed) ShowTimingButtons();
        }
    }

    private AlignmentSound? PlayingSound() => movie == "" ? null
        : AlignmentSound.Playing(movie, audioSidecars, player.AudioTrackDescription?.Where(t => t.Id >= 0).Select(t => t.Id).ToArray() ?? [], player.AudioTrack);

    private string DescribeTiming(AlignmentResult result)
    {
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
            reference.Sound is { } sound ? T("timing.heard", ("fits", sound.Fits), ("parts", sound.Parts))
                : T("timing.matched", ("percent", (int)Math.Floor(result.Matched * 100)), ("reference", name))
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowTimingStatus(T("timing.notSaved")); }
        FillTimingReferences();
    }

    /// <summary>For a subtitle that was just downloaded. With the setting on, its timing is fixed before it is shown or sent.</summary>
    private async void ApplyDownloadedSubtitle(string path, string mode)
    {
        var (video, message) = (movie, "");
        if (prefs.AutoTimeDownloads && Aligner.Supports(path) && Timings.Get(path) == null)
        {
            Notice(T("timing.comparing"));
            // One comparison at a time. Another one ends within three minutes.
            while (timingRun != null && !closed && movie == video) await Task.Delay(200);
            if (closed || movie != video) return;
            (message, _) = await CompareTiming(path, null, Notice, result =>
            {
                // Nobody looks at the result before it is used, so it has to be clear.
                if (!result.Confident) return T("timing.noMatch");
                if (result.SameAs(null, 0)) return "";
                Timings.Set(path, result.Correction);
                return DescribeTiming(result);
            }, adding: true);
            if (closed || movie != video) return;
        }
        ApplyDownloadedOrTranslatedSubtitle(path, mode);
        if (message != "") Notice(message);
        timingListFor = "";
    }
}
