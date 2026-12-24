namespace SideRow.Desktop;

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
