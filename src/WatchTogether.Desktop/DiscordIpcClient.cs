using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace WatchTogether.Desktop;

internal sealed class DiscordIpcClient : IAsyncDisposable
{
    private sealed record OutboundFrame(DiscordIpcOpcode Opcode, byte[] Payload);

    private static readonly int[] BackoffSeconds = [5, 10, 20, 30];
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(3);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string applicationId;
    private readonly Func<CancellationToken, Task<Stream?>> connectTransport;
    private readonly object stateLock = new();

    private CancellationTokenSource? runCts;
    private Task? runTask;
    private Channel<OutboundFrame>? outbound;
    private Stream? activeStream;
    private bool isConnected;
    private bool disposed;
    private bool inviteSubscriptions;
    private bool appliedSubscriptions;
    private string? desiredActivityJson;
    private long nonceCounter;

    public event Action<string>? ActivityJoinReceived;
    public event Action<string, string>? ActivityJoinRequestReceived;
    public event Action? Connected;
    public event Action? Disconnected;

    public bool IsConnected
    {
        get { lock (stateLock) return isConnected; }
    }

    public DiscordIpcClient(
        string applicationId,
        Func<CancellationToken, Task<Stream?>>? connectTransport = null)
    {
        this.applicationId = applicationId;
        this.connectTransport = connectTransport ?? ConnectLocalIpcAsync;
    }

    public void Start()
    {
        lock (stateLock)
        {
            if (disposed || runTask != null)
                return;

            runCts = new CancellationTokenSource();
            var ct = runCts.Token;
            runTask = Task.Run(() => RunLoopAsync(ct), ct);
        }
    }

    public void SetActivity(JsonNode? activityNode)
    {
        var json = activityNode?.ToJsonString();
        Channel<OutboundFrame>? channel;
        bool connected;
        lock (stateLock)
        {
            if (disposed) return;
            desiredActivityJson = json;
            channel = outbound;
            connected = isConnected;
        }

        if (connected && channel != null)
            EnqueueFrame(channel, BuildSetActivityPayload(json));
    }

    public void SetInviteSubscriptions(bool enabled)
    {
        Channel<OutboundFrame>? channel;
        bool shouldToggle;
        lock (stateLock)
        {
            if (disposed) return;
            inviteSubscriptions = enabled;
            channel = outbound;
            shouldToggle = isConnected && appliedSubscriptions != enabled;
            if (shouldToggle)
                appliedSubscriptions = enabled;
        }

        if (shouldToggle && channel != null)
        {
            EnqueueSubscriptionCommand(channel, enabled, "ACTIVITY_JOIN");
            EnqueueSubscriptionCommand(channel, enabled, "ACTIVITY_JOIN_REQUEST");
        }
    }

    public void SendActivityJoinInvite(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return;

        Channel<OutboundFrame>? channel;
        bool connected;
        lock (stateLock)
        {
            if (disposed) return;
            channel = outbound;
            connected = isConnected;
        }

        if (connected && channel != null)
        {
            var payload = new JsonObject
            {
                ["cmd"] = "SEND_ACTIVITY_JOIN_INVITE",
                ["args"] = new JsonObject { ["user_id"] = userId },
                ["nonce"] = NextNonce()
            };
            EnqueueFrame(channel, payload);
        }
    }

    public void CloseActivityRequest(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return;

        Channel<OutboundFrame>? channel;
        bool connected;
        lock (stateLock)
        {
            if (disposed) return;
            channel = outbound;
            connected = isConnected;
        }

        if (connected && channel != null)
        {
            var payload = new JsonObject
            {
                ["cmd"] = "CLOSE_ACTIVITY_REQUEST",
                ["args"] = new JsonObject { ["user_id"] = userId },
                ["nonce"] = NextNonce()
            };
            EnqueueFrame(channel, payload);
        }
    }

