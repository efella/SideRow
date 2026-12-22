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

        var target = new string('A', 64);
        var other = new string('B', 64);
        bool Open(bool playing, bool ready, string key, string token) =>
            EpisodeFlow.CanOpen(playing, ready, key, target, token, "S01E05");
        Check(!Open(true, true, target, "S01E05"), "A transfer cannot interrupt active playback.");
        Check(!Open(false, true, other, "S01E05") && !Open(false, true, target, "S01E06"),
            "Batch completions must match both content and the current host episode.");
        Check(!Open(false, false, target, "S01E05") && Open(false, true, target, "S01E05"),
            "Only the matching playable episode may open.");
        Check(!EpisodeFlow.CanAcceptSwitch(true, false, false) &&
            !EpisodeFlow.CanAcceptSwitch(false, true, false) &&
            EpisodeFlow.CanAcceptSwitch(true, false, true) &&
            EpisodeFlow.CanAcceptSwitch(false, false, false),
            "Unsolicited episode switches must wait when playing or scheduled.");
        Check(EpisodeFlow.ShouldFinishCurrent(false, true, true) &&
            !EpisodeFlow.ShouldFinishCurrent(true, true, true) &&
            !EpisodeFlow.ShouldFinishCurrent(false, false, true) &&
            !EpisodeFlow.ShouldFinishCurrent(false, true, false),
            "Only a guest actively playing an episode should finish before switching.");
        Check(!EpisodeFlow.CanOpen(false, true, target, target, "S01E01", "S01E02") &&
            EpisodeFlow.CanOpen(false, true, target, target, "S01E02", "S01E02"),
            "Identical-byte episodes must still match the exact host episode token.");
        Check(EpisodeFlow.CanOpenQueued(false, true, other, "", true, target, target, true, "S01E01", "S01E01") &&
            !EpisodeFlow.CanOpenQueued(false, true, other, "", true, target, target, true, "S01E02", "S01E01") &&
            !EpisodeFlow.CanOpenQueued(false, true, other, "", true, target, target, false, "S01E01", "S01E01"),
            "Delivered season episodes must match by quick fingerprint before the manifest arrives while checking token and delivery.");
        Check(!EpisodeFlow.CanAutoOpenLocated(true, false) &&
            !EpisodeFlow.CanAutoOpenLocated(false, true) &&
            !EpisodeFlow.CanAutoOpenLocated(true, true) &&
            EpisodeFlow.CanAutoOpenLocated(false, false),
            "Automatic local-file opening must never overwrite an active season transfer or queued episode.");
        Check(EpisodeFlow.MayAdvance(true, true, false) && !EpisodeFlow.MayAdvance(true, false, false),
            "Only the host can advance before both players have the file.");
        var queued = EpisodeFlow.Resolve(false, false, false, true, null);
        var moving = EpisodeFlow.Resolve(false, false, false, true, 42);
        var early = EpisodeFlow.Resolve(false, false, true, true, 73);
        var complete = EpisodeFlow.Resolve(false, true, false, false, null);
        var verified = EpisodeFlow.Resolve(true, true, false, false, null);
        Check(EpisodeFlow.Resolve(false, false, false, false, null).CanSend &&
            !new[] { queued, moving, early, complete, verified }.Any(state => state.CanSend),
            "Queued, downloading and completed episodes must never prompt for a duplicate upload.");
        Check(moving is { Stage: EpisodeStage.Transferring, Percent: 42 } &&
            early.Stage == EpisodeStage.EarlyStartReady && complete.Stage == EpisodeStage.Completed &&
            verified.Stage == EpisodeStage.Verified, "Transfer state must survive completion.");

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

            var ep1Path = Path.Combine(root, "Show.S01E01.mkv");
            var ep2Path = Path.Combine(root, "Show.S01E02.mkv");
            byte[] sampleBytes = [1, 2, 3, 4, 5, 6, 7, 8];
            File.WriteAllBytes(ep1Path, sampleBytes);
            File.WriteAllBytes(ep2Path, sampleBytes);
            try
            {
                var fp = MediaIdentity.ComputeAsync(ep1Path, CancellationToken.None).GetAwaiter().GetResult();
                var fp2 = MediaIdentity.ComputeAsync(ep2Path, CancellationToken.None).GetAwaiter().GetResult();
                Check(fp == fp2, "Identical test episode files should share the same fingerprint.");
                ILocalEpisodeLookup lookup = new IndexedEpisodeLookup();
                Check(lookup.Find(fp, "S01E02") == ep2Path,
                    "Token-aware lookup should return the matching episode when bytes are identical.");
                Check(lookup.Find(fp, "S01E03") == null,
                    "Token-aware lookup should return null when no cached file matches the token.");
                Check(lookup.Matches(ep2Path, fp) && !lookup.Matches(ep2Path, other),
                    "Lookup fingerprint verification should accept exact matches and reject mismatches.");
            }
            finally
            {
                MediaIdentity.Invalidate(ep1Path);
                MediaIdentity.Invalidate(ep2Path);
            }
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
