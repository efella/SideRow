namespace SideRow.Desktop.Tests;

public class SubtitleTimingTests
{
    private static string Shift(string text, string extension, double scale, long offset) => SubtitleRetimer.Apply(text, extension, new(scale, offset));

    [Fact]
    public void Srt_times_move_and_the_text_stays() =>
        Assert.Equal("1\n00:00:03,500 --> 00:00:05,000 X1:40\n<i>Merhaba</i>\n10:20 --> yes\n",
            Shift("1\r\n00:00:01,000 --> 00:00:02,500 X1:40\r\n<i>Merhaba</i>\r\n10:20 --> yes\r\n", ".srt", 1, 2500));

    [Fact]
    public void Frame_rates_stretch_later_lines_more() =>
        Assert.Equal("1\n01:02:33,750 --> 01:02:35,835\nLast\n", Shift("1\n01:00:00,000 --> 01:00:02,000\nLast\n", ".srt", 25 / (24000 / 1001.0), 0));

    [Fact]
    public void Lines_from_before_the_start_are_left_out() =>
        Assert.Equal("2\n00:00:00,000 --> 00:00:02,000\nB\n", Shift("1\n00:00:01,000 --> 00:00:02,000\nA\n\n2\n00:00:04,000 --> 00:00:07,000\nB\n", ".srt", 1, -5000).TrimStart('\n'));

    [Fact]
    public void Webvtt_keeps_its_short_times() =>
        Assert.Equal("WEBVTT\n\n00:02.000 --> 00:03.000 line:0\nHi <00:02.500>there", Shift("WEBVTT\n\n00:01.000 --> 00:02.000 line:0\nHi <00:01.500>there", ".vtt", 1, 1000));

    [Fact]
    public void Ass_keeps_styles_commas_and_other_sections()
    {
        const string text = "[Script Info]\nTitle: 0:00:01.00,0:00:02.00\n[V4+ Styles]\nStyle: Default,Arial,20\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:01.00,0:00:02.50,Default,Yes, {\\pos(1,2)}no\nDialogue: 0,0:00:00.10,0:00:00.20,Default,Early";
        var moved = Shift(text, ".ass", 1, -500).Split('\n');
        Assert.Equal(text.Split('\n')[..6], moved[..6]);
        Assert.Equal("Dialogue: 0,0:00:00.50,0:00:02.00,Default,Yes, {\\pos(1,2)}no", moved[6]);
        Assert.StartsWith("Comment:", moved[7]);
    }

    [Fact]
    public void A_correction_is_kept_apart_from_the_file_and_can_be_undone()
    {
        using var folder = new TemporaryFolder();
        const string text = "1\n00:00:01,000 --> 00:00:02,000\nMerhaba\n";
        var subtitle = folder.File("Film.tr.srt", text);
        var saved = Path.Combine(folder.Path, "timing.json");
        SubtitleTimingStore Store() => new(saved, Path.Combine(folder.Path, "copies"));
        Assert.Equal(subtitle, Store().Corrected(subtitle));
        Store().Set(subtitle, new(1, 1000));

        var copy = Store().Corrected(subtitle);
        Assert.NotEqual(subtitle, copy);
        Assert.Equal("Film.tr.srt", Path.GetFileName(copy));
        Assert.Contains("00:00:02,000 --> 00:00:03,000", File.ReadAllText(copy));
        Assert.Equal(text, File.ReadAllText(subtitle));

        // The same content somewhere else keeps its correction, and other content has none.
        Assert.Equal(new(1, 1000), Store().Get(folder.File("moved/Other.srt", text)));
        Assert.Null(Store().Get(folder.File("new.srt", text + "\n")));

        Store().Set(subtitle, null);
        Assert.Equal(subtitle, Store().Corrected(subtitle));
        File.WriteAllText(saved, "{broken");
        Assert.Null(Store().Get(subtitle));
    }

    [Fact]
    public void Senseless_corrections_are_not_used()
    {
        Assert.False(new TimingCorrection(double.NaN, 0).Usable);
        Assert.False(new TimingCorrection(5, 0).Usable);
        Assert.False(new TimingCorrection(1, 25 * 3600_000L).Usable);
        Assert.True(new TimingCorrection(25 / 23.976, -40_000).Usable);
    }

    [Fact]
    public void The_same_timing_is_recognised()
    {
        var right = new AlignmentResult(AlignmentStatus.Aligned, 1, 30, FirstShiftMs: 30, LastShiftMs: 30);
        Assert.True(right.SameAs(null, 0));
        Assert.True((right with { OffsetMs = 2000 }).SameAs(new(1, 1500), 500));
        Assert.False((right with { OffsetMs = 2000 }).SameAs(null, 0));
        Assert.False(new AlignmentResult(AlignmentStatus.Aligned, 25 / 23.976, 0, FirstShiftMs: 40, LastShiftMs: 200_000).SameAs(null, 0));
    }
}
