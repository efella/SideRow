using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SideRow.Desktop;

/// <summary>
/// Hands a video from the web to LibVLC in pieces. YouTube slows down a player that asks for a whole file at once,
/// so playback would stop to load again and again. The pieces stay in memory and only this computer can ask for them.
/// </summary>
internal sealed class LinkStream : IDisposable
{
    internal const int PieceSize = 4 << 20;
    private const int KeptPieces = 8, Attempts = 4, Renewals = 4;
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = Timeout.InfiniteTimeSpan };

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly Source[] sources;
    private readonly Func<CancellationToken, Task<string[]?>>? newAddresses;
    private readonly Lock renewal = new();
    private readonly List<DateTime> renewed = [];
    private Task<bool>? renewing;
    private int waiting;

    /// <param name="newAddresses">Asks the site for the same files again. Their addresses stop working after some hours,
    /// and YouTube often gives one that only works for the first minute.</param>
    public LinkStream(IEnumerable<string> urls, string? userAgent, string? referrer, HttpClient? client = null, Func<CancellationToken, Task<string[]?>>? newAddresses = null)
    {
        this.newAddresses = newAddresses;
        sources = urls.Select(url => new Source(client ?? Http, new Uri(url), userAgent, referrer, Renew, refused => Failed?.Invoke(refused), stop.Token)).ToArray();
        listener.Start();
        _ = Accept();
        if (newAddresses != null) _ = CheckEnd(sources[^1]);
    }

    /// <summary>LibVLC asked for something that has not arrived yet.</summary>
    public bool Waiting => Volatile.Read(ref waiting) > 0;

    /// <summary>A part of the video will not arrive. True when the site refused it, false when the connection is the problem.</summary>
    public event Action<bool>? Failed;

    public string Address(int source) => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{secret}/{source}";

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        foreach (var source in sources) source.Dispose();
    }

    /// <summary>Finds out early that an address does not work to the end, while the first minute plays.</summary>
    private async Task CheckEnd(Source source)
    {
        try { await source.CheckEnd().ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or ObjectDisposedException) { }
    }

    /// <summary>True when there is another address than the one that was refused.</summary>
    private Task<bool> Renew(Source source, Uri refused)
    {
        lock (renewal)
        {
            if (source.Url != refused) return Task.FromResult(true);
            if (renewing is { IsCompleted: false }) return renewing;
            renewed.RemoveAll(time => DateTime.UtcNow - time > TimeSpan.FromMinutes(10));
            if (newAddresses == null || renewed.Count >= Renewals || stop.IsCancellationRequested) return Task.FromResult(false);
            renewed.Add(DateTime.UtcNow);
            return renewing = Task.Run(AskAgain);
        }
    }

    private async Task<bool> AskAgain()
    {
        try
        {
            if (await newAddresses!(stop.Token).ConfigureAwait(false) is not { } urls || urls.Length != sources.Length) return false;
            var addresses = urls.Select(url => new Uri(url)).ToArray();
            lock (renewal)
                foreach (var (source, url) in sources.Zip(addresses)) source.Url = url;
            return true;
        }
        catch (Exception) { return false; }
    }

    private async Task Accept()
    {
        try { while (true) _ = Serve(await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false)); }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        try
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();
            var request = await ReadRequest(stream).ConfigureAwait(false);
            var first = request.Split("\r\n")[0].Split(' ');
            if (first.Length != 3 || first[0] is not ("GET" or "HEAD") || !first[1].StartsWith($"/{secret}/", StringComparison.Ordinal)
                || !int.TryParse(first[1].AsSpan(secret.Length + 2), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number >= sources.Length)
            {
                await Head(stream, "404 Not Found", "Content-Length: 0\r\n").ConfigureAwait(false);
                return;
            }
            var source = sources[number];
            var range = request.Split("\r\n").Skip(1).FirstOrDefault(line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
            var (start, last) = Range(range);
            // The first piece says how long the file is.
            source.Focus(start / PieceSize);
            var length = await Wait(source.Length(start / PieceSize)).ConfigureAwait(false);
            if (start >= length)
            {
                await Head(stream, "416 Range Not Satisfiable", $"Content-Range: bytes */{length}\r\nContent-Length: 0\r\n").ConfigureAwait(false);
                return;
            }
            var end = Math.Min(last ?? length - 1, length - 1);
            await Head(stream, range == null ? "200 OK" : "206 Partial Content",
                (range == null ? "" : $"Content-Range: bytes {start}-{end}/{length}\r\n") +
                $"Content-Length: {end - start + 1}\r\nContent-Type: {source.Type}\r\n").ConfigureAwait(false);
            if (first[0] == "HEAD") return;
            while (start <= end)
            {
                var piece = source.Piece(start / PieceSize);
                if ((start / PieceSize + 1) * PieceSize < length) source.Piece(start / PieceSize + 1);
                var from = (int)(start % PieceSize);
                var ready = await Wait(piece.Ready(from)).ConfigureAwait(false);
                var count = (int)Math.Min(ready - from, end - start + 1);
                await stream.WriteAsync(piece.Bytes.AsMemory(from, count), stop.Token).ConfigureAwait(false);
                start += count;
            }
        }
        // LibVLC closes the connection when it seeks, and tries again when it could not read.
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or HttpRequestException or ObjectDisposedException or InvalidDataException) { }
    }

    private async Task<T> Wait<T>(Task<T> task)
    {
        if (task.IsCompletedSuccessfully) return task.Result;
        Interlocked.Increment(ref waiting);
        try { return await task.WaitAsync(stop.Token).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref waiting); }
    }

    private async Task<string> ReadRequest(NetworkStream stream)
    {
        var bytes = new byte[8192];
        var read = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (read < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(read), timeout.Token).ConfigureAwait(false);
            if (count == 0) break;
            read += count;
            if (bytes.AsSpan(0, read).IndexOf("\r\n\r\n"u8) >= 0) break;
        }
        return Encoding.ASCII.GetString(bytes, 0, read);
    }

    private async Task Head(NetworkStream stream, string status, string headers) =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n{headers}\r\n"), stop.Token).ConfigureAwait(false);

    private static (long Start, long? Last) Range(string? header)
    {
        if (header?.Split('=') is not [_, var range] || range.Split('-') is not [var from, var to]) return (0, null);
        if (!long.TryParse(from.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var start)) return (0, null);
        return (start, long.TryParse(to.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var last) && last >= start ? last : null);
    }

    /// <summary>One file on the web, of which the last few pieces are kept.</summary>
    private sealed class Source(HttpClient client, Uri url, string? userAgent, string? referrer, Func<Source, Uri, Task<bool>> renew, Action<bool> failed, CancellationToken stop) : IDisposable
    {
        private volatile Uri address = url;
        private readonly List<Part> parts = [];
        private readonly TaskCompletionSource<long> length = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Type { get; private set; } = "application/octet-stream";
        public Uri Url { get => address; set => address = value; }

        public async Task CheckEnd()
        {
            var last = await length.Task.WaitAsync(stop).ConfigureAwait(false) - 1;
            while (true)
            {
                var asked = address;
                using var request = Request(asked, last, last);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                if (!Refuses(response) || !await renew(this, asked).ConfigureAwait(false)) return;
            }
        }

        private static bool Refuses(HttpResponseMessage response) => response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone;

        private HttpRequestMessage Request(Uri from, long first, long last)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, from);
            request.Headers.Range = new RangeHeaderValue(first, last);
            if (userAgent != null) request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            if (referrer != null) request.Headers.TryAddWithoutValidation("Referer", referrer);
            return request;
        }

        public Part Piece(long number)
        {
            lock (parts)
            {
                var part = parts.FirstOrDefault(p => p.Number == number && !p.Failed);
                if (part == null)
                {
                    parts.RemoveAll(p => p.Number == number);
                    part = new(number, CancellationTokenSource.CreateLinkedTokenSource(stop));
                    _ = Load(part);
                }
                else parts.Remove(part);
                parts.Add(part);
                while (parts.Count > KeptPieces) { parts[0].Cancel(); parts.RemoveAt(0); }
                return part;
            }
        }

        /// <summary>After a seek, stops loading what is no longer wanted.</summary>
        public void Focus(long number)
        {
            lock (parts)
                foreach (var part in parts.Where(p => !p.Complete && p.Number != number && p.Number != number + 1).ToArray()) { part.Cancel(); parts.Remove(part); }
        }

        public async Task<long> Length(long first)
        {
            if (length.Task.IsCompletedSuccessfully) return length.Task.Result;
            var part = Piece(first);
            // A piece that fails before the length is known ends the request.
            await Task.WhenAny(length.Task, part.Ready(0)).ConfigureAwait(false);
            return length.Task.IsCompletedSuccessfully ? length.Task.Result : throw new InvalidDataException("The site sent no video.");
        }

        private async Task Load(Part part)
        {
            var offset = part.Number * PieceSize;
            var began = DateTime.UtcNow;
            for (var attempt = 1; ; attempt++)
            {
                var asked = address;
                var filled = part.Filled;
                try
                {
                    using var request = Request(asked, offset + part.Filled, offset + PieceSize - 1);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(part.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && response.Content.Headers.ContentRange?.Length is { } size)
                    {
                        length.TrySetResult(size);
                        part.Finish();
                        return;
                    }
                    if (Refuses(response) && await renew(this, asked).WaitAsync(part.Token).ConfigureAwait(false)) { attempt = 0; continue; }
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { Length: { } total, From: { } from } || from != offset + part.Filled)
                        throw new InvalidDataException("The site does not send parts of a file.");
                    Type = response.Content.Headers.ContentType?.MediaType ?? Type;
                    // A new address can lead to another version of the video, and the two do not fit together.
                    if (!length.TrySetResult(total) && length.Task.Result != total) throw new InvalidDataException("The site sent another file.");
                    var wanted = (int)Math.Min(PieceSize, total - offset);
                    await using var body = await response.Content.ReadAsStreamAsync(part.Token).ConfigureAwait(false);
                    while (part.Filled < wanted)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        var count = await body.ReadAsync(part.Bytes.AsMemory(part.Filled, wanted - part.Filled), timeout.Token).ConfigureAwait(false);
                        if (count == 0) throw new IOException("The connection closed early.");
                        part.Add(count);
                    }
                    part.Finish();
                    return;
                }
                catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    if (part.Filled > filled) { attempt = 1; began = DateTime.UtcNow; }
                    // Without an answer the network may be down for a moment. An answer that says no gets fewer tries.
                    var answered = e is HttpRequestException { StatusCode: not null };
                    if (part.Token.IsCancellationRequested) { part.Fail(e); return; }
                    if (e is InvalidDataException || (answered ? attempt >= Attempts : DateTime.UtcNow - began > Patience)) { part.Fail(e); failed(answered); return; }
                }
                try { await Task.Delay(Math.Min(300 * attempt, 2000), part.Token).ConfigureAwait(false); }
                catch (OperationCanceledException e) { part.Fail(e); return; }
            }
        }

        public void Dispose() { lock (parts) { foreach (var part in parts) part.Cancel(); parts.Clear(); } }
    }

    private sealed class Part(long number, CancellationTokenSource cancel)
    {
        private TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock gate = new();
        private Exception? problem;
        public long Number => number;
        public byte[] Bytes { get; } = new byte[PieceSize];
        public int Filled { get; private set; }
        public bool Complete { get; private set; }
        public bool Failed => problem != null;
        public CancellationToken Token { get; } = cancel.Token;
        public void Cancel() => cancel.Cancel();
        public void Add(int count) => Signal(() => Filled += count);
        public void Finish() => Signal(() => Complete = true);
        public void Fail(Exception e) => Signal(() => problem = e);

        private void Signal(Action change)
        {
            TaskCompletionSource waiting;
            lock (gate) { change(); waiting = arrived; arrived = new(TaskCreationOptions.RunContinuationsAsynchronously); }
            waiting.TrySetResult();
        }

        /// <summary>How many bytes are there, once there are more than <paramref name="from"/>.</summary>
        public Task<int> Ready(int from)
        {
            lock (gate) return Filled > from ? Task.FromResult(Filled) : Next(from);
        }

        private async Task<int> Next(int from)
        {
            while (true)
            {
                Task wait;
                lock (gate)
                {
                    if (Filled > from) return Filled;
                    if (problem != null || Complete) throw new IOException("This part did not arrive.", problem);
                    wait = arrived.Task;
                }
                await wait.ConfigureAwait(false);
            }
        }
    }
}
