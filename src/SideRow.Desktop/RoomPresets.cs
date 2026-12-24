using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal sealed record RoomPreset(
    string Id,
    string Name,
    bool HostOnly = false,
    bool KnockToJoin = true,
    bool TimelineOnly = false,
    int UploadLimitMbps = 0,
    bool ShowFloatingReactions = true);

internal static class UploadCapPresets
{
    public const int Unlimited = 0;
    public const int VoiceSafe = 25;
    public const int Medium = 10;
    public const int Low = 5;
    public const int MinCustom = 1;
    public const int MaxCustom = 1000;

    public static int[] StandardValues { get; } = [Unlimited, VoiceSafe, Medium, Low];

    public static int ClampMbps(int value) =>
        value <= 0 ? Unlimited : Math.Clamp(value, MinCustom, MaxCustom);

    public static bool IsStandardPreset(int mbps) =>
        mbps is Unlimited or VoiceSafe or Medium or Low;

    public static int PresetIndex(int mbps) => mbps switch
    {
        Unlimited => 0,
        VoiceSafe => 1,
        Medium => 2,
        Low => 3,
        _ => 4
    };

    public static int ValueForPresetIndex(int index, int fallbackCustom = VoiceSafe) => index switch
    {
        0 => Unlimited,
        1 => VoiceSafe,
        2 => Medium,
        3 => Low,
        _ => ClampMbps(fallbackCustom <= 0 ? VoiceSafe : fallbackCustom)
    };

    public static string FormatShort(int mbps) => mbps <= 0 ? "Unlimited" : $"{mbps} Mbps";
}

internal static class TimelineOnlySyncPolicy
{
    public static bool ShouldRequireHashMatch(bool timelineOnly) => !timelineOnly;

    public static bool ShouldIgnoreRemoteUrl(bool timelineOnly) => timelineOnly;

    public static bool ShouldSuppressAutoTransfersAndMatchPrompts(bool timelineOnly) => timelineOnly;

    public static bool IsReadyToSync(
        bool timelineOnly,
        bool loaded,
        long localDurationMs,
        long remoteDurationMs,
        bool standardReady)
    {
        if (!timelineOnly) return standardReady;
        return loaded && localDurationMs > 0 && remoteDurationMs > 0;
    }
}

internal readonly record struct DialogueBoostState(
    bool Enabled,
    string SavedPresetName,
    float[] SavedCustomBands);

internal static class AudioDialogueBoost
{
    // Tuned for speech clarity during voice calls without clipping:
    // attenuates sub-bass/explosion rumble (31–125 Hz), keeps warmth, boosts 1–4 kHz presence.
    public const float PreampDb = -2.0f;
    public static readonly float[] Bands = [-6.0f, -4.5f, -2.5f, 0.5f, 3.5f, 4.5f, 3.0f, 0.5f, -1.0f, -2.0f];

    public static DialogueBoostState Enable(DialogueBoostState current, string activePresetName, float[]? activeCustomBands)
    {
        if (current.Enabled) return current;
        var savedPreset = string.IsNullOrWhiteSpace(activePresetName) ? "Off" : activePresetName.Trim();
        var savedBands = activeCustomBands is { Length: > 0 }
            ? activeCustomBands.Take(10).Select(v => float.IsFinite(v) ? Math.Clamp(v, -20f, 20f) : 0f).ToArray()
            : [];
        return new DialogueBoostState(true, savedPreset, savedBands);
    }

    public static DialogueBoostState Disable(DialogueBoostState current) =>
        current with { Enabled = false };
}

internal static class RoomPresetStore
{
    public const int MaxPresets = 32;
    public const int MaxNameLength = 48;
    private static readonly Regex ControlChars = new(@"[\p{Cc}\p{Cf}]", RegexOptions.Compiled);

    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var clean = ControlChars.Replace(name, "").Trim();
        return clean.Length > MaxNameLength ? clean[..MaxNameLength].Trim() : clean;
    }

    public static RoomPreset? Sanitize(RoomPreset? preset)
    {
        if (preset == null) return null;
        var name = SanitizeName(preset.Name);
        if (name.Length == 0) return null;
        var id = string.IsNullOrWhiteSpace(preset.Id)
            ? Guid.NewGuid().ToString("N")[..12]
            : Regex.Replace(preset.Id.Trim(), @"[^A-Za-z0-9_-]", "");
        if (id.Length == 0) id = Guid.NewGuid().ToString("N")[..12];
        if (id.Length > 32) id = id[..32];
        return preset with
        {
            Id = id,
            Name = name,
            UploadLimitMbps = UploadCapPresets.ClampMbps(preset.UploadLimitMbps),
        };
    }

    public static RoomPreset[] SanitizeAll(RoomPreset[]? presets)
    {
        if (presets == null || presets.Length == 0) return [];
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<RoomPreset>(Math.Min(presets.Length, MaxPresets));
        foreach (var raw in presets)
        {
            if (result.Count >= MaxPresets) break;
            var clean = Sanitize(raw);
            if (clean == null) continue;
            if (!seenIds.Add(clean.Id))
                clean = clean with { Id = Guid.NewGuid().ToString("N")[..12] };
            result.Add(clean);
        }
        return result.ToArray();
    }

    public static RoomPreset[] Upsert(RoomPreset[]? existing, RoomPreset candidate)
    {
        var list = SanitizeAll(existing).ToList();
        var clean = Sanitize(candidate);
        if (clean == null) return list.ToArray();
        var idx = list.FindIndex(p => p.Id == clean.Id || string.Equals(p.Name, clean.Name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            list[idx] = clean with { Id = list[idx].Id };
        else if (list.Count < MaxPresets)
            list.Add(clean);
        else
            list[^1] = clean;
        return list.ToArray();
    }

    public static RoomPreset[] Delete(RoomPreset[]? existing, string? id)
    {
        if (string.IsNullOrEmpty(id)) return SanitizeAll(existing);
        return SanitizeAll(existing).Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).ToArray();
    }
}
