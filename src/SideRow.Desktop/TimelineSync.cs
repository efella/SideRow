using System.Diagnostics;

namespace SideRow.Desktop;

// One stream per authenticated epoch. Sequence numbers deduplicate all messages.
// Only the host advances Rev. User intents carry the last observed revision.
internal sealed record Frame(string Type, string Epoch = "", long Seq = 0, long Rev = 0,
    string Origin = "", string Hash = "", long Duration = 0, long Position = 0,
    bool Playing = false, double Rate = 1, long At = 0, long T0 = 0, long T1 = 0, int V = 1, bool Holding = false,
    string Action = "", long? Drift = null, string NextKey = "",
    string QuickFingerprint="",string ManifestId="",double Fps=0,string DisplayTitle="",string EpisodeToken="",
    string Target="",bool Override=false,int Offset=0,string Jpeg="",string Package="",string Available="",
    int Current=-1,int Percent=0,bool Binge=true,string FromId="",string Actor="",
    string Text="",bool Ping=false,string Sender="",
    string CheckId="",long ExpiresAt=0,bool Ready=false,string ReadyStates="",
    string Emoji="",string PlaylistOp="",string PlaylistPayload="",string Url="");

internal sealed class TimelineSync
{
    public const int MaxManualOffsetMs = 30000;
    public static int ClampManualOffsetMs(int ms) => Math.Clamp(ms, -MaxManualOffsetMs, MaxManualOffsetMs);
    public static bool ShouldShowOffsetControls(bool hostInGroup, bool isGroup, string matchKind, int offsetMs, bool manualExpanded) =>
        !hostInGroup && (isGroup || matchKind is "Compatible" or "Mismatch" || offsetMs != 0 ||
            (!isGroup && matchKind == "Exact Match" && manualExpanded));
    public static bool ShouldShowOffsetDisclosure(bool hostInGroup, bool isGroup, string matchKind, int offsetMs, bool manualExpanded) =>
        !hostInGroup && !isGroup && matchKind == "Exact Match" && offsetMs == 0 && !manualExpanded;

    public static long Now => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;
    private readonly Queue<(long rtt, double offset)> samples = new();
    public double Offset { get; private set; }
    public long Ping { get; private set; }
    public long HostNow => Now + (long)Offset;
    public void Observe(long t0, long t1, long t2, long t3)
    {
        var rtt = (t3-t0)-(t2-t1);
        if (t0 < 0 || t0 > t3 || t1 < 0 || t2 < t1 || rtt is < 0 or > 4000) return;
        samples.Enqueue((rtt, ((t1-t0)+(double)(t2-t3))/2));
        if (samples.Count > 8) samples.Dequeue();
        var best = samples.OrderBy(x => x.rtt).Take(3).ToArray();
        Offset = best.Average(x => x.offset);
        Ping = (long)best.Average(x => x.rtt);
    }

    public static long Project(Frame frame, long hostNow) =>
        frame.Position + (frame.Playing ? (long)(Math.Max(0, hostNow-frame.At) * frame.Rate) : 0);

    public static double Correction(long error, bool adjusting) =>
        Math.Abs(error) < (adjusting ? 80 : 200) ? 1 : error > 0 ? 1.03 : 0.97;
}
