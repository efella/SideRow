namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private static void CheckEpisodes()
    {
        static void Check(bool passed, string message)
        {
            if (!passed)
                throw new InvalidOperationException(message);
        }

        var release = Episode.Parse("[Group] My.Show.S01E02E03.The.Pilot.1080p.WEB-DL.x265-Group.mkv");
        Check(release is { Title: "The Pilot", Series: "My Show", Season: 1, Number: 2, Last: 3, Token: "S01E02E03" },
            "Episode parsing should keep the series, title and episode range.");
        Check(release.Badges == "1080p WEB-DL HEVC", "Episode parsing should extract release badges.");
        Check(Episode.Parse("My.Show.2x01.mp4").Token == "S02E01", "Cross-style numbering should normalize.");
        Check(Episode.Parse(Path.Combine("My Show", "Season 2", "E03.mkv"))
            is { Series: "My Show", Token: "S02E03" }, "Season folders should supply the season number.");
        Check(Episode.Parse("My.Film.2024.1080p.mkv") is { Title: "My Film 2024", Token: "" },
            "Film years should stay in the title.");
        Check(Episode.Compare("Show.S01E02.mp4", "Show.S01E10.mp4") < 0
            && Episode.Compare("Show.S02E10.mp4", "Show.S10E01.mp4") < 0, "Episode sorting should be numeric.");
        Check(Sidecar.LanguageCode(" Türkçe ") == "tr" && Sidecar.LanguageCode("TUR") == "tr"
            && Sidecar.LanguageCode("English") == "en" && Sidecar.LanguageCode("off") == "off"
            && Sidecar.LanguageCode("English commentary") == "und", "Language settings should use exact names and codes.");

        var root = Path.Combine(Path.GetTempPath(), "WatchTogether-Episodes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            void Touch(params string[] parts)
            {
                var path = Path.Combine([root, .. parts]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
            }

            Touch("My.Show.S01E02.tr.forced.sdh.srt");
            Touch("Subtitles", "S01E02.en.ass");
            Touch("Subs", "My.Show.S01E02", "2_English.vtt");
            Touch("Subtitles", "Other.Show.S01E02.de.srt");
            Touch("Subtitles", "S01E03.fr.srt");
            Touch("Subs", "S02E02", "1_Turkish.ssa");
            Touch("Subs", "S01E02", "1_Turkish.txt");
            Touch("Unrelated.en.srt");
            var matches = Sidecar.Find(Path.Combine(root, "My.Show.S01E02.mkv"));
            Check(matches is
                [{ Language: "tr", Forced: true, Sdh: true }, { Language: "en" }, { Language: "en" }],
                "Sidecars should match each supported tier in order and exclude unrelated files.");
            Check(matches[0].Label.Contains("Turkish") && matches[0].Label.Contains("Forced")
                && matches[0].Label.Contains("SDH"), "Sidecar labels should show the language and flags.");
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (string.Equals(Path.GetDirectoryName(resolved), temp, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(resolved, recursive: true);
        }
    }
}
