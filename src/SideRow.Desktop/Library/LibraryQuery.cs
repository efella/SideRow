using System.Globalization;

namespace SideRow.Desktop;

internal enum LibraryStatus { All, Unwatched, InProgress, Watched }
internal enum LibrarySort { RecentlyWatched, RecentlyAdded, Title, Year, ImdbRating, LetterboxdRating }
internal enum LetterboxdFilter { All, Watchlist, NotWatched }

/// <summary>What the Library shows, and in which order.</summary>
internal sealed record LibraryQuery(
    string Category = "All",
    string Text = "",
    LibraryStatus Status = LibraryStatus.All,
    LibrarySort Sort = LibrarySort.RecentlyWatched,
    int? Decade = null,
    string? Genre = null,
    double MinRating = 0,
    LetterboxdFilter Letterboxd = LetterboxdFilter.All)
{
    /// <summary>How many of the filters behind the Filters button are on.</summary>
    public int MoreFilters => (Decade != null ? 1 : 0) + (Genre != null ? 1 : 0) + (MinRating > 0 ? 1 : 0) + (Letterboxd != LetterboxdFilter.All ? 1 : 0);
    public bool Narrowed => Category != "All" || Text.Length > 0 || Status != LibraryStatus.All || MoreFilters > 0;

    public LibraryCard[] Apply(IEnumerable<LibraryCard> cards)
    {
        var words = MediaTitle.Normalize(Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = cards.Where(card => Matches(card) && card.Finds(words));
        var titles = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        // Cards without the value come last.
        var sorted = Sort switch
        {
            LibrarySort.RecentlyAdded => found.OrderByDescending(c => c.Added),
            LibrarySort.Title => found.OrderBy(c => c.Title, titles),
            LibrarySort.Year => found.OrderByDescending(c => c.ReleaseYear ?? 0),
            LibrarySort.ImdbRating => found.OrderByDescending(c => c.Imdb?.Rating ?? 0).ThenByDescending(c => c.Imdb?.Votes ?? 0),
            LibrarySort.LetterboxdRating => found.OrderByDescending(c => c.Letterboxd?.Rating ?? 0),
            _ => found.OrderByDescending(c => c.LatestUpdated)
        };
        return sorted.ThenBy(c => c.Title, titles).ToArray();
    }

    private bool Matches(LibraryCard card) =>
        (Category switch
        {
            "Series" => card.Kind == LibraryKind.Series,
            "Movies" => card.Kind == LibraryKind.Movie,
            "Downloads" => card.IsDownload,
            _ => true
        })
        && (Status == LibraryStatus.All || card.Status == Status)
        && (Decade == null || card.ReleaseYear / 10 * 10 == Decade)
        && (Genre == null || card.Imdb?.Genres.Contains(Genre) == true)
        && (MinRating <= 0 || card.Imdb?.Rating >= MinRating)
        && (Letterboxd switch
        {
            LetterboxdFilter.Watchlist => card.Letterboxd?.Watchlist == true,
            // Letterboxd is for films. One that is missing from the export was not watched there either.
            LetterboxdFilter.NotWatched => card.Kind == LibraryKind.Movie && card.Letterboxd?.Watched != true,
            _ => true
        });
}
