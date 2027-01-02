using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

/// <summary>When IMDb published the data in the index, and how to tell whether newer data exists.</summary>
internal sealed record ImdbState(int Titles, DateTimeOffset Published, DateTimeOffset Downloaded, string Tags, bool Episodes = false);

/// <summary>The weekly question whether newer data exists, which only the person can turn on.</summary>
internal sealed record ImdbCheck(bool Weekly = false, DateTimeOffset Asked = default, bool Newer = false);

/// <summary>The IMDb index and the Letterboxd import, both optional and both only on this computer.</summary>
internal sealed class LibraryRatings(string folder) : IDisposable
{
    public const string ImdbCredit = "Information courtesy of IMDb (https://www.imdb.com). Used with permission.";
    public string Folder => folder;
    private readonly object gate = new();
    private ImdbIndex? index;
    private bool indexRead, letterboxdRead;
    private LetterboxdData? letterboxd;

    private string IndexFile => Path.Combine(folder, "imdb.index");
    private string StateFile => Path.Combine(folder, "imdb.json");
    private string CheckFile => Path.Combine(folder, "imdb-check.json");
    private string LetterboxdFile => Path.Combine(folder, "letterboxd.json");

    public ImdbState? Imdb
    {
        get
        {
            try { return File.Exists(IndexFile) ? JsonSerializer.Deserialize<ImdbState>(File.ReadAllText(StateFile)) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }
    }

    public long ImdbSize => new FileInfo(IndexFile) is { Exists: true } file ? file.Length : 0;

    public LetterboxdData? Letterboxd
    {
        get
        {
            lock (gate)
            {
                if (!letterboxdRead) letterboxd = LetterboxdData.Load(LetterboxdFile);
                letterboxdRead = true;
                return letterboxd;
            }
        }
    }

    // ---- What the Preferences page shows. An update goes on when the page is closed. ----

    /// <summary>Raised on any thread when the data, the progress or a problem changed.</summary>
    public event EventHandler? Changed;
    /// <summary>Raised on any thread when the Library should be read again.</summary>
    public event EventHandler? DataChanged;
    private CancellationTokenSource? update;
    public bool Updating => update != null;
    public double Progress { get; private set; }
    /// <summary>The key of a message about the last update, or empty.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>Whether a movie plays or a file is being sent. Downloads and builds wait until it does not. Asked on any thread.</summary>
    public Func<bool> Busy { get; init; } = () => false;
    /// <summary>A short pause between two episodes or two files is not the end.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(10);
    public bool Waiting { get; private set; }

    private async Task UntilIdle(CancellationToken cancel)
    {
        if (!Busy()) return;
        Waiting = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var step = Settle / 10;
            for (var quiet = 0; quiet < 10; quiet = Busy() ? 0 : quiet + 1) await Task.Delay(step, cancel).ConfigureAwait(false);
        }
        finally
        {
            Waiting = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async void StartUpdate(bool episodes) => await Update(episodes).ConfigureAwait(false);

    internal async Task Update(bool episodes, HttpClient? client = null, Uri? source = null)
    {
        if (update != null) return;
        using var cancel = update = new CancellationTokenSource();
        (Progress, Problem) = (0, "");
        Changed?.Invoke(this, EventArgs.Empty);
        var shown = 0;
        var fresh = false;
        try
        {
            fresh = await UpdateImdb(new Report(part =>
            {
                Progress = part;
                if ((int)(part * 200) is var step && step != shown) { shown = step; Changed?.Invoke(this, EventArgs.Empty); }
            }), cancel.Token, episodes, client, source).ConfigureAwait(false);
            if (!fresh) Problem = "ratings.imdbCurrent";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e)
        {
            Problem = e is InvalidDataException ? "ratings.imdbDamaged" : "ratings.imdbFailed";
            AppLog.Write("IMDb ratings", e.Message);
        }
        update = null;
        Changed?.Invoke(this, EventArgs.Empty);
        if (fresh) DataChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CancelUpdate() => update?.Cancel();

    public ImdbCheck Check
    {
        get
        {
            try { return File.Exists(CheckFile) ? JsonSerializer.Deserialize<ImdbCheck>(File.ReadAllText(CheckFile)) ?? new() : new(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
        }
        private set
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(CheckFile, JsonSerializer.Serialize(value));
        }
    }

    public void CheckWeekly(bool on) => Check = Check with { Weekly = on };

    /// <summary>
    /// Asks IMDb whether newer data exists, at most once in seven days, also when it does not answer. Does nothing unless the
    /// person turned it on and has downloaded the ratings before. Nothing is downloaded.
    /// </summary>
    internal async Task AskForNewer(DateTimeOffset now, HttpClient? client = null, Uri? source = null)
    {
        if (Imdb is not { } state || update != null || Check is not { Weekly: true } check || (now - check.Asked).Duration() < TimeSpan.FromDays(7)) return;
        try
        {
            Check = check = check with { Asked = now };
            var (_, tags) = await AskImdb(state.Episodes, client ?? Http, source ?? Datasets, CancellationToken.None).ConfigureAwait(false);
            // An update or a change of the setting may have come in between.
            if (tags.Trim().Length == 0 || Imdb?.Tags != state.Tags) return;
            Check = Check with { Newer = tags != state.Tags };
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception e) { AppLog.Write("IMDb ratings", $"The weekly check failed: {e.Message}"); }
    }

    /// <summary>Unlike Progress, it reports at once and in order.</summary>
    private sealed class Report(Action<double> action) : IProgress<double> { void IProgress<double>.Report(double value) => action(value); }

    /// <summary>The ratings of the episodes of a series. Empty when the person did not download them.</summary>
    public Dictionary<(int Season, int Episode), double> Episodes(ImdbTitle? series)
    {
        lock (gate)
        {
            try { return series == null || index == null ? [] : index.Episodes(series.Number); }
            catch (IOException) { return []; }
        }
    }

    /// <summary>Deletes only the ratings of episodes.</summary>
    public void RemoveEpisodes()
    {
        lock (gate)
        {
            if (Imdb is not { Episodes: true } state) return;
            CloseIndex();
            ImdbIndex.RemoveEpisodes(IndexFile);
            // The third tag belongs to the episodes.
            File.WriteAllText(StateFile, JsonSerializer.Serialize(state with { Episodes = false, Tags = string.Join(' ', state.Tags.Split(' ').Take(2)) }));
        }
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Adds what is known about each card. Cards without a match stay as they are.</summary>
    public LibraryCard[] Attach(IReadOnlyList<LibraryCard> cards)
    {
        var films = Letterboxd;
        lock (gate)
        {
            if (!indexRead)
            {
                indexRead = true;
                try { if (File.Exists(IndexFile)) index = ImdbIndex.Open(IndexFile); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { index = null; }
            }
            if (index == null && films == null) return cards as LibraryCard[] ?? cards.ToArray();
            return cards.Select(card =>
            {
                var series = card.Kind == LibraryKind.Series;
                ImdbTitle? title = null;
                try { title = index == null ? null : card.Names.Select(name => index.Match(name, series)).FirstOrDefault(t => t != null); }
                catch (Exception e) when (e is IOException) { }
                var film = series || films == null ? null
                    : (title == null ? null : films.Match(title.Title, title.Year) ?? films.Match(title.OriginalTitle, title.Year))
                        ?? card.Names.Select(name => (name.Year == null ? null : films.Match(name.Whole, null)) ?? films.Match(name.Name, name.Year)).FirstOrDefault(f => f != null);
                return title == null && film == null ? card : card with { Imdb = title, Letterboxd = film };
            }).ToArray();
        }
    }

    public LetterboxdData ImportLetterboxd(Stream zip)
    {
        var data = LetterboxdData.Import(zip, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        data.Save(LetterboxdFile);
        lock (gate) (letterboxd, letterboxdRead) = (data, true);
        DataChanged?.Invoke(this, EventArgs.Empty);
        return data;
    }

    public void RemoveLetterboxd()
    {
        File.Delete(LetterboxdFile);
        lock (gate) (letterboxd, letterboxdRead) = (null, true);
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveImdb()
    {
        lock (gate)
        {
            CloseIndex();
            File.Delete(IndexFile);
            File.Delete(StateFile);
            File.Delete(CheckFile);
        }
        Problem = "";
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CloseIndex()
    {
        index?.Dispose();
        (index, indexRead) = (null, false);
    }

    public void Dispose() { CancelUpdate(); lock (gate) CloseIndex(); }

    // ---- Download ----

    private static readonly Uri Datasets = new("https://datasets.imdbws.com/");
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Downloads IMDb's public files and builds the index while they arrive, so the downloads are never stored.
    /// Returns false when the index already holds the newest data. The old index stays until the new one is complete.
    /// </summary>
    public Task<bool> UpdateImdb(IProgress<double> progress, CancellationToken cancel, bool episodes = false, HttpClient? client = null, Uri? source = null) => Task.Run(async () =>
    {
        client ??= Http;
        source ??= Datasets;
        await UntilIdle(cancel).ConfigureAwait(false);
        var (files, tags) = await AskImdb(episodes, client, source, cancel).ConfigureAwait(false);
        if (tags.Trim().Length > 0 && Imdb?.Tags == tags) return false;

        Directory.CreateDirectory(folder);
        var temporary = IndexFile + ".part";
        long total = files.Sum(f => f.Length), before = 0;
        try
        {
            TextReader Open(int i)
            {
                var download = new ResumingDownload(client, files[i].Url, files[i].Length, files[i].Tag, UntilIdle, cancel)
                { Progress = read => { if (total > 0) progress.Report((before + read) / (double)total); } };
                return new StreamReader(new GZipStream(download, CompressionMode.Decompress), Encoding.UTF8, false, 1 << 16);
            }
            Dictionary<int, (byte, int)> ratings;
            using (var reader = Open(0)) ratings = ImdbIndex.ReadRatings(reader, cancel);
            before = files[0].Length;
            int titles;
            using (var reader = Open(1)) titles = ImdbIndex.Build(reader, ratings, temporary, cancel, episodes ? () => { before += files[1].Length; return Open(2); } : null);
            // Opens the new file once, to be sure that it can replace the old one.
            using (ImdbIndex.Open(temporary)) { }
            var state = new ImdbState(titles, files.Max(f => f.Published) ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, tags, episodes);
            lock (gate)
            {
                CloseIndex();
                File.Move(temporary, IndexFile, overwrite: true);
                File.WriteAllText(StateFile, JsonSerializer.Serialize(state));
                if (Check is { Newer: true } check) Check = check with { Newer = false };
            }
            return true;
        }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }, cancel);

    private sealed record ImdbFile(Uri Url, long Length, EntityTagHeaderValue? Tag, DateTimeOffset? Published);

    /// <summary>Asks for the size and version of each file, without downloading any. The tags change with every new version.</summary>
    private static async Task<(List<ImdbFile> Files, string Tags)> AskImdb(bool episodes, HttpClient client, Uri source, CancellationToken cancel)
    {
        var files = new List<ImdbFile>();
        string[] names = ["title.ratings.tsv.gz", "title.basics.tsv.gz", .. episodes ? new[] { "title.episode.tsv.gz" } : []];
        foreach (var name in names)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = Request(HttpMethod.Head, new Uri(source, name));
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            files.Add(new(request.RequestUri!, response.Content.Headers.ContentLength ?? 0, response.Headers.ETag, response.Content.Headers.LastModified));
        }
        return (files, string.Join(' ', files.Select(f => f.Tag?.ToString() ?? f.Published?.ToString("O") ?? "")));
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd("SideRow/" + UpdateChecker.CurrentVersion);
        return request;
    }

    /// <summary>A download that waits while the computer is busy, and carries on where it stopped when the connection drops.</summary>
    private sealed class ResumingDownload(HttpClient client, Uri url, long length, EntityTagHeaderValue? tag, Func<CancellationToken, Task> idle, CancellationToken cancel) : Stream
    {
        private const int Attempts = 5;
        private HttpResponseMessage? response;
        private Stream? body;
        private long position;
        private int failures;
        public Action<long>? Progress { get; init; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var chunk = new byte[Math.Min(buffer.Length, 1 << 16)];
            // The reader is synchronous and runs on a thread of its own.
            var count = Next(chunk).GetAwaiter().GetResult();
            chunk.AsSpan(0, count).CopyTo(buffer);
            return count;
        }

        private async Task<int> Next(byte[] buffer)
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                await idle(cancel).ConfigureAwait(false);
                try
                {
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    silence.CancelAfter(TimeSpan.FromSeconds(30));
                    if (body == null) await Connect(silence.Token).ConfigureAwait(false);
                    var count = await body!.ReadAsync(buffer, silence.Token).ConfigureAwait(false);
                    if (count == 0 && position < length) throw new IOException("The connection closed early.");
                    if (count > 0) failures = 0;
                    position += count;
                    Progress?.Invoke(position);
                    return count;
                }
                catch (Exception e) when ((e is IOException or HttpRequestException or OperationCanceledException) && !cancel.IsCancellationRequested)
                {
                    Drop();
                    if (++failures >= Attempts) throw new IOException("The download stopped.", e);
                    await Task.Delay(TimeSpan.FromSeconds(failures), cancel).ConfigureAwait(false);
                }
            }
        }

        private async Task Connect(CancellationToken silence)
        {
            using var request = Request(HttpMethod.Get, url);
            if (position > 0)
            {
                request.Headers.Range = new RangeHeaderValue(position, null);
                if (tag is { IsWeak: false }) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
            }
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            // A full answer means that the file changed in the meantime or that the server cannot continue.
            if (position > 0 && (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != position))
                throw new InvalidDataException("The IMDb data changed during the download.");
            body = await response.Content.ReadAsStreamAsync(silence).ConfigureAwait(false);
        }

        private void Drop()
        {
            body?.Dispose();
            response?.Dispose();
            (body, response) = (null, null);
        }

        protected override void Dispose(bool disposing) { if (disposing) Drop(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
