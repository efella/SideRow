namespace SideRow.Desktop.Tests;

public sealed class NearbyEpisodesTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("siderow-nearby-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Put(string name, string content)
    {
        var path = Path.Combine([root, .. name.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Different lengths, like real files.
        File.WriteAllText(path, string.Concat(Enumerable.Repeat(content, 200)));
        return path;
    }

    /// <summary>What a guest knows about the episode the host moved on to.</summary>
    private async Task<LocalEpisodeQuery> Hosted(string name, string content, string title)
    {
        var file = Put("host/" + name, content);
        return new(await MediaIdentity.ComputeAsync(file, default), Episode.Parse(name).Token, title);
    }

    private static Task<NearbyEpisode?> Find(LocalEpisodeQuery wanted, string opened, string title = "") =>
        NearbyEpisodes.FindAsync(wanted, opened, title, default);

    [Fact]
    public async Task The_same_file_next_to_episode_1_is_found_by_its_content()
    {
        var wanted = await Hosted("Show.S01E02.mkv", "second", "Show — S01E02");
        var opened = Put("guest/Show.S01E01.mkv", "first");
        var next = Put("guest/Show.S01E02.mkv", "second");
        Assert.Equal(new(next, Identical: true), await Find(wanted, opened));
    }

    [Fact]
    public async Task Content_wins_over_a_better_name()
    {
        var wanted = await Hosted("Show.S01E02.mkv", "second", "Show — S01E02");
        var opened = Put("guest/Show.S01E01.mkv", "first");
        Put("guest/Show.S01E02.mkv", "another cut");
        var next = Put("guest/Show S1E2 (copy).mkv", "second");
        Assert.Equal(new(next, Identical: true), await Find(wanted, opened));
    }

    [Fact]
    public async Task Another_encode_is_found_by_show_and_episode_number()
    {
        var wanted = await Hosted("Show.S01E02.mkv", "second", "Show — S01E02");
        var opened = Put("guest/Show.S01E01.1080p.WEB-DL.mp4", "first");
        var next = Put("guest/Show.S01E02.1080p.WEB-DL.mp4", "second, encoded again");
        Put("guest/Show.S01E03.1080p.WEB-DL.mp4", "third");
        Assert.Equal(new(next, Identical: false), await Find(wanted, opened));
    }

    [Theory]
    [InlineData("Show/Season 1/Show.S01E08.mkv", "Show/Season 2/Show.S02E01.mkv")]
    [InlineData("Show S01/Show.S01E08.mkv", "Show S02/Show.S02E01.mkv")]
    [InlineData("Show/Show.S01E08.mkv", "Show/Season 2/Show.S02E01.mkv")]
    [InlineData("Show.S01E08.720p/Show.S01E08.mkv", "Show.S02E01.720p/Show.S02E01.mkv")]
    public async Task The_next_season_is_found_in_a_sibling_folder(string first, string second)
    {
        var wanted = await Hosted("Show.S02E01.mkv", "season two", "Show — S02E01");
        var opened = Put("guest/" + first, "finale");
        var next = Put("guest/" + second, "season two, encoded again");
        Assert.Equal(new(next, Identical: false), await Find(wanted, opened));
    }

    [Fact]
    public async Task A_different_show_with_the_same_episode_number_is_left_alone()
    {
        var wanted = await Hosted("Show.S01E02.mkv", "second", "Show — S01E02");
        var opened = Put("guest/Show.S01E01.mkv", "first");
        Put("guest/Something.Else.S01E02.mkv", "unrelated");
        Assert.Null(await Find(wanted, opened));
    }

    [Fact]
    public async Task A_show_the_two_named_differently_still_continues_once_episode_1_matched()
    {
        var wanted = await Hosted("Original.Title.S01E02.mkv", "second", "Original Title — S01E02");
        var opened = Put("guest/Translated.Name.S01E01.mkv", "first");
        var next = Put("guest/Translated.Name.S01E02.mkv", "second, encoded again");
        Assert.Null(await Find(wanted, opened));
        Assert.Equal(new(next, Identical: false), await Find(wanted, opened, "Original Title — S01E01"));
    }

    [Fact]
    public async Task A_movie_never_starts_a_search()
    {
        var wanted = await Hosted("Movie.mkv", "movie", "Movie");
        var opened = Put("guest/Other.mkv", "other");
        Put("guest/Movie.mkv", "movie");
        Assert.Null(await Find(wanted, opened));
    }
}
