namespace SideRow.Desktop;

internal static class V1UpgradesChecks
{
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception("V1UpgradesChecks failed: " + name);
    }

    internal static void Run()
    {
        CheckPlaylistManager();
        CheckReactions();
        CheckTelemetryFormatter();
        CheckPreferencesRoundTrip();
    }

    private static void CheckPlaylistManager()
    {
        var state = new PlaylistSyncState(0, -1, []);
        Require(RoomPlaylistManager.CanMutate(inRoom: false, isHost: false, hostOnly: true), "local playlist always mutable");
        Require(RoomPlaylistManager.CanMutate(inRoom: true, isHost: true, hostOnly: true), "host can mutate hostOnly playlist");
        Require(!RoomPlaylistManager.CanMutate(inRoom: true, isHost: false, hostOnly: true), "guest blocked when hostOnly");
        Require(RoomPlaylistManager.CanMutate(inRoom: true, isHost: false, hostOnly: false), "guest allowed when open");

        var a = new PlaylistItemMeta("id1", "Movie A.mkv", 5400000, new string('a', 64), 1000);
        var b = new PlaylistItemMeta("id2", "Episode S01E01.mp4", 1800000, new string('b', 64), 2000);
        var c = new PlaylistItemMeta("id3", "Clip C.mov", 300000, new string('c', 64), 3000);

        state = RoomPlaylistManager.AddItems(state, [a, b, c]);
        Require(state.Revision == 1 && state.Items.Length == 3 && state.ActiveIndex == -1, "add 3 mixed-media items");

        state = RoomPlaylistManager.SetActive(state, 1);
        Require(state.ActiveIndex == 1, "set active index 1");

        // Move active item (1 -> 0)
        state = RoomPlaylistManager.Move(state, 1, 0);
        Require(state.Items[0].Id == "id2" && state.Items[1].Id == "id1" && state.ActiveIndex == 0, "move adjusts active index down");

        // Move item across active (2 -> 0)
        state = RoomPlaylistManager.Move(state, 2, 0);
        Require(state.Items[0].Id == "id3" && state.ActiveIndex == 1, "move shifts active index up");

        // Remove item before active
        state = RoomPlaylistManager.RemoveAt(state, 0);
        Require(state.Items.Length == 2 && state.Items[0].Id == "id2" && state.ActiveIndex == 0, "remove adjusts active index");

        // Round-trip JSON
        var json = RoomPlaylistManager.Serialize(state);
        var roundTrip = RoomPlaylistManager.Deserialize(json);
        Require(roundTrip != null && roundTrip.Revision == state.Revision &&
                roundTrip.ActiveIndex == state.ActiveIndex &&
                roundTrip.Items.Length == 2 &&
                roundTrip.Items[0].FileHash == new string('B', 64), "playlist JSON round-trip");

        // Sanitize rejects invalid hash & strips bidi/control chars
        var bad = RoomPlaylistManager.SanitizeItem(new PlaylistItemMeta("x", "Bad\u202EName\0", -5, "not-a-hash", -10));
        Require(bad.FileHash == "" && bad.DurationMs == 0 && bad.Size == 0 && bad.Title == "BadName", "sanitize item fields");
    }

    private static void CheckReactions()
    {
        Require(RoomReactions.AllowedEmojis.Length == 6, "6 allowed reaction emojis");
        foreach (var emoji in RoomReactions.AllowedEmojis)
            Require(RoomReactions.IsAllowedEmoji(emoji), $"allow {emoji}");
        Require(!RoomReactions.IsAllowedEmoji("🚀") && !RoomReactions.IsAllowedEmoji(""), "reject unknown emoji");

        var limiter = new ReactionRateLimiter(3, 2000);
        Require(limiter.TryConsume("peer1", 1000), "reaction 1 allowed");
        Require(limiter.TryConsume("peer1", 1200), "reaction 2 allowed");
        Require(limiter.TryConsume("peer1", 1400), "reaction 3 allowed");
        Require(!limiter.TryConsume("peer1", 1600), "reaction 4 rate-limited");
        Require(limiter.TryConsume("peer2", 1600), "peer2 independent bucket");
        Require(!limiter.TryConsume("peer1", 2999), "still blocked before 2s expires");
        Require(limiter.TryConsume("peer1", 3000), "allowed after 2s window");
    }

    private static void CheckTelemetryFormatter()
    {
        var rows = TelemetryHudFormatter.Format(new TelemetrySnapshot(
            Connected: true,
            ConnectionPath: "Direct",
            PeerCount: 3,
            RttMs: 28,
            DriftMs: -42,
            CatchUpRate: 0.97,
            ManualOffsetMs: 150,
            TransferActive: true,
            TransferPercent: 64.5,
            EarlyStartActive: true,
            EarlyBufferSeconds: 22,
            EarlyRangeBlocked: false,
            VideoCodec: "H.264",
            AudioCodec: "AAC",
            Width: 1920,
            Height: 1080,
            Fps: 23.976,
            AutoCropState: "Auto"));

        Require(rows.Length == 8, "8 telemetry rows");
        Require(rows[0].Value == "Direct P2P · 3 peers", $"path row got '{rows[0].Value}'");
        Require(rows[1].Value == "28 ms", $"rtt row got '{rows[1].Value}'");
        Require(rows[2].Value == "-42 ms (0.97x)", $"drift row got '{rows[2].Value}'");
        Require(rows[3].Value == "+150 ms", $"offset row got '{rows[3].Value}'");
        Require(rows[4].Value.Contains("64.5%", StringComparison.Ordinal) && rows[4].Value.Contains("active", StringComparison.Ordinal), "early buffer row");
        Require(rows[5].Value.Contains("1920×1080", StringComparison.Ordinal), "resolution row");
        Require(rows[6].Value == "H.264 / AAC", "codecs row");
        Require(rows[7].Value == "Auto", "crop row");
    }

    private static void CheckPreferencesRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory("sr-v1-prefs-");
        try
        {
            var path = Path.Combine(dir.FullName, "prefs.json");
            var saved = new AppPreferences
            {
                ShowFloatingReactions = false,
                PrefetchNextQueueItem = true,
                UiLanguage = "tr"
            };
            PreferencesStore.SaveAtomic(path, saved);
            var loaded = PreferencesStore.Load(path).Preferences;
            Require(!loaded.ShowFloatingReactions && loaded.PrefetchNextQueueItem && loaded.UiLanguage == "tr",
                "v1 prefs round-trip");

            var bare = Path.Combine(dir.FullName, "bare.json");
            File.WriteAllText(bare, """{"Version":1}""");
            var defaults = PreferencesStore.Load(bare).Preferences;
            Require(defaults.ShowFloatingReactions && !defaults.PrefetchNextQueueItem && defaults.UiLanguage == "system",
                "v1 defaults preserved");
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
