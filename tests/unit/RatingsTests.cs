using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace SideRow.Desktop.Tests;

public class RatingsTests
{
    private const string Ratings = "tconst\taverageRating\tnumVotes\n" +
        "tt0133093\t8.7\t2100000\ntt0062622\t8.3\t700000\ntt0087182\t6.3\t190000\ntt1160419\t8.0\t900000\ntt0000005\t9.9\t12\n" +
        "tt7451198\t2.1\t300\ntt5753856\t8.7\t450000\ntt10545296\t6.6\t200000\ntt0211915\t8.3\t800000\ntt6000001\t8.1\t9000\ntt6000002\t8.8\t9500\ntt6000003\t9.2\t9900\n";
    private const string Basics = "tconst\ttitleType\tprimaryTitle\toriginalTitle\tisAdult\tstartYear\tendYear\truntimeMinutes\tgenres\n" +
        "tt0000005\tshort\tThe Matrix\tThe Matrix\t0\t1999\t\\N\t3\tShort\n" +
        "tt0133093\tmovie\tThe Matrix\tThe Matrix\t0\t1999\t\\N\t136\tAction,Sci-Fi\n" +
        "tt0062622\tmovie\t2001: A Space Odyssey\t2001: A Space Odyssey\t0\t1968\t\\N\t149\tAdventure,Sci-Fi\n" +
        "tt0087182\tmovie\tDune\tDune\t0\t1984\t\\N\t137\tAction\n" +
        "tt1160419\tmovie\tDune: Part One\tDune\t0\t2021\t\\N\t155\tAction\n" +
        "tt7451198\tmovie\tDark\tDark\t0\t2017\t\\N\t90\tHorror\n" +
        "tt5753856\ttvSeries\tDark\tDark\t0\t2017\t2020\t60\tCrime,Drama\n" +
        "tt10545296\tmovie\tThe Hunger Games: The Ballad of Songbirds & Snakes\tThe Hunger Games: The Ballad of Songbirds & Snakes\t0\t2023\t\\N\t157\tAction\n" +
        "tt0211915\tmovie\tAmélie\tLe fabuleux destin d'Amélie Poulain\t0\t2001\t\\N\t122\tComedy,Romance\n" +
        "tt9999999\tmovie\tNobody Rated This\tNobody Rated This\t0\t2020\t\\N\t90\tDrama\n" +
        "tt6000001\ttvEpisode\tSecrets\tGeheimnisse\t0\t2017\t\\N\t52\tCrime\n";
    private const string Episodes = "tconst\tparentTconst\tseasonNumber\tepisodeNumber\n" +
        "tt6000002\ttt5753856\t1\t2\ntt6000001\ttt5753856\t1\t1\ntt6000003\ttt5753856\t3\t8\ntt6000009\ttt5753856\t1\t3\ntt6000002\ttt0133093\t1\t1\ntt6000003\ttt5753856\t\\N\t\\N\n";

    private static ImdbIndex Index(TemporaryFolder folder, bool episodes = false)
    {
        var path = Path.Combine(folder.Path, "imdb.index");
        Assert.Equal(9, ImdbIndex.Build(new StringReader(Basics), ImdbIndex.ReadRatings(new StringReader(Ratings)), path, episodes: episodes ? () => new StringReader(Episodes) : null));
        return ImdbIndex.Open(path);
    }

    [Theory]
    [InlineData("The Matrix 1999", false, "tt0133093")]
    [InlineData("the.matrix (1999)", false, "tt0133093")]
    [InlineData("The Matrix 1998", false, "tt0133093")]
    [InlineData("The Matrix 1990", false, null)]
    [InlineData("The Matrix", false, "tt0133093")]
    [InlineData("2001 A Space Odyssey 1968", false, "tt0062622")]
    [InlineData("2001 A Space Odyssey", false, "tt0062622")]
    [InlineData("Dune 2021", false, "tt1160419")]
    [InlineData("Dune 1984", false, "tt0087182")]
    // Two well-known films have this name, so no rating is better than a wrong one.
    [InlineData("Dune", false, null)]
    [InlineData("Dark", true, "tt5753856")]
    [InlineData("Dark", false, null)]
    [InlineData("The Hunger Games The Ballad Of Songbirds Snakes 2023", false, "tt10545296")]
    [InlineData("The Hunger Games - The Ballad of Songbirds and Snakes 2023", false, "tt10545296")]
    [InlineData("Le fabuleux destin d’Amelie Poulain 2001", false, "tt0211915")]
    [InlineData("Nobody Rated This 2020", false, null)]
    [InlineData("Secrets 2017", false, null)]
    public void Titles_match_by_name_and_year(string file, bool series, string? id)
    {
        using var folder = new TemporaryFolder();
        using var index = Index(folder);
        Assert.Equal(id, index.Match(MediaTitle.Read(file), series)?.Id);
    }

