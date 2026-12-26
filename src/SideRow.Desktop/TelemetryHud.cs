using System.Globalization;

namespace SideRow.Desktop;

internal sealed record TelemetrySnapshot(
    bool Connected,
    string ConnectionPath,
    int PeerCount,
    long RttMs,
    long? DriftMs,
    double CatchUpRate,
    int ManualOffsetMs,
    bool TransferActive,
    double TransferPercent,
    bool EarlyStartActive,
    double EarlyBufferSeconds,
    bool EarlyRangeBlocked,
    string VideoCodec,
    string AudioCodec,
    int Width,
    int Height,
    double Fps,
    string AutoCropState,
    int UploadLimitMbps = 0);

internal readonly record struct TelemetryRow(string LabelKey, string Value);

internal static class TelemetryHudFormatter
{
    public static TelemetryRow[] Format(TelemetrySnapshot s)
    {
        var inv = CultureInfo.InvariantCulture;
        var pathValue = !s.Connected
            ? T("hud.offline")
            : s.ConnectionPath;

        var peersValue = s.Connected ? T("hud.people", ("count", Math.Max(1, s.PeerCount))) : "1";
        var rttValue = s.Connected ? $"{s.RttMs.ToString(inv)} ms" : "—";
        var driftValue = s.Connected && s.DriftMs is long d ? $"{d.ToString("+0;-0;0", inv)} ms" : "—";
        var rateValue = $"{s.CatchUpRate.ToString("0.00", inv)}x";
        var offsetValue = $"{s.ManualOffsetMs.ToString("+0;-0;0", inv)} ms";

        var bufferValue = s.EarlyStartActive
            ? $"{s.TransferPercent.ToString("0.0", inv)}% · {s.EarlyBufferSeconds.ToString("0", inv)} s ({(T(s.EarlyRangeBlocked ? "room.waiting" : "app.on"))})"
            : s.TransferActive
                ? $"{s.TransferPercent.ToString("0.0", inv)}%"
                : "100%";

        var resolutionValue = s.Width > 0 && s.Height > 0
            ? $"{s.Width.ToString(inv)}×{s.Height.ToString(inv)}{(s.Fps > 0 ? $" @ {s.Fps.ToString("0.###", inv)} fps" : "")}"
            : "—";

        var vCodec = string.IsNullOrWhiteSpace(s.VideoCodec) ? "—" : s.VideoCodec;
        var aCodec = string.IsNullOrWhiteSpace(s.AudioCodec) ? "—" : s.AudioCodec;
        var codecsValue = $"{vCodec} / {aCodec}";
        var cropValue = string.IsNullOrWhiteSpace(s.AutoCropState) ? T("app.off") : s.AutoCropState;

        var rows = new List<TelemetryRow>(9)
        {
            new("hud.path", $"{pathValue} · {peersValue}"),
            new("hud.rtt", rttValue),
            new("hud.drift", $"{driftValue} ({rateValue})"),
            new("hud.offset", offsetValue),
            new("hud.buffer", bufferValue),
            new("hud.video", resolutionValue),
            new("hud.codecs", codecsValue),
            new("hud.crop", cropValue),
        };
        if (s.UploadLimitMbps > 0)
            rows.Add(new("hud.uploadCap", $"{s.UploadLimitMbps.ToString(inv)} Mbps"));
        return rows.ToArray();
    }
}
