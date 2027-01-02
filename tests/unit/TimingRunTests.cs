using System.Diagnostics;

namespace SideRow.Desktop.Tests;

public class TimingRunTests
{
    [Fact]
    public void A_result_is_used_only_while_everything_is_as_it_was()
    {
        using var folder = new TemporaryFolder();
        var subtitle = folder.File("Film.srt", "one");
        using var run = new TimingRun(subtitle, "film.mkv");
        Assert.True(run.CanUse("film.mkv", [subtitle]));
        Assert.False(run.CanUse("other.mkv", [subtitle]));
        Assert.False(run.CanUse("film.mkv", []));
        File.WriteAllText(subtitle, "changed");
        Assert.False(run.CanUse("film.mkv", [subtitle]));
    }

    [Fact]
    public void A_cancelled_result_is_never_used()
    {
        using var folder = new TemporaryFolder();
        var subtitle = folder.File("Film.srt");
        var run = new TimingRun(subtitle, "film.mkv");
        run.Stop();
        Assert.True(run.Token.IsCancellationRequested);
        Assert.False(run.CanUse("film.mkv", [subtitle]));
        Assert.Equal("timing.cancelled", run.Message(new OperationCanceledException(), true));
        // The helper was stopped in the middle of a line.
        Assert.Equal("timing.cancelled", run.Message(new System.Text.Json.JsonException(), true));
        run.Dispose();
        run.Stop();
    }

