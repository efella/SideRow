using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SideRow.Desktop;

internal static class DiscordChecks
{
    private static void Require(bool condition, string name)
    {
        if (!condition)
            throw new Exception("DiscordChecks failed: " + name);
    }

    private sealed class FragmentedReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = data.Length - position;
            if (remaining <= 0) return 0;
            var take = Math.Min(Math.Min(count, maxChunkSize), remaining);
            Array.Copy(data, position, buffer, offset, take);
            position += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var remaining = data.Length - position;
            if (remaining <= 0) return ValueTask.FromResult(0);
            var take = Math.Min(Math.Min(buffer.Length, maxChunkSize), remaining);
            data.AsSpan(position, take).CopyTo(buffer.Span);
            position += take;
            return ValueTask.FromResult(take);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DuplexStream(Stream readFrom, Stream writeTo) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writeTo.Flush();
        public override Task FlushAsync(CancellationToken ct) => writeTo.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => readFrom.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => readFrom.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => writeTo.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => writeTo.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                readFrom.Dispose();
                writeTo.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static string EncodeFullInvite(string roomHex, string keyHex, long expiresMs, string? relay = null, string[]? addrs = null)
    {
        var obj = new JsonObject
        {
            ["room"] = roomHex,
            ["key"] = keyHex,
            ["expires"] = expiresMs,
            ["addrs"] = new JsonArray((addrs ?? []).Select(a => (JsonNode?)a).ToArray()),
            ["hint"] = relay
        };
        if (!string.IsNullOrEmpty(relay))
            obj["relay"] = relay;
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(obj.ToJsonString()))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return "SR1-" + b64;
    }

    internal static async Task Run()
    {
        await CheckIpcFraming();
        await CheckIpcClientLifecycle();
        CheckConfig();
        CheckTitleFormatting();
        CheckPayloadMatrix();
        CheckInviteCodec();
        CheckRateLimiter();
        CheckPreferencesRoundTrip();
    }

    private static async Task CheckIpcFraming()
    {
        var opcodes = new[]
        {
            DiscordIpcOpcode.Handshake,
            DiscordIpcOpcode.Frame,
            DiscordIpcOpcode.Close,
            DiscordIpcOpcode.Ping,
            DiscordIpcOpcode.Pong
        };

        var streamBytes = new MemoryStream();
        foreach (var op in opcodes)
        {
            var json = $"{{\"op\":{(int)op},\"msg\":\"hello-{op}\"}}";
            await DiscordIpcFrame.WriteAsync(streamBytes, op, Encoding.UTF8.GetBytes(json), CancellationToken.None);
        }

        // Fragmented 1-byte reads.
        using (var frag1 = new FragmentedReadStream(streamBytes.ToArray(), 1))
        {
            foreach (var op in opcodes)
            {
                var decoded = await DiscordIpcFrame.ReadAsync(frag1, CancellationToken.None);
                Require(decoded is not null, $"decoded frame for {op}");
                Require(decoded!.Value.Opcode == op, $"opcode round-trip {op}");
                var expected = $"{{\"op\":{(int)op},\"msg\":\"hello-{op}\"}}";
                Require(Encoding.UTF8.GetString(decoded.Value.Payload) == expected, $"payload round-trip {op}");
            }
            Require(await DiscordIpcFrame.ReadAsync(frag1, CancellationToken.None) is null, "clean EOF after frames");
        }

        // Fragmented 3-byte reads.
        using (var frag3 = new FragmentedReadStream(streamBytes.ToArray(), 3))
        {
            var first = await DiscordIpcFrame.ReadAsync(frag3, CancellationToken.None);
            Require(first is { Opcode: DiscordIpcOpcode.Handshake }, "3-byte fragmented header/payload");
        }

        // Reject negative length.
        var negHeader = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(negHeader.AsSpan(0, 4), (int)DiscordIpcOpcode.Frame);
        BinaryPrimitives.WriteInt32LittleEndian(negHeader.AsSpan(4, 4), -1);
        var negRejected = false;
        try { await DiscordIpcFrame.ReadAsync(new MemoryStream(negHeader), CancellationToken.None); }
        catch (InvalidDataException) { negRejected = true; }
        Require(negRejected, "reject negative IPC frame length");

        // Reject > 1 MiB length.
        var hugeHeader = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(hugeHeader.AsSpan(0, 4), (int)DiscordIpcOpcode.Frame);
        BinaryPrimitives.WriteInt32LittleEndian(hugeHeader.AsSpan(4, 4), DiscordIpcFrame.MaxPayloadBytes + 1);
        var hugeRejected = false;
        try { await DiscordIpcFrame.ReadAsync(new MemoryStream(hugeHeader), CancellationToken.None); }
        catch (InvalidDataException) { hugeRejected = true; }
        Require(hugeRejected, "reject oversized (>1 MiB) IPC frame length");

        // Reject encoding > 1 MiB.
        var encodeRejected = false;
        try { DiscordIpcFrame.Encode(DiscordIpcOpcode.Frame, new byte[DiscordIpcFrame.MaxPayloadBytes + 1]); }
        catch (ArgumentOutOfRangeException) { encodeRejected = true; }
        Require(encodeRejected, "reject encoding >1 MiB payload");
    }

    private static async Task CheckIpcClientLifecycle()
    {
        using var c2s = new AnonymousPipeServerStream(PipeDirection.In);
        using var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
        var clientRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.GetClientHandleAsString());
        var clientWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.GetClientHandleAsString());
        var clientStream = new DuplexStream(clientRead, clientWrite);

        var joinedSecret = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinReq = new TaskCompletionSource<(string Id, string Name)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var used = 0;
        var client = new DiscordIpcClient(
            DiscordPresenceConfig.DefaultApplicationId,
            _ => Task.FromResult<Stream?>(Interlocked.Exchange(ref used, 1) == 0 ? clientStream : null));

        client.Connected += () => connected.TrySetResult(true);
        client.ActivityJoinReceived += s => joinedSecret.TrySetResult(s);
        client.ActivityJoinRequestReceived += (id, name) => joinReq.TrySetResult((id, name));
        client.SetInviteSubscriptions(true);
        client.SetActivity(new JsonObject { ["type"] = 3, ["details"] = "Dune (2021)", ["state"] = "Watching solo" });
        client.Start();

        // Expect HANDSHAKE
        var hs = await DiscordIpcFrame.ReadAsync(c2s, CancellationToken.None);
        Require(hs is { Opcode: DiscordIpcOpcode.Handshake }, "client sent handshake");
        var hsJson = JsonDocument.Parse(hs!.Value.Payload).RootElement;
        Require(hsJson.GetProperty("v").GetInt32() == 1, "handshake version 1");
        Require(hsJson.GetProperty("client_id").GetString() == DiscordPresenceConfig.DefaultApplicationId, "handshake client_id");

        // Send READY
        var readyBytes = Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"READY","data":{}}""");
        await DiscordIpcFrame.WriteAsync(s2c, DiscordIpcOpcode.Frame, readyBytes, CancellationToken.None);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Verify SUBSCRIBE x2 and SET_ACTIVITY with pid & nonce
        var sawSubJoin = false;
        var sawSubReq = false;
        var sawSetActivity = false;
        for (var i = 0; i < 3; i++)
        {
            var f = await DiscordIpcFrame.ReadAsync(c2s, CancellationToken.None);
            Require(f is { Opcode: DiscordIpcOpcode.Frame }, "outbound frame");
            using var doc = JsonDocument.Parse(f!.Value.Payload);
            var root = doc.RootElement;
            Require(!string.IsNullOrEmpty(root.GetProperty("nonce").GetString()), "frame includes nonce");
            var cmd = root.GetProperty("cmd").GetString();
            if (cmd == "SUBSCRIBE" && root.GetProperty("evt").GetString() == "ACTIVITY_JOIN") sawSubJoin = true;
            if (cmd == "SUBSCRIBE" && root.GetProperty("evt").GetString() == "ACTIVITY_JOIN_REQUEST") sawSubReq = true;
            if (cmd == "SET_ACTIVITY")
            {
                Require(root.GetProperty("args").GetProperty("pid").GetInt32() == Environment.ProcessId, "SET_ACTIVITY pid");
                sawSetActivity = true;
            }
        }
        Require(sawSubJoin && sawSubReq && sawSetActivity, "subscribed and sent initial activity");

        // Send PING and verify PONG echoes payload
        var pingPayload = Encoding.UTF8.GetBytes("ping-token-42");
        await DiscordIpcFrame.WriteAsync(s2c, DiscordIpcOpcode.Ping, pingPayload, CancellationToken.None);
        var pong = await DiscordIpcFrame.ReadAsync(c2s, CancellationToken.None);
        Require(pong is { Opcode: DiscordIpcOpcode.Pong } && pong.Value.Payload.SequenceEqual(pingPayload), "PING -> PONG echo");

        // Send ACTIVITY_JOIN and ACTIVITY_JOIN_REQUEST
        await DiscordIpcFrame.WriteAsync(
            s2c,
            DiscordIpcOpcode.Frame,
            Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"ACTIVITY_JOIN","data":{"secret":"SR1-testsecret"}}"""),
            CancellationToken.None);
        Require(await joinedSecret.Task.WaitAsync(TimeSpan.FromSeconds(3)) == "SR1-testsecret", "ACTIVITY_JOIN event");

        await DiscordIpcFrame.WriteAsync(
            s2c,
            DiscordIpcOpcode.Frame,
            Encoding.UTF8.GetBytes("""{"cmd":"DISPATCH","evt":"ACTIVITY_JOIN_REQUEST","data":{"user":{"id":"12345","global_name":"Alice","username":"alice_u"}}}"""),
            CancellationToken.None);
        var req = await joinReq.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Require(req.Id == "12345" && req.Name == "Alice", "ACTIVITY_JOIN_REQUEST event prefers global_name");

        // StopAsync sends SET_ACTIVITY(null) then CLOSE
        await client.StopAsync(TimeSpan.FromSeconds(1));
        var clearFrame = await DiscordIpcFrame.ReadAsync(c2s, CancellationToken.None);
        Require(clearFrame is { Opcode: DiscordIpcOpcode.Frame }, "clear frame on stop");
        using (var clearDoc = JsonDocument.Parse(clearFrame!.Value.Payload))
        {
            Require(clearDoc.RootElement.GetProperty("cmd").GetString() == "SET_ACTIVITY", "clear cmd SET_ACTIVITY");
            Require(clearDoc.RootElement.GetProperty("args").GetProperty("activity").ValueKind == JsonValueKind.Null, "clear activity null");
        }
        var closeFrame = await DiscordIpcFrame.ReadAsync(c2s, CancellationToken.None);
        Require(closeFrame is { Opcode: DiscordIpcOpcode.Close }, "CLOSE frame on stop");
    }

    private static void CheckConfig()
    {
        Require(DiscordPresenceConfig.DefaultApplicationId == "1584933238798024748", "default app id");
        Require(DiscordPresenceConfig.ResolveApplicationId(_ => null) == "1584933238798024748", "unset env uses default");
        Require(DiscordPresenceConfig.ResolveApplicationId(_ => "") is null, "empty env disables");
        Require(DiscordPresenceConfig.ResolveApplicationId(_ => "   ") is null, "whitespace env disables");
        Require(DiscordPresenceConfig.ResolveApplicationId(_ => " 999888 ") == "999888", "custom env override");
    }

    private static void CheckTitleFormatting()
    {
        var dune = DiscordMediaFormatter.FormatMedia("Dune.2021.1080p.BluRay.x265-SPARKS.mkv");
        Require(!dune.IsSeries && dune.Title == "Dune (2021)", $"dune got '{dune.Title}'");

        var duneParen = DiscordMediaFormatter.FormatMedia("Dune (2021) (1080p) (FLAC) (Dual Audio) [ABC123].mkv");
        Require(!duneParen.IsSeries && duneParen.Title == "Dune (2021)", $"duneParen got '{duneParen.Title}'");

        var tv = DiscordMediaFormatter.FormatMedia("[Group] My.Show.S01E02E03.The.Pilot.WEB-DL-NTb.mkv");
        Require(tv.IsSeries && tv.Title == "My Show" && tv.EpisodeTag == "S01E02E03" && tv.EpisodeTitle == "The Pilot",
            $"tv got series='{tv.Title}' tag='{tv.EpisodeTag}' ep='{tv.EpisodeTitle}'");

        var folder = DiscordMediaFormatter.FormatMedia(Path.Combine("Show", "Season 2", "E03.mkv"));
        Require(folder.IsSeries && folder.Title == "Show" && folder.EpisodeTag == "S02E03" && folder.EpisodeTitle == "",
            $"folder got series='{folder.Title}' tag='{folder.EpisodeTag}' ep='{folder.EpisodeTitle}'");

        var anime = DiscordMediaFormatter.FormatMedia("[SubsPlease] Frieren - 05 (1080p) [A1B2C3D4].mkv");
        Require(anime.IsSeries && anime.Title == "Frieren" && anime.EpisodeTag == "E05",
            $"anime got series='{anime.Title}' tag='{anime.EpisodeTag}'");

        var extraTags = DiscordMediaFormatter.FormatMedia("Blade.Runner.2049.AMZN.HLG.DoVi.IMAX.Hybrid.Remastered.Opus.7.1-YIFY.mkv");
        Require(!extraTags.IsSeries && extraTags.Title == "Blade Runner (2049)", $"extraTags got '{extraTags.Title}'");

        Require(DiscordMediaFormatter.ClampField("A", "Watching a video") == "Watching a video", "1-char fallback");
        var longText = new string('X', 200);
        var clamped = DiscordMediaFormatter.ClampField(longText, "Fallback");
        Require(clamped.Length == 128 && clamped.EndsWith("…", StringComparison.Ordinal), "128-char ellipsis truncation");
    }

    private static void RequireNoNullProperties(JsonNode node, string path)
    {
        if (node is JsonObject obj)
        {
            foreach (var (k, v) in obj)
            {
                Require(v is not null, $"null JSON property at {path}.{k}");
                RequireNoNullProperties(v!, $"{path}.{k}");
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                Require(arr[i] is not null, $"null JSON element at {path}[{i}]");
                RequireNoNullProperties(arr[i]!, $"{path}[{i}]");
            }
        }
    }

    private static void CheckPayloadMatrix()
    {
        var roomHex = new string('a', 64);
        var keyHex = new string('b', 64);
        var nowMs = 1_750_000_000_000L;
        var expiresMs = nowMs + 600_000L;
        var fullInvite = EncodeFullInvite(roomHex, keyHex, expiresMs);
        var compact = DiscordInviteCodec.TryCompact(fullInvite, local: false);
        Require(compact.CompactCode is { Length: 96 }, "compact SR1 invite ready for payload tests");

        // Off clears activity
        var off = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Off, true, "Secret.Movie.2024.mkv", true, false, false, false,
            10_000, 120_000, 1.0, false, false, "", 1, 8, false, null, 0, nowMs));
        Require(off is null, "Off returns null");

        // ActivityOnly leaks zero filename/series/episode text & distinguishes series vs movie
        var secretPath = Path.Combine("VerySecretShow", "Season 3", "[SubsPlease] VerySecretShow.S03E09.TopSecretTitle.1080p.mkv");
        foreach (var (hasMedia, inRoom, playing, paused) in new[]
        {
            (true, false, true, false),
            (true, true, true, false),
            (true, true, false, true),
            (false, true, false, false),
            (false, false, false, false)
        })
        {
            var act = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
                DiscordPresenceMode.ActivityOnly, hasMedia, secretPath, playing, paused, false, false,
                30_000, 120_000, 1.0, inRoom, false, roomHex, 2, 8, false, null, 0, nowMs,
                EpisodeIndex: hasMedia ? 9 : null, EpisodeCount: hasMedia ? 12 : null,
                SeasonNumber: hasMedia ? 3 : null, SeasonCount: hasMedia ? 4 : null))!;
            var jsonObj = act.ToJsonObject();
            RequireNoNullProperties(jsonObj, "activityOnly");
            var json = jsonObj.ToJsonString();
            Require(!json.Contains("VerySecret", StringComparison.OrdinalIgnoreCase) &&
                    !json.Contains("TopSecret", StringComparison.OrdinalIgnoreCase),
                "ActivityOnly zero title leak");
            Require(act.LargeImage == "app_logo" && act.LargeText == "SideRow", "ActivityOnly large asset");
        }

        // ActivityOnly series count variations
        var hiddenMulti = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.ActivityOnly, true, secretPath, true, false, false, false,
            30_000, 120_000, 1.0, false, false, "", 1, 8, false, null, 0, nowMs,
            EpisodeIndex: 2, EpisodeCount: 12, SeasonNumber: 1, SeasonCount: 3))!;
        Require(hiddenMulti.Details == "Watching a series" && hiddenMulti.State == "Season 1 of 3 · Episode 2 of 12",
            $"hiddenMulti got '{hiddenMulti.Details}' / '{hiddenMulti.State}'");

        var hiddenSingleSeason = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.ActivityOnly, true, secretPath, true, false, false, false,
            30_000, 120_000, 1.0, false, false, "", 1, 8, false, null, 0, nowMs,
            EpisodeIndex: 2, EpisodeCount: 12, SeasonNumber: 1, SeasonCount: 1))!;
        Require(hiddenSingleSeason.Details == "Watching a series" && hiddenSingleSeason.State == "Season 1 · Episode 2 of 12",
            $"hiddenSingleSeason got '{hiddenSingleSeason.State}'");

        var hiddenEpOnly = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.ActivityOnly, true, "[SubsPlease] SecretAnime - 05 (1080p).mkv", false, true, false, false,
            30_000, 120_000, 1.0, false, false, "", 1, 8, false, null, 0, nowMs,
            EpisodeIndex: 5, EpisodeCount: 24, SeasonNumber: null, SeasonCount: null))!;
        Require(hiddenEpOnly.Details == "Watching a series" && hiddenEpOnly.State == "Paused · Episode 5 of 24",
            $"hiddenEpOnly got '{hiddenEpOnly.State}'");

        var hiddenStandalone = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.ActivityOnly, true, secretPath, true, false, false, false,
            30_000, 120_000, 1.0, true, false, roomHex, 2, 8, false, null, 0, nowMs))!;
        Require(hiddenStandalone.Details == "Watching a series" && hiddenStandalone.State == "S03E09 · Watching together",
            $"hiddenStandalone got '{hiddenStandalone.State}'");

        var hiddenMovie = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.ActivityOnly, true, "Secret.Movie.2024.mkv", true, false, false, false,
            30_000, 120_000, 1.0, false, false, "", 1, 8, false, null, 0, nowMs))!;
        Require(hiddenMovie.Details == "Watching a movie" && hiddenMovie.State == "Playing",
            $"hiddenMovie got '{hiddenMovie.Details}' / '{hiddenMovie.State}'");

        // Full playing movie solo -> type 3, no instance, no secrets, zero nulls
        var rate2 = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "Dune.2021.1080p.BluRay.x265-SPARKS.mkv", true, false, false, false,
            60_000, 180_000, 2.0, false, false, "", 1, 8, false, null, 0, nowMs))!;
        Require(rate2.Type == 3 && !rate2.Instance, "type 3 and no instance without invite");
        Require(rate2.Details == "Dune (2021)" && rate2.State == "Watching solo", "movie solo labels");
        Require(rate2.StartUnix == (nowMs / 1000L) - 30 && rate2.EndUnix == (nowMs / 1000L) + 60, "rate-scaled timestamps");
        Require(rate2.SmallImage == "play" && rate2.JoinSecret == null && rate2.PartyId == null, "solo small/no-party/no-secret");
        RequireNoNullProperties(rate2.ToJsonObject(), "solo");

        // Full playing series with host invite -> type 0, instance: true, party, secrets.join, zero nulls
        var series = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "[Group] My.Show.S01E02.Pilot.WEB-DL-NTb.mkv", true, false, false, false,
            10_000, 120_000, 1.5, true, true, roomHex, 2, 8, true, compact.CompactCode, expiresMs, nowMs))!;
        Require(series.Type == 0 && series.Instance, "type 0 and instance=true when secrets.join attached");
        Require(series.JoinSecret == compact.CompactCode, "secrets.join attached");
        Require(series.Details == "My Show" && series.State == "S01E02 · Pilot", "series playing labels");
        Require(series.SmallImage == "play" && series.SmallText == "1.5×", "series rate small_text");
        Require(series.PartyId is { Length: 32 } && !series.PartyId.Contains(keyHex, StringComparison.OrdinalIgnoreCase) &&
                series.PartyId != roomHex[..32], "hashed party id without key");
        Require(series.PartyCurrent == 2 && series.PartyMax == 8, "party size");
        var hostJson = series.ToJsonObject();
        RequireNoNullProperties(hostJson, "hostInvite");
        Require(hostJson["instance"]!.GetValue<bool>() && hostJson["type"]!.GetValue<int>() == 0 &&
                hostJson["party"] is JsonObject && hostJson["secrets"]!["join"]!.GetValue<string>() == compact.CompactCode,
            "host SET_ACTIVITY JSON contains instance, type 0, party, secrets.join");

        // Full series with season & episode counts
        var fullMulti = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "[Group] My.Show.S01E02.Pilot.WEB-DL-NTb.mkv", true, false, false, false,
            10_000, 120_000, 1.0, true, false, roomHex, 2, 8, true, compact.CompactCode, expiresMs, nowMs,
            EpisodeIndex: 2, EpisodeCount: 12, SeasonNumber: 1, SeasonCount: 3))!;
        Require(fullMulti.Type == 3 && !fullMulti.Instance && fullMulti.JoinSecret == null, "guest never publishes join secret");
        Require(fullMulti.State == "S1/3 · E2/12 · Pilot", $"fullMulti got '{fullMulti.State}'");
        RequireNoNullProperties(fullMulti.ToJsonObject(), "guest");

        var fullEpOnly = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "[Group] My.Show.S01E02.Pilot.WEB-DL-NTb.mkv", false, true, false, false,
            10_000, 120_000, 1.0, true, false, roomHex, 2, 8, false, null, 0, nowMs,
            EpisodeIndex: 2, EpisodeCount: 12, SeasonNumber: 1, SeasonCount: 1))!;
        Require(fullEpOnly.State == "Paused · S01E02 (2/12) · Pilot", $"fullEpOnly got '{fullEpOnly.State}'");

        // Full paused -> omit timestamps, pause small icon
        var pausedSeries = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "[Group] My.Show.S01E02.Pilot.WEB-DL-NTb.mkv", false, true, false, false,
            10_000, 120_000, 1.0, true, true, roomHex, 2, 8, false, compact.CompactCode, expiresMs, nowMs))!;
        Require(pausedSeries.Type == 3 && !pausedSeries.Instance && pausedSeries.JoinSecret == null, "no secret when allowInvites=false");
        Require(pausedSeries.StartUnix == null && pausedSeries.EndUnix == null, "omit timestamps on pause");
        Require(pausedSeries.State == "Paused · S01E02 · Pilot" && pausedSeries.SmallImage == "pause",
            $"pausedSeries got '{pausedSeries.State}'");

        // Full buffering & room full -> omit timestamps, secrets, instance, type 3
        var holding = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "Dune.2021.mkv", true, false, true, false,
            10_000, 120_000, 1.0, true, true, roomHex, 8, 8, true, compact.CompactCode, expiresMs, nowMs))!;
        Require(holding.StartUnix == null && holding.EndUnix == null && holding.State == "Buffering", "buffering omits timestamps");
        Require(holding.Type == 3 && !holding.Instance && holding.JoinSecret == null, "no join secret when room full");
        RequireNoNullProperties(holding.ToJsonObject(), "fullRoom");

        // Expired invite drops secret and reverts to type 3
        var expiredSecret = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, true, "Dune.2021.mkv", true, false, false, false,
            10_000, 120_000, 1.0, true, true, roomHex, 2, 8, true, compact.CompactCode, nowMs - 1000, nowMs))!;
        Require(expiredSecret.Type == 3 && !expiredSecret.Instance && expiredSecret.JoinSecret == null, "expired invite drops secret");

        // Lobby and idle
        var lobby = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, false, "", false, false, false, false,
            0, 0, 1.0, true, false, roomHex, 1, 8, false, null, 0, nowMs))!;
        Require(lobby.Details == "In a watch room" && lobby.State == "Waiting for a movie" && lobby.SmallImage == "room", "lobby state");

        var idle = DiscordMediaFormatter.BuildActivity(new DiscordPresenceSnapshot(
            DiscordPresenceMode.Full, false, "", false, false, false, false,
            0, 0, 1.0, false, false, "", 1, 8, false, null, 0, nowMs))!;
        Require(idle.Details == "Browsing library" && idle.State == "Idle" && idle.SmallImage == null && idle.PartyId == null, "idle state");
    }

    private static void CheckInviteCodec()
    {
        var roomHex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var keyHex = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        var nowMs = 1_750_000_000_000L;
        var expiresMs = nowMs + 600_000L;

        // Default relay -> exact 69 bytes -> exact 96 chars
        var fullDefault = EncodeFullInvite(roomHex, keyHex, expiresMs);
        var defaultRes = DiscordInviteCodec.TryCompact(fullDefault, local: false);
        Require(defaultRes.Reason == DiscordInviteUnavailableReason.None && defaultRes.CompactCode is { Length: 96 },
            $"default compact SR1 length expected 96, got {defaultRes.CompactCode?.Length}");
        Require(DiscordInviteCodec.TryValidate(defaultRes.CompactCode, nowMs, out var validDefault) &&
                validDefault!.RoomId == roomHex && validDefault.Relay == "" && validDefault.IsCompact,
            "validate default compact SR1");
        Require(DiscordInviteCodec.TryValidate(fullDefault, nowMs, out var validFull) &&
                validFull!.RoomId == roomHex && validFull.Relay == "" && !validFull.IsCompact,
            "validate default full SR1");
        Require(!DiscordInviteCodec.TryValidate(defaultRes.CompactCode, expiresMs + 1000), "reject expired compact SR1");

        // Short custom HTTPS relay (<= 23 bytes)
        var fullHttps = EncodeFullInvite(roomHex, keyHex, expiresMs, "https://r.example.com/");
        var httpsRes = DiscordInviteCodec.TryCompact(fullHttps, local: false);
        Require(httpsRes.Reason == DiscordInviteUnavailableReason.None &&
                httpsRes.CompactCode is { Length: > 96 and <= 128 },
            "short HTTPS custom relay compact SR1");
        Require(DiscordInviteCodec.TryValidate(httpsRes.CompactCode, nowMs, out var validHttps) &&
                validHttps!.Relay == "https://r.example.com/",
            "round-trip HTTPS custom relay");

        // Short custom HTTP loopback relay
        var fullLoop = EncodeFullInvite(roomHex, keyHex, expiresMs, "http://127.0.0.1:3340/");
        var loopRes = DiscordInviteCodec.TryCompact(fullLoop, local: false);
        Require(loopRes.Reason == DiscordInviteUnavailableReason.None &&
                loopRes.CompactCode is { Length: > 96 and <= 128 },
            "short HTTP loopback relay compact SR1");
        Require(DiscordInviteCodec.TryValidate(loopRes.CompactCode, nowMs, out var validLoop) &&
                validLoop!.Relay == "http://127.0.0.1:3340/",
            "round-trip HTTP loopback relay");

        // Custom relay > 23 UTF-8 bytes -> null / CustomRelayTooLong
        var fullTooLong = EncodeFullInvite(roomHex, keyHex, expiresMs, "https://very-long-relay-host.example.com/");
        var tooLongRes = DiscordInviteCodec.TryCompact(fullTooLong, local: false);
        Require(tooLongRes.CompactCode is null && tooLongRes.Reason == DiscordInviteUnavailableReason.CustomRelayTooLong,
            "reject >23-byte custom relay");

        // Local-only -> null / LocalOnly
        var localRes = DiscordInviteCodec.TryCompact(fullDefault, local: true);
        Require(localRes.CompactCode is null && localRes.Reason == DiscordInviteUnavailableReason.LocalOnly,
            "local-only returns null");

        // Legacy pre-rebrand invite prefixes rejected
        var legacyBody = fullDefault[4..];
        var legacyCompactBody = defaultRes.CompactCode![4..];
        Require(!DiscordInviteCodec.TryValidate("WT" + "1-" + legacyBody, nowMs), "reject legacy prefix 1");
        Require(!DiscordInviteCodec.TryValidate("WT" + "2-" + legacyCompactBody, nowMs), "reject legacy prefix 2");
        Require(DiscordInviteCodec.TryCompact("WT" + "1-" + legacyBody, local: false).Reason == DiscordInviteUnavailableReason.InvalidInvite,
            "TryCompact rejects legacy prefix 1");

        // Corrupt SR1 rejected
        Require(!DiscordInviteCodec.TryValidate("SR1-invalid!!!", nowMs), "reject corrupt chars");
        Require(!DiscordInviteCodec.TryValidate(defaultRes.CompactCode![..^4], nowMs), "reject truncated SR1");
        Require(!DiscordInviteCodec.TryValidate("SR1-" + new string('A', 125), nowMs), "reject oversized compact SR1");

        // Redaction hides SR1- full and compact
        var redacted = DiscordInviteCodec.Redact($"err {fullDefault} and {defaultRes.CompactCode}");
        Require(!redacted.Contains(fullDefault[4..], StringComparison.Ordinal) &&
                !redacted.Contains(defaultRes.CompactCode![4..], StringComparison.Ordinal) &&
                redacted.Contains("SR1-[redacted]", StringComparison.Ordinal),
            "redact SR1");
    }

    private static void CheckRateLimiter()
    {
        var limiter = new DiscordPresenceRateLimiter();
        var baseActivity = new DiscordActivityPayload(
            3, "Dune (2021)", "Watching solo", 1000, 2000, "app_logo", "SideRow",
            "play", "Playing", null, null, null, null);

        Require(limiter.Submit(baseActivity, 0, immediate: true) == 0, "immediate first send");

        // ±2 s timestamp drift suppressed
        var jitter = baseActivity with { StartUnix = 1002, EndUnix = 1998 };
        Require(limiter.Submit(jitter, 1000) is null, "suppress ±2s jitter");

        // >2 s timestamp drift coalesced with trailing debounce and 4 s min interval
        var seeked = baseActivity with { StartUnix = 1010, EndUnix = 2010 };
        var delay = limiter.Submit(seeked, 500);
        Require(delay == 3500, $"expected 3500ms interval wait, got {delay}");
        Require(!limiter.TryTakeDue(3999, out _), "not due before interval");
        Require(limiter.TryTakeDue(4000, out var due) && due!.StartUnix == 1010, "due at min interval");

        // Duplicate suppressed after send
        Require(limiter.Submit(seeked, 5000) is null, "duplicate suppressed");
    }

    private static void CheckPreferencesRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory("wt-discord-prefs-");
        try
        {
            var defaults = new AppPreferences();
            Require(defaults.Version == 1 &&
                    defaults.DiscordPresence == DiscordPresenceMode.ActivityOnly &&
                    defaults.DiscordAllowInvites,
                "new defaults: ActivityOnly + AllowInvites=true");

            // Bare {"Version":1} deserializes with new defaults
            var barePath = Path.Combine(dir.FullName, "bare.json");
            File.WriteAllText(barePath, """{"Version":1}""");
            var bareLoaded = PreferencesStore.Load(barePath);
            Require(!bareLoaded.RecoveredFromCorruption && !bareLoaded.UnsupportedFutureVersion, "bare prefs load");
            Require(bareLoaded.Preferences.Version == 1 &&
                    bareLoaded.Preferences.DiscordPresence == DiscordPresenceMode.ActivityOnly &&
                    bareLoaded.Preferences.DiscordAllowInvites,
                "bare Version=1 JSON defaults to ActivityOnly + AllowInvites=true");

            // Explicit Off stays Off
            var offPath = Path.Combine(dir.FullName, "off.json");
            PreferencesStore.SaveAtomic(offPath, defaults with { DiscordPresence = DiscordPresenceMode.Off, DiscordAllowInvites = false });
            var offLoaded = PreferencesStore.Load(offPath);
            Require(offLoaded.Preferences.DiscordPresence == DiscordPresenceMode.Off && !offLoaded.Preferences.DiscordAllowInvites,
                "explicit Off stays Off");

            var path = Path.Combine(dir.FullName, "preferences.json");
            var original = new AppPreferences
            {
                DiscordPresence = DiscordPresenceMode.Full,
                DiscordAllowInvites = true
            };
            PreferencesStore.SaveAtomic(path, original);
            var loaded = PreferencesStore.Load(path);
            Require(!loaded.RecoveredFromCorruption && !loaded.UnsupportedFutureVersion, "clean prefs load");
            Require(loaded.Preferences.Version == 1, "prefs Version remains 1");
            Require(loaded.Preferences.DiscordPresence == DiscordPresenceMode.Full && loaded.Preferences.DiscordAllowInvites,
                "discord prefs round-trip");

            // Invalid enum sanitizes to ActivityOnly
            var sanitized = PreferencesStore.Sanitize(original with { DiscordPresence = (DiscordPresenceMode)99 });
            Require(sanitized.DiscordPresence == DiscordPresenceMode.ActivityOnly, "invalid DiscordPresence sanitizes to ActivityOnly");
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
