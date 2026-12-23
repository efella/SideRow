using System.Text.Json;

namespace WatchTogether.Desktop;

internal static class Phase1Checks
{
    private static void Require(bool condition, string name)
    {
        if (!condition)
            throw new Exception("Phase1Checks failed: " + name);
    }

    internal static void Run()
    {
        CheckCropDetector();
        CheckSeriesTrackStore();
        CheckSeekHistory();
        CheckChapterNavigation();
        CheckPreferencesRoundTrip();
    }

    private static void CheckCropDetector()
    {
        const string sampleStderr = """
            Input #0, matroska, from 'movie.mkv':
              Stream #0:0: Video: h264 (High), yuv420p(progressive), 1920x1080 [SAR 1:1 DAR 16:9], 23.976 fps
            [Parsed_cropdetect_0 @ 000001] x1:0 x2:1919 y1:138 y2:941 w:1920 h:804 x:0 y:138 pts:100 t:4.17 crop=1920:804:0:138
            [Parsed_cropdetect_0 @ 000001] x1:0 x2:1919 y1:138 y2:941 w:1920 h:804 x:0 y:138 pts:101 t:4.21 crop=1920:804:0:138
            """;

        var dims = VideoCropDetector.ParseSourceDimensions(sampleStderr);
        Require(dims.Width == 1920 && dims.Height == 1080, $"parse source dims got {dims.Width}x{dims.Height}");

        var samples = VideoCropDetector.ParseCropSamples(sampleStderr);
        Require(samples.Length == 2 && samples[0] == new CropRect(1920, 804, 0, 138), "parse crop samples");

        // Multi-keyframe union prevents dark scenes from over-cropping real picture.
        var darkAndNormal = new[]
        {
            new CropRect(1920, 620, 0, 230), // dark letterbox frame
            new CropRect(1920, 804, 0, 138), // real 2.39:1 frame
            new CropRect(1920, 800, 0, 140),
        };
        var union = VideoCropDetector.ComputeUnion(darkAndNormal, 1920, 1080);
        Require(union == new CropRect(1920, 804, 0, 138), $"union bounding box got {union}");
        Require(union!.Value.ToVlcGeometry() == "1920:804", $"VLC centered ratio format got '{union!.Value.ToVlcGeometry()}'");

        // Asymmetric dark-bottom sample clamps symmetrically to smaller bar (zero bottom picture loss).
        var asymDarkBottom = new[]
        {
            new CropRect(1920, 778, 0, 102), // top=102, bottom=200
        };
        var symCrop = VideoCropDetector.ComputeUnion(asymDarkBottom, 1920, 1080);
        Require(symCrop == new CropRect(1920, 876, 0, 102), $"asymmetric dark-bottom clamp got {symCrop}");
        Require(symCrop!.Value.ToVlcGeometry() == "1920:876", $"expected 1920:876, got '{symCrop!.Value.ToVlcGeometry()}'");

        // Odd bar heights round down to an even pixel count.
        var oddBars = new[]
        {
            new CropRect(1920, 827, 0, 103), // top=103, bottom=150 -> trimY=102
        };
        var oddCrop = VideoCropDetector.ComputeUnion(oddBars, 1920, 1080);
        Require(oddCrop == new CropRect(1920, 876, 0, 102) && oddCrop!.Value.ToVlcGeometry() == "1920:876",
            $"odd bar even rounding got {oddCrop}");

        // Pure 16:9 frame returns null.
        Require(VideoCropDetector.ComputeUnion([new CropRect(1920, 1080, 0, 0)], 1920, 1080) is null, "pure 16:9 returns null");

        // Mixed IMAX + scope expands union to full 16:9 -> returns null (no crop).
        var mixedImax = new[]
        {
            new CropRect(1920, 804, 0, 138),
            new CropRect(1920, 1080, 0, 0),
        };
        Require(VideoCropDetector.ComputeUnion(mixedImax, 1920, 1080) is null, "mixed IMAX stays uncropped");

        // Negligible < 16 px trim ignored.
        var tinyTrim = new[]
        {
            new CropRect(1916, 1072, 2, 4), // total diff = 4 + 8 = 12 px < 16
        };
        Require(VideoCropDetector.ComputeUnion(tinyTrim, 1920, 1080) is null, "ignore <16px no-op trim");

        // Borderline >= 16 px trim applies.
        var validTrim = new[]
        {
            new CropRect(1920, 1064, 0, 8), // total diff = 16 px
        };
        Require(VideoCropDetector.ComputeUnion(validTrim, 1920, 1080) == new CropRect(1920, 1064, 0, 8), "apply 16px trim");

        // Degenerate crop (< 40% width or height) rejected before unioning.
        var degenerate = new[]
        {
            new CropRect(400, 300, 760, 390),
            new CropRect(1920, 200, 0, 440),
        };
        Require(VideoCropDetector.ComputeUnion(degenerate, 1920, 1080) is null, "reject degenerate tiny crops");

        var mixedDegenerate = new[]
        {
            new CropRect(1920, 200, 0, 440), // < 40% height, must be discarded before union
            new CropRect(1920, 876, 0, 102),
        };
        var afterDiscard = VideoCropDetector.ComputeUnion(mixedDegenerate, 1920, 1080);
        Require(afterDiscard == new CropRect(1920, 876, 0, 102) && afterDiscard!.Value.ToVlcGeometry() == "1920:876",
            $"degenerate frame poisoned union: {afterDiscard}");
    }