    public async Task StopAsync(TimeSpan? gracefulTimeout = null)
    {
        CancellationTokenSource? cts;
        Task? loop;
        Stream? stream;
        bool wasConnected;

        lock (stateLock)
        {
            if (disposed) return;
            disposed = true;
            cts = runCts;
            loop = runTask;
            stream = activeStream;
            wasConnected = isConnected;
            isConnected = false;
            appliedSubscriptions = false;
            desiredActivityJson = null;
            outbound?.Writer.TryComplete();
        }

        if (wasConnected && stream != null)
        {
            var timeout = gracefulTimeout ?? TimeSpan.FromMilliseconds(350);
            try
            {
                using var shutdownCts = new CancellationTokenSource(timeout);
                var clearBytes = Utf8NoBom.GetBytes(BuildSetActivityPayload(null).ToJsonString());
                await DiscordIpcFrame.WriteAsync(stream, DiscordIpcOpcode.Frame, clearBytes, shutdownCts.Token)
                    .ConfigureAwait(false);
                var closeBytes = Utf8NoBom.GetBytes("{}");
                await DiscordIpcFrame.WriteAsync(stream, DiscordIpcOpcode.Close, closeBytes, shutdownCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort clear on exit.
            }
        }

        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { stream?.Dispose(); } catch (Exception) { }

        if (loop != null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync() =>
        await StopAsync().ConfigureAwait(false);

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var backoffIndex = 0;
        while (!ct.IsCancellationRequested)
        {
            Stream? stream = null;
            var didConnect = false;
            try
            {
                stream = await connectTransport(ct).ConfigureAwait(false);
                if (stream != null)
                {
                    didConnect = await RunSessionAsync(stream, ct).ConfigureAwait(false);
                    if (didConnect)
                        backoffIndex = 0;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Swallow transport/protocol errors and retry with backoff.
            }
            finally
            {
                CleanupSession(stream, didConnect);
            }

            if (ct.IsCancellationRequested)
                break;

            var delay = TimeSpan.FromSeconds(BackoffSeconds[Math.Min(backoffIndex, BackoffSeconds.Length - 1)]);
            backoffIndex = Math.Min(backoffIndex + 1, BackoffSeconds.Length - 1);
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> RunSessionAsync(Stream stream, CancellationToken ct)
    {
        using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            handshakeCts.CancelAfter(HandshakeTimeout);
            var handshake = new JsonObject
            {
                ["v"] = 1,
                ["client_id"] = applicationId
            };
            var handshakeBytes = Utf8NoBom.GetBytes(handshake.ToJsonString());
            await DiscordIpcFrame.WriteAsync(stream, DiscordIpcOpcode.Handshake, handshakeBytes, handshakeCts.Token)
                .ConfigureAwait(false);

            var ready = false;
            while (!ready)
            {
                var reply = await DiscordIpcFrame.ReadAsync(stream, handshakeCts.Token).ConfigureAwait(false);
                if (reply == null || reply.Value.Opcode == DiscordIpcOpcode.Close)
                    return false;

                if (reply.Value.Opcode == DiscordIpcOpcode.Ping)
                {
                    await DiscordIpcFrame.WriteAsync(stream, DiscordIpcOpcode.Pong, reply.Value.Payload, handshakeCts.Token)
                        .ConfigureAwait(false);
                    continue;
                }

                if (reply.Value.Opcode != DiscordIpcOpcode.Frame)
                    continue;

                if (IsReadyDispatch(reply.Value.Payload))
                    ready = true;
            }
        }

        var channel = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        string? initialActivity;
        bool wantSubscriptions;
        lock (stateLock)
        {
            if (disposed || ct.IsCancellationRequested)
                return false;
            activeStream = stream;
            outbound = channel;
            isConnected = true;
            wantSubscriptions = inviteSubscriptions;
            appliedSubscriptions = wantSubscriptions;
            initialActivity = desiredActivityJson;
        }

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writerTask = Task.Run(() => WriteLoopAsync(stream, channel.Reader, sessionCts.Token), CancellationToken.None);

        try
        {
            if (wantSubscriptions)
            {
                EnqueueSubscriptionCommand(channel, true, "ACTIVITY_JOIN");
                EnqueueSubscriptionCommand(channel, true, "ACTIVITY_JOIN_REQUEST");
            }

            if (initialActivity != null)
                EnqueueFrame(channel, BuildSetActivityPayload(initialActivity));

            Connected?.Invoke();

            while (!sessionCts.IsCancellationRequested)
            {
                var msg = await DiscordIpcFrame.ReadAsync(stream, sessionCts.Token).ConfigureAwait(false);
                if (msg == null || msg.Value.Opcode == DiscordIpcOpcode.Close)
                    break;

                switch (msg.Value.Opcode)
                {
                    case DiscordIpcOpcode.Ping:
                        channel.Writer.TryWrite(new OutboundFrame(DiscordIpcOpcode.Pong, msg.Value.Payload));
                        break;
                    case DiscordIpcOpcode.Frame:
                        HandleInboundFrame(msg.Value.Payload);
                        break;
                }
            }
        }
        finally
        {
            channel.Writer.TryComplete();
            try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
            try { await writerTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch (Exception) { }
        }

        return true;
    }

    private void CleanupSession(Stream? stream, bool raiseDisconnect)
    {
        bool shouldRaise;
        lock (stateLock)
        {
            shouldRaise = isConnected || raiseDisconnect;
            if (ReferenceEquals(activeStream, stream))
                activeStream = null;
            outbound?.Writer.TryComplete();
            outbound = null;
            isConnected = false;
            appliedSubscriptions = false;
        }

        try { stream?.Dispose(); } catch (Exception) { }

        if (shouldRaise)
        {
            try { Disconnected?.Invoke(); } catch (Exception) { }
        }
    }

    private static async Task WriteLoopAsync(Stream stream, ChannelReader<OutboundFrame> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await DiscordIpcFrame.WriteAsync(stream, frame.Opcode, frame.Payload, ct).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Reader loop will observe EOF/error and tear down the session.
        }
    }

    private void HandleInboundFrame(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (!root.TryGetProperty("evt", out var evtEl) || evtEl.ValueKind != JsonValueKind.String)
                return;

            var evt = evtEl.GetString();
            if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object)
                return;

            if (evt == "ACTIVITY_JOIN")
            {
                if (dataEl.TryGetProperty("secret", out var secretEl) && secretEl.ValueKind == JsonValueKind.String)
                {
                    var secret = secretEl.GetString();
                    if (!string.IsNullOrEmpty(secret))
                        ActivityJoinReceived?.Invoke(secret);
                }
            }
            else if (evt == "ACTIVITY_JOIN_REQUEST")
            {
                if (dataEl.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object &&
                    userEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    var userId = idEl.GetString() ?? "";
                    if (userId.Length == 0)
                        return;

                    var globalName = userEl.TryGetProperty("global_name", out var globalEl) && globalEl.ValueKind == JsonValueKind.String
                        ? globalEl.GetString()
                        : null;
                    var username = userEl.TryGetProperty("username", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;
                    var display = !string.IsNullOrWhiteSpace(globalName)
                        ? globalName!
                        : (!string.IsNullOrWhiteSpace(username) ? username! : "Discord user");

                    ActivityJoinRequestReceived?.Invoke(userId, display);
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed inbound frames without dropping valid state.
        }
    }

    private static bool IsReadyDispatch(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var cmd = root.TryGetProperty("cmd", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String
                ? cmdEl.GetString()
                : null;
            var evt = root.TryGetProperty("evt", out var evtEl) && evtEl.ValueKind == JsonValueKind.String
                ? evtEl.GetString()
                : null;

            return cmd == "DISPATCH" && evt == "READY";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private JsonObject BuildSetActivityPayload(string? activityJson)
    {
        var args = new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["activity"] = activityJson != null ? JsonNode.Parse(activityJson) : null
        };
        return new JsonObject
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = args,
            ["nonce"] = NextNonce()
        };
    }

    private void EnqueueSubscriptionCommand(Channel<OutboundFrame> channel, bool subscribe, string evt)
    {
        var payload = new JsonObject
        {
            ["cmd"] = subscribe ? "SUBSCRIBE" : "UNSUBSCRIBE",
            ["args"] = new JsonObject(),
            ["evt"] = evt,
            ["nonce"] = NextNonce()
        };
        EnqueueFrame(channel, payload);
    }

    private static void EnqueueFrame(Channel<OutboundFrame> channel, JsonObject payload)
    {
        var bytes = Utf8NoBom.GetBytes(payload.ToJsonString());
        channel.Writer.TryWrite(new OutboundFrame(DiscordIpcOpcode.Frame, bytes));
    }

    private string NextNonce() =>
        $"{Environment.ProcessId}-{Interlocked.Increment(ref nonceCounter)}";

    private static async Task<Stream?> ConnectLocalIpcAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            for (var i = 0; i <= 9; i++)
            {
                ct.ThrowIfCancellationRequested();
                NamedPipeClientStream? pipe = null;
                try
                {
                    pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                    await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, ct).ConfigureAwait(false);
                    return pipe;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    pipe?.Dispose();
                    throw;
                }
                catch (Exception)
                {
                    pipe?.Dispose();
                }
            }
            return null;
        }

        string[] candidates =
        [
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "",
            Environment.GetEnvironmentVariable("TMPDIR") ?? "",
            Environment.GetEnvironmentVariable("TMP") ?? "",
            Environment.GetEnvironmentVariable("TEMP") ?? "",
            "/tmp"
        ];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawDir in candidates)
        {
            if (string.IsNullOrWhiteSpace(rawDir))
                continue;
            var dir = rawDir.TrimEnd('/');
            if (dir.Length == 0) dir = "/";
            if (!seen.Add(dir) || !Directory.Exists(dir))
                continue;

            for (var i = 0; i <= 9; i++)
            {
                ct.ThrowIfCancellationRequested();
                var socketPath = Path.Combine(dir, $"discord-ipc-{i}");
                if (!Path.Exists(socketPath))
                    continue;

                Socket? socket = null;
                try
                {
                    socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(ConnectTimeout);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeoutCts.Token)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    socket?.Dispose();
                    throw;
                }
                catch (Exception)
                {
                    socket?.Dispose();
                }
            }
        }

        return null;
    }
}
