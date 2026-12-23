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
}
