using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Threading;

namespace SideRow.Desktop;

/// <summary>One room. Commands go to the engine as JSON; its events come back on the UI thread.</summary>
internal sealed class RoomPeer : IDisposable
{
    private readonly PeerEngine engine;
    // Large enough for several minutes of events, so it only fills up if the UI thread is stuck.
    private readonly Channel<(string Name, JsonElement Value)> events =
        Channel.CreateBounded<(string, JsonElement)>(new BoundedChannelOptions(4096) { SingleReader = true });
    private bool disposed;
    private readonly Action<string, JsonElement> callback;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public RoomPeer(bool host, string code, string relay, bool local, AppPreferences prefs, Action<string, JsonElement> receive, bool overrideAutoPort = false)
    {
        callback = receive;
        engine = new PeerEngine(Queue);
        _ = Pump();
        Send(new
        {
            op = "start",
            host,
            code,
            relay,
            local,
            prefs.AutoAllowRelayTransfers,
            name = prefs.DisplayName,
            prefs.Capacity,
            streams = prefs.UploadStreams,
            prefs.HostOnly,
            knockToJoin = prefs.DefaultKnockToJoin,
            timelineOnly = prefs.DefaultTimelineOnly,
            uploadLimitMbps = prefs.UploadLimitMbps,
            hostPort = overrideAutoPort ? 0 : prefs.HostUdpPort,
            portMapping = prefs.EnablePortMapping
        });
    }

    public void RenewInvite() => Send(new { op = "renewInvite" });
    public void RotateCode() => Send(new { op = "rotateCode" });
    public void SetSecurity(bool? roomLocked = null, bool? knockToJoin = null) =>
        Send(new { op = "security", roomLocked, knockToJoin });
    public void SetTimelineOnly(bool timelineOnly) =>
        Send(new { op = "timelineOnly", timelineOnly });
    public void SetUploadLimitMbps(int mbps) =>
        Send(new { op = "transfer", action = "limit", capMbps = UploadCapPresets.ClampMbps(mbps) });

    public void Send(object message)
    {
        if (!disposed && !engine.Send(JsonSerializer.SerializeToUtf8Bytes(message, Json))) Fail();
    }

    /// <summary>Runs on an engine thread. It only copies and queues, so the engine never waits for the UI.</summary>
    private void Queue(ReadOnlySpan<byte> json)
    {
        var message = JsonSerializer.Deserialize<JsonElement>(json);
        var name = message.GetProperty("event").GetString()!;
        if (name == "stopped" || !events.Writer.TryWrite((name, message.GetProperty("value")))) Fail();
    }

    private async Task Pump()
    {
        await foreach (var (name, value) in events.Reader.ReadAllAsync().ConfigureAwait(false))
            await Dispatcher.UIThread.InvokeAsync(() => { if (!disposed) callback(name, value); });
    }

    private void Fail() => Dispatcher.UIThread.Post(() =>
    {
        if (!disposed) callback("error", JsonSerializer.SerializeToElement(Localization.Loc.Instance["room.serviceStopped"]));
    });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        engine.Dispose();
        events.Writer.TryComplete();
    }
}
