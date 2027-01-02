using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LibVLCSharp.Shared;

namespace SideRow.Desktop;

public partial class MainWindow
{
    /// <summary>Automatic timing in the real window, with the real helper, FFmpeg and a made-up film whose speech is a buzzing voice.</summary>
    private async Task CheckTiming()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("Subtitle timing: " + what); }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static int[] Helpers() => Process.GetProcesses().Where(p => p.ProcessName is "subbs-core" or "ffmpeg" or "ffprobe").Select(p => p.Id).ToArray();

        var folder = Directory.CreateDirectory(Path.GetFullPath($"artifacts/timing-{Guid.NewGuid():N}")).FullName;
        var tools = await DependencyManager.Discover(null) ?? throw new Exception("Subtitle timing: this test needs FFmpeg");
        var film = Path.Combine(folder, "Spoken film.mp4");
        var late = Path.Combine(folder, "Late.srt");
        await MakeSpokenFilm(tools.Ffmpeg, film, late);
        var wrong = Path.Combine(folder, "Wrong.srt");
        File.WriteAllText(wrong, Srt(SpokenLines(99), 0));
        var others = Helpers();

        var before = (Inspector.IsVisible, Pages.SelectedIndex, prefs);
        ShowInspector(1);
        LoadVideo(film, [late]);
        await Until(() => player.State == VLCState.Paused && Duration > 1000 && AutoTimeReference.ItemCount > 1, "spoken film");
        TimingChoice Sound() => AutoTimeReference.Items.OfType<TimingChoice>().Single(c => c.Sound);
        async Task<string> Finished()
        {
            await Until(() => timingRun == null, "comparison finished");
            Check(AutoTimeButton.IsVisible && !AutoTimeCancel.IsVisible && AutoTimeStatus.IsVisible, "the card still looks busy");
            return AutoTimeStatus.Text!;
        }

        // Without FFmpeg there is a button to add it.
        toolDiscovery = Task.FromResult<ToolPair?>(null);
        Click(AutoTimeButton);
        Check(AutoTimeCancel.IsVisible && !AutoTimeButton.IsVisible, "no Cancel button");
        Check(await Finished() == T("timing.needsFfmpeg") && AutoTimeFfmpeg.IsVisible, "FFmpeg is missing and nobody says so");

        // A tool that never ends is stopped with Cancel, and when another movie opens.
        var endless = Path.Combine(folder, "endless.cmd");
        File.WriteAllText(endless, "@echo off\r\n:again\r\nping -n 2 127.0.0.1 >nul\r\ngoto again\r\n");
        toolDiscovery = Task.FromResult<ToolPair?>(new(endless, endless, "", false));
        Click(AutoTimeButton);
        await Until(() => Helpers().Except(others).Any(), "helper started");
        await Task.Delay(300);
        Check(timingRun != null, "it did not wait for the tool");
        Click(AutoTimeCancel);
        Check(await Finished() == T("timing.cancelled") && Timings.Get(late) == null, "Cancel");
        await Until(() => !Helpers().Except(others).Any(), "helper ended after Cancel");
        Click(AutoTimeButton);
        await Until(() => Helpers().Except(others).Any(), "helper started again");
        LoadVideo(Path.GetFullPath("tests/fixtures/sample.mp4"), []);
        await Until(() => timingRun == null && !AutoTimeStatus.IsVisible, "stopped by another movie");
        // Listing the subtitles of the new movie uses the same endless tool.
        toolDiscovery = Task.FromResult<ToolPair?>(tools);
        LoadVideo(film, [late]);
        await Until(() => player.State == VLCState.Paused && Duration > 1000 && AutoTimeReference.ItemCount > 1, "spoken film again");
        await Until(() => !Helpers().Except(others).Any(), "helper ended after the movie changed");
        Check(Timings.Get(late) == null, "a stopped comparison changed the timing");

        // The speech in the film is used on its own when the film has no other subtitle.
        AutoTimeReference.SelectedIndex = 0;
        Click(AutoTimeButton);
        var text = await Finished();
        Check(Timings.Get(late) is { } found && Math.Abs(found.OffsetMs + SpokenLate) < 120 && Math.Abs(found.Scale - 1) < 1e-6, $"{text} {Timings.Get(late)}");
        Check(text.Contains(T("timing.heard", ("fits", 5), ("parts", 5))), text);
        Click(AutoTimeUndo);
        Check(Timings.Get(late) == null, "Undo");

        // A subtitle of another film changes nothing.
        LoadVideo(film, [wrong]);
        await Until(() => player.State == VLCState.Paused && (AutoTimeSubtitle.SelectedItem as TimingChoice)?.Path == wrong, "wrong subtitle");
        AutoTimeReference.SelectedItem = Sound();
        Click(AutoTimeButton);
        Check(await Finished() == T("timing.noMatch") && Timings.Get(wrong) == null, "a wrong subtitle was changed: " + AutoTimeStatus.Text);

        // A download is corrected before it is shown, and still added when that fails.
        prefs = prefs with { AutoTimeDownloads = true };
        LoadVideo(film, []);
        await Until(() => player.State == VLCState.Paused && Duration > 1000, "film without its subtitle");
        ApplyDownloadedSubtitle(late, "primary");
        Check(!sidecars.Contains(late), "shown before it was compared");
        await Until(() => sidecars.Contains(late), "download added");
        Check(Timings.Get(late) != null, "the download was not corrected");
        Timings.Set(late, null);
        LoadVideo(film, []);
        await Until(() => player.State == VLCState.Paused && Duration > 1000, "film without subtitles");
        toolDiscovery = Task.FromResult<ToolPair?>(null);
        ApplyDownloadedSubtitle(late, "primary");
        await Until(() => sidecars.Contains(late), "download added without FFmpeg");
        Check(Timings.Get(late) == null && StatusText.Text == T("timing.needsFfmpeg"), "no reason was given: " + StatusText.Text);
        toolDiscovery = Task.FromResult<ToolPair?>(tools);
        await Until(() => !Helpers().Except(others).Any(), "no helper left");

        await CheckRatingsWait();
        prefs = before.prefs;
        LoadVideo(Path.GetFullPath("tests/fixtures/sample.mkv"), []);
        await Until(() => player.State == VLCState.Paused && Duration > 1000, "sample again");
        if (!before.IsVisible) ToggleInspector();
        else ShowInspector(before.SelectedIndex);
    }

    /// <summary>What the IMDb download asks before it starts.</summary>
    private async Task CheckRatingsWait()
    {
        await Until(() => !playingOrSending, "idle");
        Toggle();
        await Until(() => playingOrSending, "playing holds the ratings back");
        Toggle();
        await Until(() => !playingOrSending, "paused");
        foreach (var state in new[] { "preparing", "moving", "checking" })
        {
            ShowTransfer(new(state, Id: "test", Done: 1, Total: 2, Title: "New film"));
            await Until(() => playingOrSending, state + " holds the ratings back");
            ShowTransfer(new());
            await Until(() => !playingOrSending, state + " is over");
        }
        if (!Ratings.Busy().Equals(playingOrSending)) throw new Exception("The ratings ask something else.");
        var page = new PlayerPreferences(prefs, storage.Summary, Cleanup, false);
        page.ConfigureLibrary(Ratings, true);
        page.Show(this);
        if (page.LibraryPage.ImdbCheck.IsChecked == true) throw new Exception("The weekly check is on by default.");
        page.Close();
    }

    private const int SpokenLate = 2400, SpokenSeconds = 600;

    /// <summary>Lines of one to four seconds with gaps, always the same for the same number.</summary>
    private static (double Start, double End)[] SpokenLines(int seed)
    {
        var random = new Random(seed);
        var lines = new List<(double, double)>();
        for (var at = 3.0; at < SpokenSeconds - 8;)
        {
            var end = at + 1 + random.NextDouble() * 3;
            lines.Add((at, end));
            at = end + (random.Next(4) == 0 ? 3 + random.NextDouble() * 6 : 0.2 + random.NextDouble() * 1.5);
        }
        return [.. lines];
    }

    private static string Srt((double Start, double End)[] lines, double later) => string.Concat(lines.Select((line, i) =>
        FormattableString.Invariant($"{i + 1}\n{TimeSpan.FromSeconds(line.Start + later):hh\\:mm\\:ss\\,fff} --> {TimeSpan.FromSeconds(line.End + later):hh\\:mm\\:ss\\,fff}\nLine {i + 1}\n\n")));

    private static async Task MakeSpokenFilm(string ffmpeg, string film, string subtitle)
    {
        const int rate = 16000;
        var lines = SpokenLines(1);
        var samples = new double[SpokenSeconds * rate];
        for (var i = 0; i < samples.Length; i++) samples[i] = 0.01 * Math.Sin(i * 330 * Math.Tau / rate);
        var voice = new Random(7);
        foreach (var (start, end) in lines)
            for (var at = start; at < end;)
            {
                var (length, pitch, loud) = ((int)((0.11 + voice.NextDouble() * 0.15) * rate), 90 + voice.NextDouble() * 130, 0.05 + 0.1 * voice.NextDouble());
                for (var i = 0; i < length; i++)
                    for (var n = 1; n < 12; n++)
                        samples[(int)(at * rate) + i] += loud / 6 * Math.Sin(Math.PI * i / length) * Math.Sin(Math.Tau * n * pitch * i / rate);
                at += length / (double)rate + 0.02 + voice.NextDouble() * 0.07;
            }
        var raw = Path.ChangeExtension(film, ".pcm");
        await File.WriteAllBytesAsync(raw, samples.SelectMany(s => BitConverter.GetBytes((short)(Math.Clamp(s, -1, 1) * 32767))).ToArray());
        File.WriteAllText(subtitle, Srt(lines, SpokenLate / 1000.0));
        var info = ToolPlatform.Start(ffmpeg);
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate=10:duration={SpokenSeconds}",
            "-f", "s16le", "-ar", $"{rate}", "-ac", "1", "-i", raw, "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", film }) info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        var errors = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        if (child.ExitCode != 0) throw new Exception("FFmpeg made no film: " + await errors);
    }
}
