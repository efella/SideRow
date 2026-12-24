using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Threading;

namespace SideRow.Desktop;

internal sealed class RoomPeer : IDisposable
{
    private readonly Process process;
    private readonly Channel<string> output = Channel.CreateBounded<string>(128);
    private bool disposed;
    private readonly Action<string, JsonElement> callback;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public RoomPeer(bool host, string code, string relay, bool local, AppPreferences prefs, Action<string, JsonElement> receive, bool overrideAutoPort = false)
    {
        callback = receive;
        string dir = Path.Combine(AppContext.BaseDirectory, "peer");
        var start = new ProcessStartInfo(Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node"))
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment.Remove("NODE_OPTIONS");
        start.Environment.Remove("NODE_PATH");
        start.Environment.Remove("NAPI_RS_NATIVE_LIBRARY_PATH");
        start.ArgumentList.Add("peer.cjs");
        process = Process.Start(start) ?? throw new IOException("Cannot start the room service.");
        _ = Pump();
        _ = WriteLoop();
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
        if (!disposed && !output.Writer.TryWrite(JsonSerializer.Serialize(message, Json)))
            Fail();
    }

    private async Task WriteLoop()
    {
        try
        {
            await foreach (var line in output.Reader.ReadAllAsync().ConfigureAwait(false))
                await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
        }
        catch (Exception) { Fail(); }
    }

    private async Task Pump()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is string line)
            {
                var msg = JsonSerializer.Deserialize<JsonElement>(line);
                var name = msg.GetProperty("event").GetString()!;
                var value = msg.GetProperty("value");
                await Dispatcher.UIThread.InvokeAsync(() => { if (!disposed) callback(name, value); });
            }
        }
        catch (Exception) { }
        finally { Fail(); }
    }

    private void Fail() => Dispatcher.UIThread.Post(() =>
    {
        if (!disposed) callback("error", JsonSerializer.SerializeToElement("Room service stopped. Please reconnect."));
    });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        output.Writer.TryComplete();
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1500);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }
}