    [Fact]
    public async Task A_comparison_that_takes_too_long_says_so()
    {
        using var folder = new TemporaryFolder();
        var subtitle = folder.File("Film.srt");
        using var run = new TimingRun(subtitle, "film.mkv", TimeSpan.FromMilliseconds(20));
        var wait = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(30), run.Token));
        Assert.False(run.CanUse("film.mkv", [subtitle]));
        Assert.Equal("timing.tooSlow", run.Message(wait, true));
    }

    [Fact]
    public void Each_failure_has_its_own_message()
    {
        using var folder = new TemporaryFolder();
        using var run = new TimingRun(folder.File("Film.srt"), "");
        string[] keys =
        [
            .. new[] { "subtitle", "reference", "video", "tools", SubbsException.Crashed }.Select(code => run.Message(new SubbsException(code, ""), true)),
            run.Message(new SubbsException("tools", ""), false),
            run.Message(new InvalidDataException(), true),
            .. Enum.GetValues<AlignmentStatus>().Where(s => s != AlignmentStatus.Aligned).Select(TimingRun.Message)
        ];
        Assert.Equal(keys.Length, keys.Distinct().Count());
        var texts = keys.Select(key => Localization.Loc.Instance[key]).ToArray();
        Assert.DoesNotContain(texts, t => t.StartsWith("timing."));
        Assert.Equal(texts.Length, texts.Distinct().Count());
        // A missing helper is the app's fault, and not the file's.
        Assert.Equal("timing.crashed", run.Message(new System.ComponentModel.Win32Exception(), true));
    }

    [Fact]
    public void The_sound_that_plays_is_the_one_to_listen_to()
    {
        // VLC's numbers have gaps, and -1 means that no track plays.
        int[] tracks = [1, 2, 5, 6];
        Assert.Equal(new("film.mkv", 1), AlignmentSound.Playing("film.mkv", ["dub.mka", "notes.mp3"], tracks, 2));
        Assert.Equal(new("dub.mka", 0), AlignmentSound.Playing("film.mkv", ["dub.mka", "notes.mp3"], tracks, 5));
        Assert.Equal(new("notes.mp3", 0), AlignmentSound.Playing("film.mkv", ["dub.mka", "notes.mp3"], tracks, 6));
        Assert.Equal(new("film.mkv", 0), AlignmentSound.Playing("film.mkv", ["dub.mka", "notes.mp3"], tracks, -1));
        Assert.Equal(new("film.mkv", 0), AlignmentSound.Playing("film.mkv", [], [], -1));
        // The separate files are not open yet.
        Assert.Equal(new("film.mkv", 0), AlignmentSound.Playing("film.mkv", ["dub.mka", "notes.mp3"], [1], 1));
    }

    // ---- The real helper, which `cargo test` or `cargo build` in subbs-core puts there. ----

    private static readonly string Helper = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../subbs-core/target/debug", OperatingSystem.IsWindows() ? "subbs-core.exe" : "subbs-core"));

    private sealed class HelperFactAttribute : FactAttribute
    {
        // On GitHub the helper is always built first, and a missing one is an error there.
        public HelperFactAttribute()
        {
            if (!File.Exists(Helper) && Environment.GetEnvironmentVariable("CI") == null) Skip = "Run `cargo build` in subbs-core first.";
        }
    }

    private static async Task<AlignmentResult> Align(string subtitle, string? video, string[] references, ToolPair? tools, CancellationToken cancel = default)
    {
        ToolPlatform.TestCore = Helper;
        try { return await Aligner.Align(subtitle, video, references, null, video == null ? null : new(video, 0), tools, cancel).WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { ToolPlatform.TestCore = null; }
    }

    /// <summary>A program that runs until it is stopped and writes to a file all the time, or one that fails.</summary>
    private static string Script(TemporaryFolder folder, string name, string? ticks)
    {
        if (OperatingSystem.IsWindows())
            return folder.File(name + ".cmd", ticks == null ? "@echo broken 1>&2\r\n@exit /b 1\r\n" : $"@echo off\r\n:again\r\necho x>>\"{ticks}\"\r\nping -n 1 127.0.0.1 >nul\r\ngoto again\r\n");
        var script = folder.File(name, ticks == null ? "#!/bin/sh\necho broken >&2\nexit 1\n" : $"#!/bin/sh\nwhile :; do echo x >> '{ticks}'; sleep 0.05; done\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private static string Lines(int count) => string.Concat(Enumerable.Range(0, count)
        .Select(i => $"{i + 1}\n{TimeSpan.FromSeconds(i * 7 + i % 5):hh\\:mm\\:ss},000 --> {TimeSpan.FromSeconds(i * 7 + i % 5 + 2):hh\\:mm\\:ss},000\nLine {i}\n\n"));

    [HelperFact]
    public async Task Cancelling_ends_the_helper_and_the_tool_it_started()
    {
        using var folder = new TemporaryFolder();
        var ticks = Path.Combine(folder.Path, "ticks");
        var endless = Script(folder, "endless", ticks);
        var (subtitle, video) = (folder.File("Film.srt", Lines(60)), folder.File("film.mp4"));
        using var run = new TimingRun(subtitle, video);
        var align = Align(subtitle, video, [], new(endless, endless, "", false), run.Token);
        for (var n = 0; !File.Exists(ticks); n++)
        {
            Assert.True(n < 300 && !align.IsCompleted, "The tool did not start.");
            await Task.Delay(50);
        }
        var clock = Stopwatch.StartNew();
        run.Stop();
        var problem = await Assert.ThrowsAnyAsync<Exception>(() => align);
        Assert.Equal("timing.cancelled", run.Message(problem, true));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"It took {clock.Elapsed}.");
        Assert.False(run.CanUse(video, [subtitle]));
        await Task.Delay(300);
        var size = new FileInfo(ticks).Length;
        await Task.Delay(700);
        Assert.Equal(size, new FileInfo(ticks).Length);
    }

    [HelperFact]
    public async Task Quitting_ends_the_helper_and_the_tool_it_started()
    {
        using var folder = new TemporaryFolder();
        var ticks = Path.Combine(folder.Path, "ticks");
        var endless = Script(folder, "endless", ticks);
        var align = Align(folder.File("Film.srt", Lines(60)), folder.File("film.mp4"), [], new(endless, endless, "", false));
        for (var n = 0; !File.Exists(ticks); n++)
        {
            Assert.True(n < 300 && !align.IsCompleted, "The tool did not start.");
            await Task.Delay(50);
        }
        await Task.Run(SubbsClient.TerminateAllActive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SubbsException.Crashed, (await Assert.ThrowsAsync<SubbsException>(() => align)).Code);
        await Task.Delay(300);
        var size = new FileInfo(ticks).Length;
        await Task.Delay(700);
        Assert.Equal(size, new FileInfo(ticks).Length);
    }

    [Fact]
    public async Task A_program_that_does_not_answer_is_ended_by_force()
    {
        using var folder = new TemporaryFolder();
        var ticks = Path.Combine(folder.Path, "ticks");
        using var program = Process.Start(ToolPlatform.Start(Script(folder, "endless", ticks)))!;
        for (var n = 0; !File.Exists(ticks); n++)
        {
            Assert.True(n < 300, "The program did not start.");
            await Task.Delay(50);
        }
        await Task.Run(() => SubbsClient.End(program)).WaitAsync(TimeSpan.FromSeconds(10));
        await program.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        var size = new FileInfo(ticks).Length;
        await Task.Delay(700);
        Assert.Equal(size, new FileInfo(ticks).Length);
    }

    [HelperFact]
    public async Task The_helper_says_what_could_not_be_used()
    {
        using var folder = new TemporaryFolder();
        var (subtitle, video, missing) = (folder.File("Film.srt", Lines(60)), folder.File("film.mp4"), Path.Combine(folder.Path, "missing.srt"));
        var broken = Script(folder, "broken", null);
        using var run = new TimingRun(subtitle, video);
        async Task<string> Message(string file, string? movie, string[] references, ToolPair? tools) =>
            run.Message(await Assert.ThrowsAsync<SubbsException>(() => Align(file, movie, references, tools)), tools != null);
        Assert.Equal("timing.subtitleUnreadable", await Message(missing, null, [], null));
        Assert.Equal("timing.referenceUnreadable", await Message(subtitle, null, [missing], null));
        Assert.Equal("timing.needsFfmpeg", await Message(subtitle, video, [], null));
        Assert.Equal("timing.videoUnreadable", await Message(subtitle, video, [], new(broken, broken, "", false)));
        Assert.Equal("timing.toolFailed", await Message(subtitle, video, [], new(missing, missing, "", false)));
        Assert.Equal(AlignmentStatus.NoReference, (await Align(subtitle, null, [], null)).Status);
    }
}
