using System.Text.Json;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

internal static class PassAChecks
{
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception("PassAChecks failed: " + name);
    }

    internal static void Run()
    {
        CheckShortCodeAndJoinDetection();
        CheckDialogueBoostEqSaveRestore();
        CheckTimelineOnlySyncGating();
        CheckRoomDefaultsAndUploadCap();
        CheckTelemetryUploadCapRow();
        CheckUiPolishLocaleKeys();
        CheckTurkishTerminology();
    }

    private static void CheckShortCodeAndJoinDetection()
    {
        Require(DiscordInviteCodec.TryNormalizeShortCode("7k9m-p2x4-q8vz", out var formatted, out var raw), "lowercase short code");
        Require(formatted == "7K9M-P2X4-Q8VZ" && raw == "7K9MP2X4Q8VZ", "normalized format and raw");

        Require(DiscordInviteCodec.TryNormalizeShortCode("iloo abcd efgh", out var norm2, out var raw2), "I/L/O and space normalization");
        Require(norm2 == "1100-ABCD-EFGH" && raw2 == "1100ABCDEFGH", $"expected 1100-ABCD-EFGH, got {norm2}");

        Require(!DiscordInviteCodec.IsShortCode("7K9M-P2X4-Q8V"), "too short rejected");
        Require(!DiscordInviteCodec.IsShortCode("7K9M-P2X4-Q8VZ-9"), "too long rejected");
        Require(!DiscordInviteCodec.IsShortCode("UUUU-UUUU-UUUU"), "excluded Crockford char U rejected");

        // Auto-detection accepts both 12-char short code and SR1- direct code
        Require(DiscordInviteCodec.IsSupportedJoinCode("7k9m-p2x4-q8vz"), "join accepts short code");
        Require(DiscordInviteCodec.IsSupportedJoinCode("SR1-testcode"), "join accepts SR1- direct code");
        Require(!DiscordInviteCodec.IsSupportedJoinCode("random-invalid"), "join rejects garbage");
    }

    private static void CheckDialogueBoostEqSaveRestore()
    {
        Require(AudioDialogueBoost.Bands.Length == 10, "10-band Dialogue Boost EQ curve");
        Require(AudioDialogueBoost.PreampDb < 0f, "safe negative preamp headroom");
        Require(AudioDialogueBoost.Bands[0] < 0f && AudioDialogueBoost.Bands[1] < 0f, "sub-bass attenuated");
        Require(AudioDialogueBoost.Bands[4] > 0f && AudioDialogueBoost.Bands[5] > 0f && AudioDialogueBoost.Bands[6] > 0f, "speech presence boosted");

        var initialBands = new float[] { 2f, 1.5f, 0f, -1f, 0f, 1f, 2f, 3f, 2f, 1f };
        var state = new DialogueBoostState(false, "Custom", []);
        var on = AudioDialogueBoost.Enable(state, "Custom", initialBands);
        Require(on.Enabled && on.SavedPresetName == "Custom" && on.SavedCustomBands.SequenceEqual(initialBands), "saved custom EQ on enable");

        var off = AudioDialogueBoost.Disable(on);
        Require(!off.Enabled && off.SavedPresetName == "Custom" && off.SavedCustomBands.SequenceEqual(initialBands), "restored custom EQ on disable");

        var prefs = new AppPreferences
        {
            DialogueBoostEnabled = true,
            EqualizerPreset = "Custom",
            CustomEqualizerBands = initialBands
        };
        var dir = Directory.CreateTempSubdirectory("sr-passa-eq-");
        try
        {
            var path = Path.Combine(dir.FullName, "prefs.json");
            PreferencesStore.SaveAtomic(path, prefs);
            var loaded = PreferencesStore.Load(path).Preferences;
            Require(loaded.DialogueBoostEnabled && loaded.EqualizerPreset == "Custom" && loaded.CustomEqualizerBands.SequenceEqual(initialBands),
                "DialogueBoostEnabled persists separately from custom EQ bands");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static void CheckTimelineOnlySyncGating()
    {
        Require(TimelineOnlySyncPolicy.ShouldRequireHashMatch(false), "standard mode requires hash match");
        Require(!TimelineOnlySyncPolicy.ShouldRequireHashMatch(true), "timeline-only skips hash match");
        Require(TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(true), "timeline-only ignores remote URL overwrites");
        Require(!TimelineOnlySyncPolicy.ShouldIgnoreRemoteUrl(false), "standard mode follows remote URLs");
        Require(TimelineOnlySyncPolicy.ShouldSuppressAutoTransfersAndMatchPrompts(true), "timeline-only suppresses auto transfers");
        Require(!TimelineOnlySyncPolicy.IsReadyToSync(false, true, 90000, 90000, standardReady: false), "standard respects mismatch");
        Require(TimelineOnlySyncPolicy.IsReadyToSync(true, true, 90000, 91000, standardReady: false), "timeline-only syncs once durations exist");
        Require(!TimelineOnlySyncPolicy.IsReadyToSync(true, false, 90000, 90000, standardReady: true), "timeline-only requires local media loaded");
    }

    private static void CheckRoomDefaultsAndUploadCap()
    {
        Require(UploadCapPresets.ClampMbps(0) == 0, "0 = Unlimited");
        Require(UploadCapPresets.ClampMbps(-5) == 0, "negative clamps to 0");
        Require(UploadCapPresets.ClampMbps(25) == 25, "25 Mbps preset");
        Require(UploadCapPresets.ClampMbps(2500) == 1000, "upper bound 1000 Mbps");
        Require(UploadCapPresets.PresetIndex(0) == 0 && UploadCapPresets.PresetIndex(25) == 1 &&
                UploadCapPresets.PresetIndex(10) == 2 && UploadCapPresets.PresetIndex(5) == 3 &&
                UploadCapPresets.PresetIndex(42) == 4, "upload cap preset indices");

        var fresh = new AppPreferences();
        Require(!fresh.DefaultKnockToJoin && !fresh.DefaultTimelineOnly, "fresh room checkboxes default unchecked");

        var dir = Directory.CreateTempSubdirectory("sr-passa-defaults-");
        try
        {
            var path = Path.Combine(dir.FullName, "prefs.json");
            var updated = fresh with
            {
                DefaultKnockToJoin = true,
                DefaultTimelineOnly = true,
                UploadLimitMbps = 25,
                ShowFloatingReactions = false,
            };
            PreferencesStore.SaveAtomic(path, updated);
            var loaded = PreferencesStore.Load(path).Preferences;
            Require(loaded.DefaultKnockToJoin && loaded.DefaultTimelineOnly && loaded.UploadLimitMbps == 25 && !loaded.ShowFloatingReactions,
                "DefaultKnockToJoin, DefaultTimelineOnly, and Pass A prefs round-trip");

            var legacyPath = Path.Combine(dir.FullName, "legacy-prefs.json");
            File.WriteAllText(legacyPath, """{"Version":1,"KnockToJoin":true,"RoomPresets":[{"Id":"x","Name":"Old"}]}""");
            var legacyLoaded = PreferencesStore.Load(legacyPath);
            Require(!legacyLoaded.RecoveredFromCorruption && !legacyLoaded.Preferences.DefaultKnockToJoin && !legacyLoaded.Preferences.DefaultTimelineOnly,
                "legacy RoomPresets/KnockToJoin JSON loads cleanly with both defaults unchecked");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static void CheckTelemetryUploadCapRow()
    {
        var baseSnap = new TelemetrySnapshot(true, "Direct", 2, 20, 5, 1.0, 0, false, 0, false, 0, false, "H.264", "AAC", 1920, 1080, 24, "Off");
        Require(TelemetryHudFormatter.Format(baseSnap).Length == 8, "unlimited cap keeps 8 telemetry rows");

        var cappedSnap = baseSnap with { UploadLimitMbps = 25 };
        var rows = TelemetryHudFormatter.Format(cappedSnap);
        Require(rows.Length == 9 && rows[8].LabelKey == "hud.uploadCap" && rows[8].Value == "25 Mbps", "active cap shown in telemetry HUD");
    }

    private static void CheckUiPolishLocaleKeys()
    {
        var catalogs = Loc.LoadAllEmbeddedCatalogs();
        string[] requiredKeys =
        [
            "room.watchTogether",
            "room.inviteWatermark",
            "room.knockToJoin",
            "room.timelineOnly",
            "room.timelineOnlyTooltip",
        ];
        string[] orphanedPresetKeys =
        [
            "room.presets",
            "room.presetsPlaceholder",
            "room.savePreset",
            "room.deletePreset",
            "room.presetNamePlaceholder",
            "room.presetSaved",
            "room.presetApplied",
            "room.presetDeleted",
        ];
        foreach (var (code, (_, strings)) in catalogs)
        {
            foreach (var key in requiredKeys)
                Require(strings.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val), $"{code} missing required key '{key}'");
            foreach (var key in orphanedPresetKeys)
                Require(!strings.ContainsKey(key), $"{code} still contains orphaned preset key '{key}'");
        }
        Require(catalogs["en"].Strings["room.watchTogether"] == "Watch Together", "en Watch Together label");
        Require(catalogs["tr"].Strings["room.watchTogether"] == "Birlikte İzle", "tr Birlikte İzle label");
    }

    private static void CheckTurkishTerminology()
    {
        var catalogs = Loc.LoadAllEmbeddedCatalogs();
        var tr = catalogs["tr"].Strings;
        foreach (var (k, v) in tr)
        {
            Require(!v.Contains("ev sahibi", StringComparison.OrdinalIgnoreCase), $"tr.json key '{k}' must use 'oda sahibi' instead of 'ev sahibi'");
        }
    }
}