    [Fact]
    public void A_title_keeps_its_details()
    {
        using var folder = new TemporaryFolder();
        using var index = Index(folder);
        var amelie = Assert.Single(index.Find("amelie"));
        Assert.Equal(("Amélie", "Le fabuleux destin d'Amélie Poulain", 2001, 8.3, 800000), (amelie.Title, amelie.OriginalTitle, amelie.Year, amelie.Rating, amelie.Votes));
        Assert.Equal(["Comedy", "Romance"], amelie.Genres);
        Assert.Empty(index.Episodes(5753856));
    }

    [Fact]
    public void Episode_ratings_belong_to_their_series_and_can_be_taken_out_again()
    {
        using var folder = new TemporaryFolder();
        using (var index = Index(folder, episodes: true))
        {
            Assert.Equal(new() { [(1, 1)] = 8.1, [(1, 2)] = 8.8, [(3, 8)] = 9.2 }, index.Episodes(5753856));
            Assert.Empty(index.Episodes(133093));
            Assert.Empty(index.Episodes(int.MaxValue));
        }
        var path = Path.Combine(folder.Path, "imdb.index");
        ImdbIndex.RemoveEpisodes(path);
        using var smaller = ImdbIndex.Open(path);
        Assert.Empty(smaller.Episodes(5753856));
        Assert.Equal("tt5753856", smaller.Match(MediaTitle.Read("Dark"), true)?.Id);
    }

