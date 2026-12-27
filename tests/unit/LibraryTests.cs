namespace SideRow.Desktop.Tests;

public class LibraryTests
{
    private const long Length = 3_000_000;

    private static SeriesEpisodeInfo Episode(int season, int number, bool watched = false, long updated = 0, long position = 0) =>
        new($"/s/S{season:00}E{number:00}.mkv", $"S{season:00}E{number:00}", "", "", season, number, false, position, Length, watched, updated);

    private static LibraryCard Card(string title, LibraryKind kind = LibraryKind.Movie, int episodes = 1, int watched = 0, long position = 0, string? path = null) =>
        new(title, kind, title, "", path ?? $"/films/{title}.mkv", null, false, 0, episodes, [path ?? $"/films/{title}.mkv"], 0, position, position > 0 ? Length : 0, watched);

    private static string[] Titles(LibraryQuery query, params LibraryCard[] cards) => query.Apply(cards).Select(c => c.Title).ToArray();

    // ---- Up next ----

    [Fact]
    public void A_series_left_between_two_episodes_offers_the_next_one()
    {
        SeriesEpisodeInfo[] season = [Episode(1, 1, true, 10), Episode(1, 2, true, 20), Episode(1, 3), Episode(1, 4)];
        Assert.Equal(("S01E03", 20), (SeriesDetailLogic.UpNext(season)!.Value.Episode.Token, SeriesDetailLogic.UpNext(season)!.Value.Since));
    }

    [Fact]
    public void The_next_season_follows_the_last_episode_of_a_season() =>
        Assert.Equal("S02E01", SeriesDetailLogic.UpNext([Episode(1, 1, true, 10), Episode(1, 2, true, 20), Episode(2, 1), Episode(2, 2)])!.Value.Episode.Token);

    [Fact]
    public void An_episode_in_progress_is_a_resume_and_not_up_next()
    {
        Assert.Null(SeriesDetailLogic.UpNext([Episode(1, 1, true, 10), Episode(1, 2, position: 900_000, updated: 20), Episode(1, 3)]));
        Assert.Null(SeriesDetailLogic.UpNext([Episode(1, 1, true, 10), Episode(1, 2), Episode(1, 3, position: 900_000, updated: 20)]));
        // The one left half way is older than the episode that was finished last.
        Assert.Equal("S01E04", SeriesDetailLogic.UpNext([Episode(1, 1, position: 900_000, updated: 5), Episode(1, 2), Episode(1, 3, true, 20), Episode(1, 4)])!.Value.Episode.Token);
    }

    [Fact]
    public void Nothing_is_next_in_a_new_or_a_finished_series()
    {
        Assert.Null(SeriesDetailLogic.UpNext([Episode(1, 1), Episode(1, 2)]));
        Assert.Null(SeriesDetailLogic.UpNext([Episode(1, 1, true, 10), Episode(1, 2, true, 20)]));
        // An earlier one that was skipped is not the next one.
        Assert.Null(SeriesDetailLogic.UpNext([Episode(1, 1), Episode(1, 2, true, 20)]));
        Assert.Null(SeriesDetailLogic.UpNext([]));
    }

    [Fact]
    public void A_second_copy_of_a_watched_episode_is_skipped()
    {
        var copy = Episode(1, 2) with { Path = "/s/copy/S01E02.mkv" };
        Assert.Equal("S01E03", SeriesDetailLogic.UpNext([Episode(1, 1, true, 10), Episode(1, 2, true, 20), copy, Episode(1, 3)])!.Value.Episode.Token);
    }

    [Fact]
    public void A_series_removed_from_the_row_comes_back_after_another_episode()
    {
        SeriesEpisodeInfo[] season = [Episode(1, 1, true, 10), Episode(1, 2), Episode(1, 3)];
        Assert.Null(SeriesDetailLogic.UpNext(season, hiddenAt: 15));
        season[1] = Episode(1, 2, true, 30);
        Assert.Equal("S01E03", SeriesDetailLogic.UpNext(season, hiddenAt: 15)!.Value.Episode.Token);
    }