    private static void CheckSeriesTrackStore()
    {
        var dir = Directory.CreateTempSubdirectory("wt-series-tracks-");
        try
        {
            var root = dir.FullName;
            var ep1 = Path.Combine(root, "Severance.S01E01.Good.News.mkv");
            var ep2 = Path.Combine(root, "Severance.S01E02.Half.Loop.mkv");
            File.WriteAllBytes(ep1, [1, 2, 3, 4]);
            File.WriteAllBytes(ep2, [5, 6, 7, 8]);

            var key1 = SeriesTrackStore.SeriesKey(ep1);
            var key2 = SeriesTrackStore.SeriesKey(ep2);
            Require(key1 == "severance" && key1 == key2, $"series keys match: {key1} vs {key2}");
            Require(SeriesTrackStore.SeriesKey(Path.Combine(root, "Dune.2021.mkv")) is null, "movie has null series key");

            SeriesTrackStore.ResetCache();
            SeriesTrackStore.Save(root, key1!, new SeriesTrackPreference(
                AudioLanguage: "ja",
                AudioLabel: "Japanese",
                SubtitleLanguage: "tr",
                SubtitleLabel: "Turkish",
                SubtitlesOff: false,
                CropGeometry: "239:100",
                CropPreset: "2.39:1"));

            // Simulate restart via cache reset.
            SeriesTrackStore.ResetCache();
            var loaded = SeriesTrackStore.Load(root, key2);
            Require(loaded is { AudioLanguage: "ja", AudioLabel: "Japanese", SubtitleLanguage: "tr", SubtitleLabel: "Turkish", SubtitlesOff: false, CropGeometry: "239:100", CropPreset: "2.39:1" },
                "round-trip series track preferences");

            // Explicit SubtitlesOff persists and clears label while retaining audio/crop.
            SeriesTrackStore.Update(root, key2!, prev => prev with { SubtitlesOff = true, SubtitleLabel = null, SubtitleLanguage = null });
            SeriesTrackStore.ResetCache();
            var offLoaded = SeriesTrackStore.Load(root, key1);
            Require(offLoaded is { AudioLanguage: "ja", SubtitlesOff: true, SubtitleLabel: null, CropGeometry: "239:100" },
                "explicit SubtitlesOff persists without clobbering audio or crop");

            // Verify series-tracks.json exists and NO synthetic playback/<hash>.json files were created.
            Require(File.Exists(SeriesTrackStore.StorePath(root)), "series-tracks.json created");
            var playbackDir = Path.Combine(root, "playback");
            Require(!Directory.Exists(playbackDir) || Directory.GetFiles(playbackDir, "*.json").Length == 0,
                "zero synthetic playback/<hash>.json files created");
        }
        finally
        {
            SeriesTrackStore.ResetCache();
            dir.Delete(true);
        }
    }

    private static void CheckSeekHistory()
    {
        var history = new SeekHistory(10);
        Require(!history.TryPop(out _), "empty pop returns false");

        for (var i = 1; i <= 12; i++)
            history.Push(i * 1000L);
        Require(history.Count == 10, $"capacity cap expected 10, got {history.Count}");

        // Consecutive duplicate ignored.
        history.Push(12_000L);
        Require(history.Count == 10, "duplicate push suppressed");

        // LIFO pop order returns 12000 down to 3000 (1000 and 2000 evicted).
        var popped = new List<long>();
        while (history.TryPop(out var p)) popped.Add(p);
        Require(popped.Count == 10 && popped[0] == 12_000L && popped[^1] == 3_000L, "LIFO order and eviction");

        history.Push(5_000L);
        history.Clear();
        Require(history.Count == 0 && !history.TryPop(out _), "clear empties history");
    }

