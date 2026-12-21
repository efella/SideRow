using System.Security.Cryptography;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private static void CheckPass2()
    {
        static void Check(bool passed, string message)
        {
            if (!passed) throw new InvalidOperationException(message);
        }

        // 1. DownloadOrganizer sanitization, marker, collision avoidance, no double-nesting
        Check(DownloadOrganizer.SanitizeSegment("CON") == "Media", "Reserved device names must sanitize.");
        Check(DownloadOrganizer.SanitizeSegment("Sweet Tooth: 1080p WEB-DL x265") == "Sweet_Tooth",
            "Release tags and illegal chars should sanitize cleanly.");
        Check(!DownloadOrganizer.SanitizeSegment("My Movie?!*<>").Contains('*'),
            "Illegal path characters must be stripped.");

        var root = Path.Combine(Path.GetTempPath(), "WatchTogether-Pass2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dlBase = Directory.CreateDirectory(Path.Combine(root, "dl-base")).FullName;
            var managed = DownloadOrganizer.EnsureManagedRoot(dlBase);
            Check(Path.GetFileName(managed) == "WatchTogether", "First managed root should be named WatchTogether.");
            Check(DownloadOrganizer.IsManagedRoot(managed), "Managed root marker must validate.");
            Check(DownloadOrganizer.EnsureManagedRoot(dlBase) == managed, "Existing managed root must be reused.");
            Check(DownloadOrganizer.EnsureManagedRoot(managed) == managed, "Selecting managed root directly must not double-nest.");

            var collidingBase = Directory.CreateDirectory(Path.Combine(root, "collide")).FullName;
            Directory.CreateDirectory(Path.Combine(collidingBase, "WatchTogether"));
            var fallback1 = DownloadOrganizer.EnsureManagedRoot(collidingBase);
            Check(Path.GetFileName(fallback1) == "WatchTogether-Downloads",
                "Unrelated WatchTogether folder must trigger WatchTogether-Downloads fallback.");

            var colliding2 = Directory.CreateDirectory(Path.Combine(root, "collide2")).FullName;
            Directory.CreateDirectory(Path.Combine(colliding2, "WatchTogether"));
            Directory.CreateDirectory(Path.Combine(colliding2, "WatchTogether-Downloads"));
            var fallback2 = DownloadOrganizer.EnsureManagedRoot(colliding2);
            Check(Path.GetFileName(fallback2) == "WatchTogether-2",
                "Second collision must pick WatchTogether-2.");

            var moviePreview = DownloadOrganizer.PreviewTargetDirectory(dlBase, "Dune.2021.1080p.mkv", false);
            Check(moviePreview.EndsWith(Path.Combine("WatchTogether", "Movies", "Dune_2021")),
                $"Unexpected movie preview: {moviePreview}");
            var seriesPreview = DownloadOrganizer.PreviewTargetDirectory(dlBase, "Sweet.Tooth.S01E03.mkv", true);
            Check(seriesPreview.EndsWith(Path.Combine("WatchTogether", "Series", "Sweet_Tooth", "Sweet_Tooth_Season_1")),
                $"Unexpected series preview: {seriesPreview}");

            // ReceivedStorage accepts clean managed root paths and rejects unmanaged paths.
            if (PlatformFiles.Supported)
            {
                var cleanEpDir = Directory.CreateDirectory(Path.Combine(managed, "Series", "Sweet_Tooth", "Sweet_Tooth_Season_1")).FullName;
                var cleanEp = Path.Combine(cleanEpDir, "Sweet_Tooth_S01E01.mkv");
                File.WriteAllBytes(cleanEp, [10, 20, 30, 40]);
                var cleanHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cleanEp)));
                var unmanagedFile = Path.Combine(root, "outside.mkv");
                File.WriteAllBytes(unmanagedFile, [10, 20, 30, 40]);
                var storage = new ReceivedStorage(Path.Combine(root, "registry"));
                storage.Register(cleanEp, [new(cleanEp, cleanHash, 4), new(unmanagedFile, cleanHash, 4)]);
                var summary = storage.Summary();
                Check(summary.StartsWith("1 registered") && summary.Contains("Sweet_Tooth_Season_1"),
                    $"ReceivedStorage should register clean managed path only. Got: {summary}");
            }

            // 2. Multi-season sibling detection (positive + generic root negative)
            var showRoot = Directory.CreateDirectory(Path.Combine(root, "film", "theriandizi")).FullName;
            var ts1 = Directory.CreateDirectory(Path.Combine(showRoot, "theriandizis1")).FullName;
            var ts2 = Directory.CreateDirectory(Path.Combine(showRoot, "theriandizis2")).FullName;
            var ts1e1 = Path.Combine(ts1, "theriandizi.S01E01.mkv");
            var ts2e1 = Path.Combine(ts2, "theriandizi.S02E01.mkv");
            File.WriteAllBytes(ts1e1, [1, 2, 3, 4]);
            File.WriteAllBytes(ts2e1, [5, 6, 7, 8]);
            var detected = SeasonScanner.DiscoverSeasons(ts1e1);
            Check(detected.Length == 2 && detected[0].SeasonNumber == 1 && detected[1].SeasonNumber == 2,
                $"Expected 2 seasons for theriandizis1/s2, got {detected.Length}.");

            var genericFilm = Path.Combine(root, "film");
            var otherShow = Directory.CreateDirectory(Path.Combine(genericFilm, "unrelated_show", "Season 1")).FullName;
            var otherEp = Path.Combine(otherShow, "Other.S01E01.mkv");
            File.WriteAllBytes(otherEp, [9, 9, 9, 9]);
            var genericSeason1 = Directory.CreateDirectory(Path.Combine(genericFilm, "Season 1")).FullName;
            var genericEp = Path.Combine(genericSeason1, "Solo.S01E01.mkv");
            File.WriteAllBytes(genericEp, [7, 7, 7, 7]);
            var genericResult = SeasonScanner.DiscoverSeasons(genericEp);
            Check(genericResult.Length == 1, "Generic /film root must not merge unrelated shows.");

            var sweetS1 = Directory.CreateDirectory(Path.Combine(managed, "Series", "Sweet_Tooth", "Sweet_Tooth_Season_1")).FullName;
            var sweetS2 = Directory.CreateDirectory(Path.Combine(managed, "Series", "Sweet_Tooth", "Sweet_Tooth_Season_2")).FullName;
            var st1 = Path.Combine(sweetS1, "Sweet_Tooth_S01E02.mkv");
            var st2 = Path.Combine(sweetS2, "Sweet_Tooth_S02E01.mkv");
            File.WriteAllBytes(st1, [2, 2, 2, 2, 2]);
            File.WriteAllBytes(st2, [3, 3, 3, 3, 3]);
            var sweetSeasons = SeasonScanner.DiscoverSeasons(st1);
            Check(sweetSeasons.Length == 2 && sweetSeasons[0].Label == "Season 1" && sweetSeasons[1].Label == "Season 2",
                "Prefixed Sweet_Tooth_Season_1/2 folders must detect both seasons.");

            // 3. LibraryService indexing + ILocalEpisodeLookup integration
            var userLib = Directory.CreateDirectory(Path.Combine(root, "user-lib")).FullName;
            var movieDir = Directory.CreateDirectory(Path.Combine(userLib, "Arrival")).FullName;
            var movieFile = Path.Combine(movieDir, "Arrival.2016.mkv");
            var posterFile = Path.Combine(movieDir, "poster.jpg");
            File.WriteAllBytes(movieFile, [11, 22, 33, 44, 55, 66]);
            File.WriteAllBytes(posterFile, [0xFF, 0xD8, 0xFF, 0xE0]);

            var snapshot = LibraryService.Scan([userLib], [managed], _ => (0, 0, false, 0));
            Check(snapshot.Cards.Any(c => c.Kind == LibraryKind.Movie && c.Title.Contains("Arrival")),
                "LibraryService should index movie cards.");
            Check(snapshot.Cards.Any(c => c.Kind == LibraryKind.Series && c.IsDownload && c.SeasonCount == 2),
                "LibraryService should group downloaded multi-season series cards.");

            var lookup = new LibraryEpisodeLookup();
            lookup.UpdateEntries(snapshot.AllEntries);
            var st1Fp = MediaIdentity.ComputeAsync(st1, CancellationToken.None).GetAwaiter().GetResult();
            try
            {
                Check(lookup.Find(new LocalEpisodeQuery(st1Fp, "S01E02")) == st1,
                    "LibraryEpisodeLookup should match by fingerprint + token.");
                Check(lookup.Find(new LocalEpisodeQuery("", "S01E02", "Sweet Tooth", 5)) == st1,
                    "LibraryEpisodeLookup should match verified title + token + exact size.");
                Check(lookup.Find(new LocalEpisodeQuery("", "S01E02", "Sweet Tooth", 999)) == null,
                    "LibraryEpisodeLookup must reject size mismatches.");
                Check(lookup.Matches(st1, st1Fp) && !lookup.Matches(st1, new string('F', 64)),
                    "LibraryEpisodeLookup.Matches must verify fingerprints.");
            }
            finally
            {
                MediaIdentity.Invalidate(st1);
            }

            // 4. ThumbnailService cache key, artwork priority, seek clamp, fallback
            var key1 = ThumbnailService.CacheKey(movieFile, 6, 100);
            var key2 = ThumbnailService.CacheKey(movieFile, 6, 101);
            Check(key1.Length == 64 && key1 != key2, "Thumbnail cache key must vary with mtime.");
            Check(ThumbnailService.FindFolderArtwork(movieFile) == posterFile,
                "Folder artwork poster.jpg must be discovered.");
            Check(ThumbnailService.ComputeSeekSeconds(100) >= 11.9 && ThumbnailService.ComputeSeekSeconds(100) <= 12.1,
                "Seek time should target ~12% of duration.");
            Check(ThumbnailService.ComputeSeekSeconds(2) < 1.0, "Short clips must clamp seek time safely.");
            using (var thumbs = new ThumbnailService(Path.Combine(root, "thumbs"), () => Task.FromResult<ToolPair?>(null)))
            {
                Check(thumbs.GetThumbnailPathAsync(movieFile, preferFolderArtwork: true).GetAwaiter().GetResult() == posterFile,
                    "ThumbnailService must prefer local folder artwork.");
            }

            // 5. NetworkConfig validation
            Check(NetworkConfig.IsValidHostPort(0) && NetworkConfig.IsValidHostPort(1024) && NetworkConfig.IsValidHostPort(65535),
                "Valid host UDP ports must pass.");
            Check(!NetworkConfig.IsValidHostPort(-1) && !NetworkConfig.IsValidHostPort(80) && !NetworkConfig.IsValidHostPort(65536),
                "Invalid host UDP ports must fail.");
            Check(NetworkConfig.TryNormalizeRelayUrl("", out var emptyRelay, out _) && emptyRelay == "",
                "Blank relay URL must be valid.");
            Check(NetworkConfig.TryNormalizeRelayUrl("https://relay.example.com", out var httpsRelay, out _) && httpsRelay.StartsWith("https://"),
                "HTTPS relay URL must be valid.");
            Check(NetworkConfig.TryNormalizeRelayUrl("http://localhost:3340", out var localRelay, out _) && localRelay.StartsWith("http://localhost:3340"),
                "http://localhost relay URL must be valid for local testing.");
            Check(!NetworkConfig.TryNormalizeRelayUrl("http://relay.example.com", out _, out _),
                "Non-loopback HTTP relay URL must be rejected.");
            Check(!NetworkConfig.TryNormalizeRelayUrl("https://user:pass@relay.example.com", out _, out _),
                "Relay URL with credentials must be rejected.");
            Check(!NetworkConfig.TryNormalizeRelayUrl("https://relay.example.com/#frag", out _, out _),
                "Relay URL with fragment must be rejected.");

            // 6. PreferencesStore persistence, migration, corruption recovery, window clamping & LibVLC audio sync
            var configDir = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
            var fresh = PreferencesStore.Load(Path.Combine(configDir, "does-not-exist.json"));
            Check(fresh.Preferences.Volume == 100 && !fresh.Preferences.Muted &&
                  fresh.Preferences.SubtitlesEnabled && fresh.Preferences.Style.Percent == 100 &&
                  !fresh.RecoveredFromCorruption && !fresh.UnsupportedFutureVersion && !fresh.Migrated,
                "Fresh launch with no saved preferences must default to unmuted 100% volume.");
            var configPath = Path.Combine(configDir, "preferences.json");
            var savedPrefs = new AppPreferences
            {
                Volume = 42,
                Muted = true,
                SubtitlesEnabled = false,
                Audio = ["ja", "en"],
                Subtitles = ["tr", "en"],
                LastAudioLanguage = "ja",
                LastSubtitleLanguage = "tr",
                Style = new SubtitleStyle
                {
                    Font = "Arial",
                    Percent = 135,
                    Color = 0xFFFF00,
                    Outline = 4,
                    Bold = true,
                    BackgroundOpacity = 96,
                    Margin = 24
                },
                Folder = managed,
                LibraryFolders = [userLib],
                DownloadRoots = [managed],
                HostUdpPort = 51820,
                EnablePortMapping = true,
                Relay = "https://relay.example.com/",
                WindowWidth = 1024,
                WindowHeight = 640,
                WindowX = 120,
                WindowY = 80,
                WindowMaximized = true
            };
            PreferencesStore.SaveAtomic(configPath, savedPrefs);
            var loaded = PreferencesStore.Load(configPath);
            Check(!loaded.UnsupportedFutureVersion && !loaded.RecoveredFromCorruption && !loaded.Migrated,
                "Saved preferences should load cleanly.");
            var lp = loaded.Preferences;
            Check(lp.Volume == 42 && lp.Muted && !lp.SubtitlesEnabled,
                "Volume, Muted, and SubtitlesEnabled must round-trip.");
            Check(lp.Audio.SequenceEqual(["ja", "en"]) && lp.Subtitles.SequenceEqual(["tr", "en"]) &&
                  lp.LastAudioLanguage == "ja" && lp.LastSubtitleLanguage == "tr",
                "Preferred and last languages must round-trip.");
            Check(lp.Style.Percent == 135 && lp.Style.Font == "Arial" && lp.Style.Color == 0xFFFF00 &&
                  lp.Style.Outline == 4 && lp.Style.Bold && lp.Style.BackgroundOpacity == 96 && lp.Style.Margin == 24,
                "Full subtitle style must round-trip.");
            Check(lp.Folder == managed && lp.LibraryFolders.SequenceEqual([userLib]) && lp.DownloadRoots.SequenceEqual([managed]) &&
                  lp.HostUdpPort == 51820 && lp.EnablePortMapping && lp.Relay == "https://relay.example.com/",
                "All Pass 2 settings must round-trip.");
            Check(lp.WindowWidth == 1024 && lp.WindowHeight == 640 && lp.WindowX == 120 && lp.WindowY == 80 && lp.WindowMaximized,
                "Window bounds and maximized state must round-trip.");

            // Clamping out-of-range values
            var clamped = PreferencesStore.Sanitize(new AppPreferences
            {
                Volume = 999,
                HostUdpPort = 80,
                Style = new SubtitleStyle { Percent = 999, BackgroundOpacity = -5, Margin = 999 },
                WindowWidth = double.NaN,
                WindowHeight = -10
            });
            Check(clamped.Volume == 200 && clamped.HostUdpPort == 0 && clamped.Style.Percent == 200 &&
                  clamped.Style.BackgroundOpacity == 0 && clamped.Style.Margin == 200 &&
                  clamped.WindowWidth == 0 && clamped.WindowHeight == 0,
                "Out-of-range preferences must clamp safely.");

            // Corrupt JSON recovery
            var corruptPath = Path.Combine(configDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ not valid json");
            var recovered = PreferencesStore.Load(corruptPath);
            Check(recovered.RecoveredFromCorruption && !recovered.UnsupportedFutureVersion &&
                  File.Exists(corruptPath + ".corrupt"),
                "Corrupt preferences must back up and fall back to defaults without blocking future saves.");
            PreferencesStore.SaveAtomic(corruptPath, savedPrefs);
            Check(PreferencesStore.Load(corruptPath).Preferences.Volume == 42,
                "Saving after corruption recovery must succeed.");

            // Future version preservation
            var futurePath = Path.Combine(configDir, "future.json");
            File.WriteAllText(futurePath, "{\"Version\":99,\"Volume\":10}");
            var future = PreferencesStore.Load(futurePath);
            Check(future.UnsupportedFutureVersion && !future.RecoveredFromCorruption,
                "Future preference versions must be marked unsupported to avoid clobbering.");

            // Legacy %LOCALAPPDATA% -> %APPDATA% migration
            var legacyPath = Path.Combine(configDir, "legacy-local.json");
            var newPath = Path.Combine(configDir, "new-roaming.json");
            PreferencesStore.SaveAtomic(legacyPath, savedPrefs with { Volume = 63, Muted = false });
            var migrated = PreferencesStore.Load(newPath, legacyLocalSettingsPath: legacyPath);
            Check(migrated.Migrated && migrated.Preferences.Volume == 63 && !migrated.Preferences.Muted,
                "Legacy preferences should migrate seamlessly to ConfigRoot.");

            // Window clamping across normal, oversized, unplugged monitor, and HiDPI scaling
            var primary = new ScreenRect(0, 0, 1920, 1080, 1.0);
            var normalPlace = PreferencesStore.ClampWindow(
                new AppPreferences { WindowWidth = 1000, WindowHeight = 620, WindowX = 100, WindowY = 90 }, [primary]);
            Check(normalPlace == new WindowPlacement(1000, 620, 100, 90, false),
                "Normal on-screen placement must stay unchanged.");
            var offscreen = PreferencesStore.ClampWindow(
                new AppPreferences { WindowWidth = 2400, WindowHeight = 1400, WindowX = 3500, WindowY = 2000, WindowMaximized = true }, [primary]);
            Check(offscreen.Width == 1920 && offscreen.Height == 1080 && offscreen.X == 0 && offscreen.Y == 0 && offscreen.Maximized,
                "Unplugged-monitor oversized window must clamp inside primary screen.");
            var hidpi = new ScreenRect(0, 0, 2880, 1620, 1.5);
            var hidpiPlace = PreferencesStore.ClampWindow(
                new AppPreferences { WindowWidth = 2500, WindowHeight = 1500, WindowX = 100, WindowY = 100 }, [hidpi]);
            Check(hidpiPlace.Width == 1920 && hidpiPlace.Height == 1080,
                "HiDPI screen clamping must divide physical pixels by scaling factor.");

            // PlaybackAudioSync LibVLC re-apply & in-session override
            var sync = new PlaybackAudioSync();
            sync.SetDesired(42, false);
            sync.ArmReapply(10);
            Check(sync.ShouldApplyOnTick(true, 100, false, out var av, out var am) && av == 42 && !am,
                "LibVLC snapping volume to 100% must trigger re-apply to saved 42%.");
            sync.SetDesired(65, false);
            Check(sync.ShouldApplyOnTick(true, 42, false, out av, out am) && av == 65 && !am,
                "In-session volume changes must never revert to startup value.");
            Check(!sync.ShouldApplyOnTick(true, 65, false, out _, out _) &&
                  !sync.ShouldApplyOnTick(true, 65, false, out _, out _) &&
                  !sync.IsArmed,
                "PlaybackAudioSync should disarm once LibVLC stabilizes.");
            sync.SetDesired(65, true);
            sync.ArmReapply(5);
            Check(sync.ShouldApplyOnTick(true, 65, false, out av, out am) && am && av == 0,
                "Muted state must re-apply if LibVLC unmutes on playback start.");

            // 7. DownloadOrganizer.FormatPathPreview & InsertPathWrapHints
            var shortPath = @"C:\Media\WatchTogether\Movies\Dune";
            Check(DownloadOrganizer.FormatPathPreview(shortPath, 68) == shortPath,
                "Short paths must not be truncated.");
            var deepWin = @"C:\Users\fur_k\AppData\Local\Temp\wt-live-ui-9cd85a4ec62b4d61956d0fa288ebeaca\WatchTogether\Series\Sweet_Tooth\Sweet_Tooth_Season_1";
            var fmtWin = DownloadOrganizer.FormatPathPreview(deepWin, 68);
            Check(fmtWin == @"C:\Users\…\WatchTogether\Series\Sweet_Tooth\Sweet_Tooth_Season_1",
                $"Unexpected Windows truncated path: {fmtWin}");
            var deepMac = "/Users/alice/Documents/Archive/Incoming/WatchTogether/Series/Sweet_Tooth/Sweet_Tooth_Season_1";
            var fmtMac = DownloadOrganizer.FormatPathPreview(deepMac, 68);
            Check(fmtMac.Contains('/') && !fmtMac.Contains('\\') && fmtMac.Contains('…') &&
                  fmtMac.EndsWith("WatchTogether/Series/Sweet_Tooth/Sweet_Tooth_Season_1"),
                $"Unexpected macOS truncated path: {fmtMac}");
            var deepPlain = @"D:\Archive\VeryLongFolderNameOne\VeryLongFolderNameTwo\VeryLongFolderNameThree\FinalLeafFolder";
            var fmtPlain = DownloadOrganizer.FormatPathPreview(deepPlain, 56);
            Check(fmtPlain.Contains('…') && fmtPlain.EndsWith("FinalLeafFolder"),
                $"Plain deep path must keep leaf intact: {fmtPlain}");
            var hinted = DownloadOrganizer.InsertPathWrapHints(@"C:\A\B");
            Check(hinted == "C:\\\u200BA\\\u200BB" && DownloadOrganizer.InsertPathWrapHints("/a/b") == "/\u200Ba/\u200Bb",
                "InsertPathWrapHints must insert zero-width space only after path separators.");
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