    [Fact]
    public void A_scan_shows_resumes_and_up_next_in_one_row()
    {
        using var folder = new TemporaryFolder();
        for (var i = 1; i <= 3; i++) { folder.File($"Dark/Dark.S01E0{i}.mkv"); folder.File($"Lost/Lost.S01E0{i}.mkv"); folder.File($"Fargo/Fargo.S01E0{i}.mkv"); }
        folder.File("Heat.1995.mkv");
        var history = new Dictionary<string, (long, long, bool, long)>
        {
            ["Dark.S01E01.mkv"] = (0, Length, true, 100), ["Dark.S01E02.mkv"] = (0, Length, true, 200),
            ["Lost.S01E01.mkv"] = (0, Length, true, 300), ["Lost.S01E02.mkv"] = (1_000_000, Length, false, 400),
            ["Fargo.S01E01.mkv"] = (0, Length, true, 1), ["Fargo.S01E02.mkv"] = (0, Length, true, 2), ["Fargo.S01E03.mkv"] = (0, Length, true, 3)
        };
        var scan = LibraryService.Scan([folder.Path], [], path => history.GetValueOrDefault(Path.GetFileName(path)));
        Assert.Equal([("Lost", "S01E02", false), ("Dark", "S01E03", true)], scan.ContinueWatching.Select(i => (i.Title, i.Badge, i.IsUpNext)));
        Assert.Equal(["Dark InProgress", "Fargo Watched", "Heat 1995 Unwatched", "Lost InProgress"], scan.Cards.Select(c => $"{c.Title} {c.Status}").Order());
        Assert.All(scan.Cards, card => Assert.True(card.Added > 0));
    }

    // ---- Search, filters and sorting ----

    [Fact]
    public void Search_finds_titles_and_file_names_without_accents_or_order()
    {
        LibraryCard[] cards = [Card("Amélie 2001"), Card("Se7en"), Card("Spider-Man", path: "/films/spiderman.web-dl.mkv")];
        Assert.Equal(["Amélie 2001"], Titles(new(Text: "2001 amelie"), cards));
        Assert.Equal(["Spider-Man"], Titles(new(Text: "WEB dl"), cards));
        Assert.Equal(3, Titles(new(Text: "  "), cards).Length);
        Assert.Empty(Titles(new(Text: "amelie se7en"), cards));
    }

    [Fact]
    public void Watch_status_splits_the_library_into_three()
    {
        LibraryCard[] cards = [Card("New"), Card("Half", position: 900_000), Card("Seen", watched: 1), Card("Some", LibraryKind.Series, 8, 3), Card("All", LibraryKind.Series, 8, 8)];
        Assert.Equal(["New"], Titles(new(Status: LibraryStatus.Unwatched), cards));
        Assert.Equal(["Half", "Some"], Titles(new(Status: LibraryStatus.InProgress), cards));
        Assert.Equal(["All", "Seen"], Titles(new(Status: LibraryStatus.Watched), cards));
        Assert.Equal(["All"], Titles(new("Series", Status: LibraryStatus.Watched), cards));
    }

    private static ImdbTitle Rated(double rating, int year, params string[] genres) => new(1, false, "", "", year, rating, 5000, genres);

    [Fact]
    public void Sorting_puts_cards_without_the_value_last()
    {
        LibraryCard[] cards =
        [
            Card("Film 10") with { Added = 1, LatestUpdated = 5, Imdb = Rated(7.1, 1999), Letterboxd = new("a", 1999, true, false, 5) },
            Card("Film 9") with { Added = 3, LatestUpdated = 0, Imdb = Rated(8.4, 2010) },
            Card("Film 11") with { Added = 2, LatestUpdated = 9, Letterboxd = new("b", null, true, false, 3.5) }
        ];
        Assert.Equal(["Film 11", "Film 10", "Film 9"], Titles(new(), cards));
        Assert.Equal(["Film 9", "Film 11", "Film 10"], Titles(new(Sort: LibrarySort.RecentlyAdded), cards));
        Assert.Equal(["Film 9", "Film 10", "Film 11"], Titles(new(Sort: LibrarySort.Title), cards));
        Assert.Equal(["Film 9", "Film 10", "Film 11"], Titles(new(Sort: LibrarySort.Year), cards));
        Assert.Equal(["Film 9", "Film 10", "Film 11"], Titles(new(Sort: LibrarySort.ImdbRating), cards));
        Assert.Equal(["Film 10", "Film 11", "Film 9"], Titles(new(Sort: LibrarySort.LetterboxdRating), cards));
    }

    [Fact]
    public void Filters_use_imdb_and_letterboxd()
    {
        LibraryCard[] cards =
        [
            Card("A") with { Imdb = Rated(8.1, 1994, "Drama"), Letterboxd = new("A", 1994, Watched: true) },
            Card("B") with { Imdb = Rated(6.4, 1999, "Comedy", "Drama"), Letterboxd = new("B", 1999, Watchlist: true) },
            Card("C"), Card("D", LibraryKind.Series)
        ];
        Assert.Equal(["A", "B"], Titles(new(Genre: "Drama"), cards));
        Assert.Equal(["A"], Titles(new(MinRating: 7), cards));
        Assert.Equal(["A", "B"], Titles(new(Decade: 1990), cards));
        Assert.Equal(["B"], Titles(new(Letterboxd: LetterboxdFilter.Watchlist), cards));
        Assert.Equal(["B", "C"], Titles(new(Letterboxd: LetterboxdFilter.NotWatched), cards));
        Assert.Equal(2, new LibraryQuery(Genre: "Drama", MinRating: 7).MoreFilters);
    }
}