    private static void CheckChapterNavigation()
    {
        const long epDuration = 24 * 60 * 1000L; // 24 min
        foreach (var title in new[] { "Intro", "Opening", "OP", "OP 1", "Title Sequence", "Opening Credits", "Credits" })
        {
            var chapters = ChapterNavigation.Build([(0, "Cold Open"), (60_000, title), (150_000, "Act 1")], epDuration);
            var intro = ChapterNavigation.FindIntroChapter(chapters, epDuration);
            Require(intro is { StartMs: 60_000, EndMs: 150_000 }, $"matched intro title '{title}'");
        }

        // Reject mid-episode / end credits (> 25% of duration).
        var lateCredits = ChapterNavigation.Build([(0, "Main"), (epDuration - 90_000, "Credits")], epDuration);
        Require(ChapterNavigation.FindIntroChapter(lateCredits, epDuration) is null, "reject end credits");

        // Reject too short (< 15 s) or too long (> 210 s).
        var tooShort = ChapterNavigation.Build([(0, "Opening"), (10_000, "Part A")], epDuration);
        Require(ChapterNavigation.FindIntroChapter(tooShort, epDuration) is null, "reject <15s intro");

        var tooLong = ChapterNavigation.Build([(0, "Intro"), (220_000, "Part A")], epDuration);
        Require(ChapterNavigation.FindIntroChapter(tooLong, epDuration) is null, "reject >210s intro");

        // Reject non-matching titles.
        var nonMatching = ChapterNavigation.Build([(0, "Prologue"), (90_000, "Stop")], epDuration);
        Require(ChapterNavigation.FindIntroChapter(nonMatching, epDuration) is null, "reject non-matching titles");

        // Previous/Next chapter navigation.
        var navChapters = ChapterNavigation.Build([(0, "Cold Open"), (60_000, "Intro"), (150_000, "Act 1")], epDuration);
        Require(ChapterNavigation.FindNext(navChapters, 10_000) is { StartMs: 60_000 }, "next chapter from cold open");
        Require(ChapterNavigation.FindPrevious(navChapters, 75_000) is { StartMs: 60_000 }, "prev restarts current chapter after 3s");
        Require(ChapterNavigation.FindPrevious(navChapters, 61_000) is { StartMs: 0 }, "prev jumps to prior chapter within 3s");
    }

    private static void CheckPreferencesRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory("wt-phase1-prefs-");
        try
        {
            // Bare {"Version":1} retains Phase 1 & Phase 3 defaults.
            var barePath = Path.Combine(dir.FullName, "bare.json");
            File.WriteAllText(barePath, """{"Version":1}""");
            var bare = PreferencesStore.Load(barePath).Preferences;
            Require(bare.Version == 1 &&
                    bare.EqualizerPreset == "Off" &&
                    bare.CustomEqualizerBands.Length == 0 &&
                    !bare.AutoCropBlackBars &&
                    bare.DiscordPresence == DiscordPresenceMode.ActivityOnly &&
                    bare.DiscordAllowInvites,
                "bare Version=1 JSON preserves Phase 1 and Phase 3 defaults");

            // Dialogue Boost + AutoCropBlackBars round-trip.
            var boostPath = Path.Combine(dir.FullName, "boost.json");
            var boostPrefs = new AppPreferences
            {
                EqualizerPreset = MainWindow.DialogueBoostPresetName,
                AutoCropBlackBars = true
            };
            PreferencesStore.SaveAtomic(boostPath, boostPrefs);
            var boostLoaded = PreferencesStore.Load(boostPath).Preferences;
            Require(boostLoaded.Version == 1 &&
                    boostLoaded.EqualizerPreset == MainWindow.DialogueBoostPresetName &&
                    boostLoaded.AutoCropBlackBars,
                "Dialogue Boost and AutoCropBlackBars round-trip");

            // Custom EQ bands round-trip + sanitization clamping.
            var customPath = Path.Combine(dir.FullName, "custom.json");
            var customPrefs = new AppPreferences
            {
                EqualizerPreset = "Custom",
                CustomEqualizerBands = [-25f, -5f, 0f, 3.5f, 25f, float.NaN, 1f, -2f, 4f, -1f, 9f]
            };
            PreferencesStore.SaveAtomic(customPath, customPrefs);
            var customLoaded = PreferencesStore.Load(customPath).Preferences;
            Require(customLoaded.EqualizerPreset == "Custom" &&
                    customLoaded.CustomEqualizerBands.Length == 10 &&
                    customLoaded.CustomEqualizerBands[0] == -20f &&
                    customLoaded.CustomEqualizerBands[4] == 20f &&
                    customLoaded.CustomEqualizerBands[5] == 0f,
                "Custom EQ bands sanitized to 10 clamped finite values");
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