    [Fact]
    public void Damaged_or_changed_data_is_refused()
    {
        using var folder = new TemporaryFolder();
        Index(folder).Dispose();
        var path = Path.Combine(folder.Path, "imdb.index");
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..^5]);
        Assert.Throws<InvalidDataException>(() => ImdbIndex.Open(path));
        Assert.Throws<InvalidDataException>(() => ImdbIndex.ReadRatings(new StringReader("<html>")));
        Assert.Throws<InvalidDataException>(() => ImdbIndex.Build(new StringReader("id\ttitle\n"), [], path));
    }

    [Theory]
    [InlineData("Blade Runner 2049 2017", "Blade Runner 2049", 2017), InlineData("Blade Runner (1982) Final Cut", "Blade Runner", 1982)]
    [InlineData("1917", "1917", null), InlineData("2012 2009", "2012", 2009), InlineData("Metropolis", "Metropolis", null)]
    [InlineData("Alien 1979 Director's Cut", "Alien", 1979)]
    public void Names_split_into_title_and_year(string text, string name, int? year) =>
        Assert.Equal((name, year), (MediaTitle.Read(text, 2026).Name, MediaTitle.Read(text, 2026).Year));

    // ---- The download ----

    /// <summary>Serves gzipped files and drops the first connection for the titles half way.</summary>
    private sealed class Datasets : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public int Questions { get; private set; }
        public Action<string> Downloading { get; set; } = _ => { };
        public bool Offline { get; set; }
        public string Version { get; set; } = "1";
        private bool dropped;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (Offline) throw new HttpRequestException("offline");
            var name = request.RequestUri!.Segments[^1];
            if (request.Method == HttpMethod.Head) Questions++;
            var text = name switch { "title.ratings.tsv.gz" => Ratings, "title.basics.tsv.gz" => Basics, "title.episode.tsv.gz" => Episodes, _ => throw new InvalidOperationException(name) };
            var buffer = new MemoryStream();
            using (var zip = new GZipStream(buffer, CompressionLevel.Optimal, true)) zip.Write(Encoding.UTF8.GetBytes(text));
            var bytes = buffer.ToArray();
            var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            var part = bytes[from..];
            if (request.Method == HttpMethod.Get)
            {
                Asked.Add($"{name} {from}");
                Downloading(name);
                if (name.Contains("basics") && !dropped) { dropped = true; part = part[..(part.Length / 2)]; }
            }
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(part)), RequestMessage = request };
            response.Content.Headers.ContentLength = request.Method == HttpMethod.Head ? bytes.Length : null;
            if (from > 0) response.Content.Headers.ContentRange = new(from, bytes.Length - 1, bytes.Length);
            response.Headers.ETag = new EntityTagHeaderValue($"\"{Version}-{name}\"");
            return Task.FromResult(response);
        }
    }

    private sealed class Quiet : IProgress<double> { public double Last; public void Report(double value) => Last = value; }

    private static readonly Uri Source = new("https://imdb.test/");

    private static async Task Until(Func<bool> condition)
    {
        for (var n = 0; !condition(); n++)
        {
            Assert.True(n < 1000, "It never happened.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task An_update_waits_while_a_movie_plays_or_a_file_is_sent()
    {
        using var folder = new TemporaryFolder();
        var busy = true;
        using var ratings = new LibraryRatings(folder.Path) { Busy = () => Volatile.Read(ref busy), Settle = TimeSpan.FromMilliseconds(100) };
        var site = new Datasets();
        using var http = new HttpClient(site);
        var update = ratings.Update(false, http, Source);
        await Until(() => ratings.Waiting);
        await Task.Delay(300);
        Assert.True(ratings is { Waiting: true, Updating: true, Imdb: null } && !update.IsCompleted);
        Assert.Equal((0, 0), (site.Questions, site.Asked.Count));

        Volatile.Write(ref busy, false);
        await update;
        Assert.True(ratings is { Waiting: false, Updating: false, Problem: "", Imdb.Titles: 9 });
    }

    [Fact]
    public async Task A_short_pause_does_not_start_an_update()
    {
        using var folder = new TemporaryFolder();
        // Busy, then quiet for six checks in a row, then busy again, and then quiet.
        var asked = 0;
        using var ratings = new LibraryRatings(folder.Path) { Busy = () => Interlocked.Increment(ref asked) is 1 or 8, Settle = TimeSpan.FromMilliseconds(50) };
        var site = new Datasets();
        using var http = new HttpClient(site);
        var first = 0;
        site.Downloading = _ => Interlocked.CompareExchange(ref first, asked, 0);
        await ratings.Update(false, http, Source);
        Assert.Equal(9, ratings.Imdb?.Titles);
        Assert.True(first >= 18, $"It started after {first} checks.");
    }

    [Fact]
    public async Task An_update_that_waits_can_be_cancelled()
    {
        using var folder = new TemporaryFolder();
        using var ratings = new LibraryRatings(folder.Path) { Busy = () => true };
        var site = new Datasets();
        using var http = new HttpClient(site);
        var update = ratings.Update(false, http, Source);
        await Until(() => ratings.Waiting);
        ratings.CancelUpdate();
        await update.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(ratings is { Waiting: false, Updating: false, Problem: "", Imdb: null });
        Assert.Equal(0, site.Questions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_build_that_pauses_halfway_keeps_the_old_index_until_it_is_done(bool finish)
    {
        using var folder = new TemporaryFolder();
        var busy = false;
        using var ratings = new LibraryRatings(folder.Path) { Busy = () => Volatile.Read(ref busy), Settle = TimeSpan.FromMilliseconds(50) };
        var site = new Datasets();
        using var http = new HttpClient(site);
        await ratings.Update(false, http, Source);
        var old = ratings.Imdb!;

        site.Version = "2";
        site.Downloading = name => { if (name.Contains("basics")) Volatile.Write(ref busy, true); };
        var update = ratings.Update(false, http, Source);
        await Until(() => ratings.Waiting);
        Assert.Equal(old, ratings.Imdb);
        Assert.NotNull(Assert.Single(ratings.Attach([Series("Dark")])).Imdb);

        site.Downloading = _ => { };
        if (finish) Volatile.Write(ref busy, false);
        else ratings.CancelUpdate();
        await update.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(finish, ratings.Imdb!.Tags != old.Tags);
        Assert.NotNull(Assert.Single(ratings.Attach([Series("Dark")])).Imdb);
        // Nothing unfinished stays behind.
        Assert.Equal(["imdb.index", "imdb.json"], Directory.GetFiles(folder.Path).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task The_weekly_check_is_off_until_chosen_and_never_downloads()
    {
        using var folder = new TemporaryFolder();
        using var ratings = new LibraryRatings(folder.Path);
        var site = new Datasets();
        using var http = new HttpClient(site);
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

        // Nothing was downloaded before, so there is nothing to ask about.
        ratings.CheckWeekly(true);
        await ratings.AskForNewer(now, http, Source);
        Assert.Equal(0, site.Questions);
        ratings.CheckWeekly(false);

        await ratings.Update(false, http, Source);
        var questions = site.Questions;
        site.Asked.Clear();
        site.Version = "2";
        await ratings.AskForNewer(now, http, Source);
        Assert.Equal(questions, site.Questions);

        ratings.CheckWeekly(true);
        await ratings.AskForNewer(now, http, Source);
        Assert.Equal(questions + 2, site.Questions);
        Assert.True(ratings.Check is { Newer: true, Weekly: true });
        await ratings.AskForNewer(now.AddDays(6.9), http, Source);
        Assert.Equal(questions + 2, site.Questions);
        await ratings.AskForNewer(now.AddDays(7), http, Source);
        Assert.Equal(questions + 4, site.Questions);
        Assert.Empty(site.Asked);

        // An update answers the question.
        await ratings.Update(false, http, Source);
        Assert.True(ratings.Check is { Newer: false, Weekly: true });
    }

    [Fact]
    public async Task A_weekly_check_without_an_answer_waits_for_the_next_week()
    {
        using var folder = new TemporaryFolder();
        using var ratings = new LibraryRatings(folder.Path);
        var site = new Datasets();
        using var http = new HttpClient(site);
        await ratings.Update(false, http, Source);
        ratings.CheckWeekly(true);
        site.Offline = true;
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var root = ToolPlatform.TestRoot;
        ToolPlatform.TestRoot = Path.Combine(folder.Path, "data");
        try { await ratings.AskForNewer(now, http, Source); }
        finally { ToolPlatform.TestRoot = root; }
        Assert.Equal("", ratings.Problem);
        site.Offline = false;
        var questions = site.Questions;
        await ratings.AskForNewer(now.AddDays(1), http, Source);
        Assert.Equal(questions, site.Questions);
    }

    [Fact]
    public async Task An_update_resumes_and_downloads_only_what_is_new()
    {
        using var folder = new TemporaryFolder();
        using var ratings = new LibraryRatings(folder.Path);
        var site = new Datasets();
        using var http = new HttpClient(site);
        var source = new Uri("https://imdb.test/");
        var progress = new Quiet();
        Assert.Null(ratings.Imdb);
        Assert.True(await ratings.UpdateImdb(progress, default, false, http, source));
        Assert.Equal((9, false), (ratings.Imdb!.Titles, ratings.Imdb.Episodes));
        Assert.Equal(1, progress.Last, 3);
        Assert.Equal(2, site.Asked.Count(a => a.StartsWith("title.basics")));
        Assert.DoesNotContain(site.Asked, a => a.StartsWith("title.episode"));

        site.Asked.Clear();
        Assert.False(await ratings.UpdateImdb(progress, default, false, http, source));
        Assert.Empty(site.Asked);

        // Choosing episodes needs a download, and leaving them out does not.
        Assert.True(await ratings.UpdateImdb(progress, default, true, http, source));
        var dark = Assert.Single(ratings.Attach([Series("Dark")])).Imdb;
        Assert.Equal(8.8, ratings.Episodes(dark)[(1, 2)]);
        ratings.RemoveEpisodes();
        site.Asked.Clear();
        Assert.False(await ratings.UpdateImdb(progress, default, false, http, source));
        Assert.Equal("tt5753856", Assert.Single(ratings.Attach([Series("Dark")])).Imdb?.Id);
        Assert.Empty(ratings.Episodes(dark));

        site.Version = "2";
        Assert.True(await ratings.UpdateImdb(progress, default, false, http, source));

        ratings.RemoveImdb();
        Assert.Null(ratings.Imdb);
        Assert.Empty(Directory.GetFiles(folder.Path));
        Assert.Null(Assert.Single(ratings.Attach([Series("Dark")])).Imdb);
    }

    private static LibraryCard Series(string title) => new(title, LibraryKind.Series, title, "", "/a", null, false, 1, 1, ["/a"], 0, 0, 0) { Names = [MediaTitle.Read(title)] };
    private static LibraryCard Movie(string title) => Series(title) with { Kind = LibraryKind.Movie };

    // ---- Letterboxd ----

    private static MemoryStream Zip(params (string Name, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(text); }
        stream.Position = 0;
        return stream;
    }

    private static MemoryStream Export() => Zip(
        ("profile.csv", "Date Joined,Username\n2020-01-01,someone\n"),
        ("watched.csv", "Date,Name,Year,Letterboxd URI\n2024-01-01,The Matrix,1999,https://boxd.it/2a1m\n2024-01-01,\"Good, the Bad and the \"\"Ugly\"\"\",1966,https://boxd.it/x\n"),
        ("ratings.csv", "Date,Name,Year,Letterboxd URI,Rating\r\n2024-01-01,The Matrix,1999,https://boxd.it/2a1m,4.5\r\n2024-01-02,Amélie,2001,https://boxd.it/y,5\r\n"),
        ("watchlist.csv", "Date,Name,Year,Letterboxd URI\n2024-01-01,Dune,1984,https://boxd.it/z\n"),
        ("deleted/watchlist.csv", "Date,Name,Year,Letterboxd URI\n2024-01-01,Removed,2000,https://boxd.it/q\n"));

    [Fact]
    public void An_export_gives_watched_films_ratings_and_the_watchlist()
    {
        var data = LetterboxdData.Import(Export(), 5);
        Assert.Equal(4, data.Films.Length);
        Assert.Equal(new("The Matrix", 1999, true, false, 4.5), data.Match("the matrix", 1999));
        Assert.Equal(new("Amélie", 2001, true, false, 5), data.Match("Amelie", 2002));
        Assert.Equal(new("Dune", 1984, false, true), data.Match("Dune", 1984));
        Assert.Null(data.Match("Dune", 2021));
        Assert.True(data.Match("Good the Bad and the Ugly", 1966)?.Watched);
    }

    [Fact]
    public void Another_zip_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => LetterboxdData.Import(Zip(("readme.txt", "hello")), 0));
        Assert.Throws<InvalidDataException>(() => LetterboxdData.Import(Zip(("ratings.csv", "a,b\n1,2\n")), 0));
        Assert.Throws<InvalidDataException>(() => LetterboxdData.Import(new MemoryStream("not a zip"u8.ToArray()), 0));
    }

    [Fact]
    public async Task Films_on_letterboxd_are_found_through_imdb_and_series_never_are()
    {
        using var folder = new TemporaryFolder();
        using (var ratings = new LibraryRatings(folder.Path))
        {
            using var http = new HttpClient(new Datasets());
            await ratings.UpdateImdb(new Quiet(), default, false, http, new("https://imdb.test/"));
            ratings.ImportLetterboxd(Export());
        }
        // The second one reads what the first one saved.
        using var again = new LibraryRatings(folder.Path);
        var cards = again.Attach([Movie("Le fabuleux destin d'Amélie Poulain 2001"), Movie("Dune 1984"), Movie("Family holiday"), Series("The Matrix")]);
        Assert.Equal([5, null, null, null], cards.Select(c => c.Letterboxd?.Rating));
        Assert.Equal([false, true, false, false], cards.Select(c => c.Letterboxd?.Watchlist == true));
        again.RemoveLetterboxd();
        Assert.Null(again.Letterboxd);
        Assert.NotNull(again.Imdb);
    }
}
