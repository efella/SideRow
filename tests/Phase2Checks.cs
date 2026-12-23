using System.Globalization;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal static class Phase2Checks
{
    private static void Require(bool condition, string name)
    {
        if (!condition)
            throw new Exception("Phase2Checks failed: " + name);
    }

    internal static void Run()
    {
        CheckRoomChat();
        CheckReadyCheck();
        CheckSubtitleShare();
        CheckPreferencesAndOffset();
        CheckTransferCompanionsAndLocale();
    }

    private static void CheckRoomChat()
    {
        // Frame round-trip under V = 1 with additive chat fields.
        var sent = new Frame("chat", Epoch: "ep1", Seq: 7, Rev: 2, Origin: "guest",
            Hash: new string('a', 64), At: 1700000000000, Text: "Hello room", Ping: true, Sender: "Alice");
        var json = JsonSerializer.Serialize(sent, JsonSerializerOptions.Web);
        var decoded = JsonSerializer.Deserialize<Frame>(json, JsonSerializerOptions.Web);
        Require(decoded is { V: 1, Type: "chat", Text: "Hello room", Ping: true, Sender: "Alice", At: 1700000000000 },
            "chat frame JSON round-trip under Frame.V=1");

        // Unknown additive fields are safely ignored by older/newer readers.
        const string futureJson = """{"type":"chat","v":1,"epoch":"ep1","seq":8,"origin":"host","text":"Hi","futureField":123,"nested":{"x":true}}""";
        var futureDecoded = JsonSerializer.Deserialize<Frame>(futureJson, JsonSerializerOptions.Web);
        Require(futureDecoded is { V: 1, Type: "chat", Text: "Hi" },
            "unknown additive frame fields tolerated");

        // Control-char and newline trimming, empty rejection.
        Require(RoomChat.SanitizeText("  \r\n\t\0  ") == "", "empty/control-only rejected");
        Require(RoomChat.SanitizeText("hi\nthere\r\n\u0007\u202E!") == "hi there  !", "control chars stripped and newlines replaced");
        Require(RoomChat.SanitizeSender("  \u202EBob\0  ") == "Bob", "sender sanitized");

        // 240-char clamping including surrogate pair boundary.
        var overLong = new string('x', 260);
        Require(RoomChat.SanitizeText(overLong).Length == RoomChat.MaxMessageLength, "240-char clamp");
        var surrogateBoundary = new string('a', 239) + "😀";
        var clampedSurrogate = RoomChat.SanitizeText(surrogateBoundary);
        Require(clampedSurrogate.Length == 239, $"surrogate pair must not be split (got length {clampedSurrogate.Length})");

        // Rate limiter: 5 per 4 s window per peer, independent buckets.
        var limiter = new ChatRateLimiter();
        for (var i = 0; i < 5; i++)
            Require(limiter.TryConsume("peerA", 1000 + i * 200), $"peerA msg {i + 1} allowed");
        Require(!limiter.TryConsume("peerA", 2000), "peerA 6th msg blocked within 4s window");
        Require(limiter.TryConsume("peerB", 2000), "peerB independent bucket allowed");
        Require(!limiter.TryConsume("peerA", 4999), "peerA still blocked before oldest expires");
        Require(limiter.TryConsume("peerA", 5000), "peerA allowed again once oldest expires");

        // History cap (40) and overlay window (4 recent within 6s fade).
        var log = new RoomChatLog();
        for (var i = 1; i <= 50; i++)
            log.Add(new ChatMessage("p", "P", $"m{i}", false, i * 100L, i * 100L));
        Require(log.Count == 40 && log.Messages[0].Text == "m11" && log.Messages[^1].Text == "m50",
            "chat history capped at 40 newest messages");
        var overlayNow = log.RecentForOverlay(5500);
        Require(overlayNow.Length == 4 && overlayNow[0].Text == "m47" && overlayNow[^1].Text == "m50",
            "overlay returns at most 4 recent messages");
        var overlayAfterFade = log.RecentForOverlay(12000);
        Require(overlayAfterFade.Length == 0, "overlay fades out after 6s inactivity");
    }

    private static void CheckReadyCheck()
    {
        var tracker = new ReadyCheckTracker();
        Require(!tracker.Start("host", [], 1000, 1000), "cannot start ready check with 0 guests");
        Require(!tracker.Active, "stays inactive with 0 guests");

        // Start with 2 guests (host counts as ready -> 1/3 ready).
        Require(tracker.Start("host", ["g1", "g2"], 1000, 100_000, "chk1"), "start ready check");
        Require(tracker.Active && tracker.CheckId == "chk1" && tracker.ReadyCount == 1 && tracker.TotalCount == 3,
            "initial ready count is 1/3");

        // Wrong checkId ignored.
        Require(!tracker.RecordReply("wrong", "g1", true).Changed, "wrong checkId ignored");

        // Serialize / Parse states round-trip.
        var serialized = tracker.SerializeStates();
        var parsed = ReadyCheckTracker.ParseStates(serialized);
        Require(parsed["host"] == ReadyReplyState.Ready && parsed["g1"] == ReadyReplyState.Pending && parsed["g2"] == ReadyReplyState.Pending,
            "serialized states round-trip");

        // Guest Not yet -> Ready -> AllReady completion.
        var r1 = tracker.RecordReply("chk1", "g1", false);
        Require(r1.Changed && !r1.AllReady && tracker.GuestStates["g1"] == ReadyReplyState.NotYet, "g1 not yet");
        var r2 = tracker.RecordReply("chk1", "g1", true);
        Require(r2.Changed && !r2.AllReady && tracker.ReadyCount == 2, "g1 changed to ready (2/3)");
        var r3 = tracker.RecordReply("chk1", "g2", true);
        Require(r3.Changed && r3.AllReady && !tracker.Active, "all ready completes and resets");

        // Mid-check guest disconnect re-evaluates remaining guests as all-ready.
        Require(tracker.Start("host", ["g1", "g2"], 2000, 200_000, "chk2"), "restart ready check");
        tracker.RecordReply("chk2", "g1", true);
        var depart = tracker.RemoveGuest("g2");
        Require(depart.Changed && depart.AllReady && !depart.CancelledEmpty && !tracker.Active,
            "departing pending guest completes check when remaining are ready");

        // Last guest disconnect cancels cleanly.
        Require(tracker.Start("host", ["g1"], 3000, 300_000, "chk3"), "start single-guest check");
        var departLast = tracker.RemoveGuest("g1");
        Require(departLast.Changed && !departLast.AllReady && departLast.CancelledEmpty && !tracker.Active,
            "last guest disconnect cancels check");

        // 35s timeout expiry.
        Require(tracker.Start("host", ["g1"], 5000, 500_000, "chk4"), "start timeout check");
        Require(!tracker.CheckTimeout(5000 + ReadyCheckTracker.TimeoutMs - 1), "not timed out early");
        Require(tracker.CheckTimeout(5000 + ReadyCheckTracker.TimeoutMs) && !tracker.Active, "times out at 35s");

        // Cancel/reset on leave.
        Require(tracker.Start("host", ["g1"], 6000, 600_000, "chk5"), "start cancel check");
        tracker.Cancel();
        Require(!tracker.Active && tracker.GuestStates.Count == 0 && tracker.CheckId == "", "cancel clears state");
    }

    private static void CheckSubtitleShare()
    {
        foreach (var good in new[] { "movie.srt", "show.ASS", "clip.ssa", "web.vtt" })
            Require(SubtitleShare.IsAllowedExtension(good), $"allow {good}");
        foreach (var bad in new[] { "evil.exe", "movie.mkv", "run.bat", "script.sh", "noext", "sub.srt.exe" })
            Require(!SubtitleShare.IsAllowedExtension(bad), $"reject {bad}");

        Require(SubtitleShare.IsValidSize(1), "1 byte valid");
        Require(SubtitleShare.IsValidSize(SubtitleShare.MaxSubtitleBytes), "25 MiB valid");
        Require(!SubtitleShare.IsValidSize(0), "0 bytes rejected");
        Require(!SubtitleShare.IsValidSize(SubtitleShare.MaxSubtitleBytes + 1), "25 MiB + 1 rejected");

        foreach (var traversal in new[]
        {
            "../../evil.srt",
            "..\\evil.srt",
            "/etc/passwd.srt",
            "C:\\Windows\\evil.srt",
            "CON.srt",
            "nul.ass",
            "sub/nested.srt",
            "bad..name.srt",
            ".srt",
            ""
        })
        {
            Require(!SubtitleShare.TrySanitizeFileName(traversal, out _), $"reject unsafe name '{traversal}'");
        }

        Require(SubtitleShare.TrySanitizeFileName("Movie.en\u202E.srt", out var sanitized) && sanitized == "Movie.en.srt",
            $"strip bidi/control chars got '{sanitized}'");

        var tempRoot = Directory.CreateTempSubdirectory("wt-subshare-");
        try
        {
            Require(SubtitleShare.TryResolveDestinationPath(tempRoot.FullName, "Episode.tr.srt", out var dest),
                "resolve clean destination");
            var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(dest)!);
            Require(string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempRoot.FullName)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
                "destination strictly inside managed root");

            Require(!SubtitleShare.TryResolveDestinationPath(tempRoot.FullName, "../../escape.srt", out _),
                "traversal destination rejected");

            // Validate real file on disk.
            var validFile = Path.Combine(tempRoot.FullName, "ok.srt");
            File.WriteAllText(validFile, "1\n00:00:00,000 --> 00:00:01,000\nHi\n");
            Require(SubtitleShare.TryValidateFileForSend(validFile, out _), "valid disk subtitle passes send validation");
            Require(SubtitleShare.TryValidateReceivedFile(validFile, tempRoot.FullName, out _), "valid disk subtitle passes receive validation");

            var outsideDir = Directory.CreateTempSubdirectory("wt-subshare-out-");
            try
            {
                var outsideFile = Path.Combine(outsideDir.FullName, "outside.srt");
                File.WriteAllText(outsideFile, "1\n00:00:00,000 --> 00:00:01,000\nOut\n");
                Require(!SubtitleShare.TryValidateReceivedFile(outsideFile, tempRoot.FullName, out _),
                    "file outside managed root rejected");
            }
            finally { outsideDir.Delete(true); }

            var badExtFile = Path.Combine(tempRoot.FullName, "bad.exe");
            File.WriteAllBytes(badExtFile, [1, 2, 3]);
            Require(!SubtitleShare.TryValidateFileForSend(badExtFile, out _), "non-subtitle extension rejected for send");
        }
        finally
        {
            tempRoot.Delete(true);
        }
    }

    private static void CheckPreferencesAndOffset()
    {
        var dir = Directory.CreateTempSubdirectory("wt-phase2-prefs-");
        try
        {
            // Bare {"Version":1} preserves ShowRoomChatOverlay=true and Phase 1 / Phase 3 defaults.
            var barePath = Path.Combine(dir.FullName, "bare.json");
            File.WriteAllText(barePath, """{"Version":1}""");
            var bare = PreferencesStore.Load(barePath).Preferences;
            Require(bare.Version == 1 &&
                    bare.ShowRoomChatOverlay &&
                    bare.EqualizerPreset == "Off" &&
                    !bare.AutoCropBlackBars &&
                    bare.DiscordPresence == DiscordPresenceMode.ActivityOnly &&
                    bare.DiscordAllowInvites,
                "bare Version=1 JSON preserves Phase 2, Phase 1, and Phase 3 defaults");

            // Explicit false round-trip.
            var offPath = Path.Combine(dir.FullName, "chat-off.json");
            PreferencesStore.SaveAtomic(offPath, new AppPreferences { ShowRoomChatOverlay = false });
            var offLoaded = PreferencesStore.Load(offPath).Preferences;
            Require(offLoaded.Version == 1 && !offLoaded.ShowRoomChatOverlay, "ShowRoomChatOverlay=false round-trip");

            // Explicit true round-trip.
            var onPath = Path.Combine(dir.FullName, "chat-on.json");
            PreferencesStore.SaveAtomic(onPath, new AppPreferences { ShowRoomChatOverlay = true });
            var onLoaded = PreferencesStore.Load(onPath).Preferences;
            Require(onLoaded.Version == 1 && onLoaded.ShowRoomChatOverlay, "ShowRoomChatOverlay=true round-trip");
        }
        finally
        {
            dir.Delete(true);
        }

        // 1-on-1 offset clamping and visibility rules.
        Require(TimelineSync.ClampManualOffsetMs(-40_000) == -30_000, "clamp low offset");
        Require(TimelineSync.ClampManualOffsetMs(45_000) == 30_000, "clamp high offset");
        Require(TimelineSync.ClampManualOffsetMs(0) == 0, "zero offset unchanged");
        Require(TimelineSync.ClampManualOffsetMs(750) == 750, "valid offset unchanged");

        // 1-on-1 Exact Match collapsed at 0 ms -> disclosure shown, controls hidden.
        Require(TimelineSync.ShouldShowOffsetDisclosure(false, false, "Exact Match", 0, false), "disclosure visible on 1-on-1 exact match at 0ms");
        Require(!TimelineSync.ShouldShowOffsetControls(false, false, "Exact Match", 0, false), "controls collapsed on 1-on-1 exact match at 0ms");

        // 1-on-1 Exact Match expanded -> controls shown, disclosure hidden.
        Require(!TimelineSync.ShouldShowOffsetDisclosure(false, false, "Exact Match", 0, true), "disclosure hidden when expanded");
        Require(TimelineSync.ShouldShowOffsetControls(false, false, "Exact Match", 0, true), "controls visible when expanded");

        // 1-on-1 Exact Match non-zero offset -> controls shown even if not expanded.
        Require(!TimelineSync.ShouldShowOffsetDisclosure(false, false, "Exact Match", 200, false), "disclosure hidden when offset != 0");
        Require(TimelineSync.ShouldShowOffsetControls(false, false, "Exact Match", 200, false), "controls visible when offset != 0");

        // Host in group -> both hidden.
        Require(!TimelineSync.ShouldShowOffsetDisclosure(true, true, "Exact Match", 0, true), "host in group hides disclosure");
        Require(!TimelineSync.ShouldShowOffsetControls(true, true, "Compatible", 200, true), "host in group hides controls");
    }

    private static void CheckTransferCompanionsAndLocale()
    {
        var tempDir = Directory.CreateTempSubdirectory("wt-companions-");
        var prevCulture = CultureInfo.CurrentCulture;
        var prevUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var seasonDir = Directory.CreateDirectory(Path.Combine(tempDir.FullName, "Show Season 2")).FullName;
            var ep1 = Path.Combine(seasonDir, "Show.S02E01.mkv");
            File.WriteAllBytes(ep1, [1, 2, 3, 4]);
            var nestedSubs = Directory.CreateDirectory(Path.Combine(seasonDir, "Subs", "Show.S02E01")).FullName;

            string[] exts = [".srt", ".ass", ".vtt"];
            var createdSubs = new List<string>();
            for (var i = 1; i <= 40; i++)
            {
                var ext = exts[i % exts.Length];
                var name = i switch
                {
                    1 => $"Show.S02E01.1.İngilizce{ext}",
                    2 => $"Show.S02E01.2.tur{ext}",
                    3 => $"Show.S02E01.3.eng{ext}",
                    _ => $"Show.S02E01.{i}.sub{ext}"
                };
                var p = Path.Combine(nestedSubs, name);
                File.WriteAllText(p, "1\n00:00:00,000 --> 00:00:01,000\nLine\n");
                createdSubs.Add(p);
            }

            // Add ignored .sub/.idx, a 0-byte .srt, and reference a missing path.
            File.WriteAllBytes(Path.Combine(nestedSubs, "Show.S02E01.sub"), [0, 1]);
            File.WriteAllBytes(Path.Combine(nestedSubs, "Show.S02E01.idx"), [0, 1]);
            var emptySub = Path.Combine(nestedSubs, "Show.S02E01.empty.srt");
            File.WriteAllBytes(emptySub, []);
            var missingSub = Path.Combine(nestedSubs, "Show.S02E01.missing.srt");

            var discovered = Sidecar.Find(ep1).Select(s => s.Path).ToArray();
            Require(discovered.All(p => SubtitleShare.IsAllowedExtension(p)), "Sidecar.Find excludes .sub/.idx");
            Require(discovered.Length >= 40, $"Expected >=40 discovered sidecars, got {discovered.Length}");

            var withExtras = discovered.Append(missingSub).ToArray();
            var selected = TransferCompanions.SelectForVideo(withExtras, [], ["tr", "en"], []);
            Require(selected.Length == TransferCompanions.MaxCompanionsPerVideo,
                $"SelectForVideo caps at 32 (got {selected.Length})");
            Require(!selected.Contains(emptySub, StringComparer.OrdinalIgnoreCase), "0-byte subtitle dropped");
            Require(!selected.Contains(missingSub, StringComparer.OrdinalIgnoreCase), "missing subtitle dropped");
            Require(selected.Any(p => p.EndsWith(".tur.ass", StringComparison.OrdinalIgnoreCase) || p.Contains(".tur.", StringComparison.OrdinalIgnoreCase)),
                "preferred Turkish subtitle preserved");
            Require(selected.Any(p => p.Contains(".eng.", StringComparison.OrdinalIgnoreCase)),
                "preferred English subtitle preserved");

            // Season-wide cap: 40 episodes x 32 companions = 1280 > 1024 - 40.
            var perEpisode = Enumerable.Range(0, 40)
                .Select(e => Enumerable.Range(0, 32).Select(s => $"ep{e}_sub{s}.srt").ToArray())
                .ToArray();
            var cappedSeason = TransferCompanions.CapSeasonCompanions(perEpisode, startIndex: 0);
            var totalFiles = cappedSeason.Length + cappedSeason.Sum(a => a.Length);
            Require(totalFiles <= TransferCompanions.MaxSeasonFiles,
                $"CapSeasonCompanions keeps total files <= 1024 (got {totalFiles})");
            Require(cappedSeason[0].Length >= cappedSeason[^1].Length, "start episode retains priority budget");

            // Turkish (tr-TR) locale invariance check.
            var tr = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentCulture = tr;
            CultureInfo.CurrentUICulture = tr;

            var parsed = Episode.Parse(Path.Combine(seasonDir, "Istanbul.S02E01.1080p.WEB-DL.mkv"));
            Require(parsed.Season == 2 && parsed.Number == 1 && parsed.Token == "S02E01",
                $"Episode.Parse invariant under tr-TR (got {parsed.Token})");

            var seasons = SeasonScanner.DiscoverSeasons(ep1);
            Require(seasons.Length >= 1 && seasons[0].SeasonNumber == 2,
                $"SeasonScanner invariant under tr-TR (got {seasons.Length})");

            var shareNames = TransferCompanions.BuildShareNames([ep1, Path.Combine(nestedSubs, "Show.S02E01.2.tur.vtt"), Path.Combine(nestedSubs, "Show.S02E01.3.eng.srt")]);
            Require(shareNames.Length == 3 && shareNames[1].Contains(".1.tr", StringComparison.Ordinal) && shareNames[2].Contains(".2.en", StringComparison.Ordinal),
                $"BuildShareNames invariant under tr-TR: {string.Join(", ", shareNames)}");

            var sidecarDesc = Sidecar.Describe("Show.S02E01.TUR.SDH.SRT");
            Require(sidecarDesc.Language == "tr" && sidecarDesc.Sdh, "Sidecar.Describe invariant under tr-TR");

            Require(SubtitleShare.TrySanitizeFileName("ISTANBUL.İngilizce.S02E01.SRT", out var san) && san.EndsWith(".SRT", StringComparison.Ordinal),
                $"SubtitleShare.TrySanitizeFileName under tr-TR got '{san}'");

            // Large 64-bit episode sizes (>1 GiB, >2 GiB, >4 GiB, total >20 GiB).
            const long GiB = 1024L * 1024 * 1024;
            long[] bigSizes =
            [
                (long)(1.05 * GiB),
                (long)(1.50 * GiB),
                2 * GiB + 12345,
                (long)(2.50 * GiB),
                3 * GiB + 54321,
                (long)(3.75 * GiB),
                4 * GiB + 99999,
                (long)(4.50 * GiB),
            ];
            var bigSel = EpisodeSelection.From(bigSizes, Enumerable.Range(0, 8));
            Require(bigSel.CanSend && bigSel.Indices.Length == 8 && bigSel.Bytes == bigSizes.Sum() && bigSel.Bytes > 20 * GiB,
                $"EpisodeSelection 64-bit sum exact (got {bigSel.Bytes})");
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUiCulture;
            tempDir.Delete(true);
        }
    }
}
