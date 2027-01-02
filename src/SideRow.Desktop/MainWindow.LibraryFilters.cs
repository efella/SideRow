using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed record LibraryChoice<TValue>(string Label, TValue Value)
    {
        public override string ToString() => Label;
    }

    private LibraryRatings? libraryRatings;
    // A test can choose its own folder after the window was made.
    private LibraryRatings Ratings
    {
        get
        {
            var folder = Path.Combine(OwnFolder(ToolPlatform.DataRoot), "library");
            if (libraryRatings?.Folder == folder) return libraryRatings;
            libraryRatings?.Dispose();
            libraryRatings = new(folder) { Busy = () => playingOrSending };
            libraryRatings.DataChanged += (_, _) => Dispatcher.UIThread.Post(RefreshLibrary);
            return libraryRatings;
        }
    }

    // Read by the download of the ratings, which has a thread of its own.
    private volatile bool playingOrSending;

    private void NotePlayingOrSending() =>
        playingOrSending = loaded && player.State is VLCState.Opening or VLCState.Buffering or VLCState.Playing ||
            subtitleTransferActive || transfer.State is "preparing" or "moving" or "checking";

    private LibraryQuery libraryQuery = new();
    private bool fillingLibraryFilters;
    private readonly DispatcherTimer librarySearchDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };

    private void SetupLibraryFilters()
    {
        Closed += (_, _) => libraryRatings?.Dispose();
        Opened += (_, _) => { if (settingsEnabled) _ = Ratings.AskForNewer(DateTimeOffset.UtcNow); };
        libraryQuery = libraryQuery with { Sort = Enum.TryParse<LibrarySort>(prefs.LibrarySort, out var sort) ? sort : LibrarySort.RecentlyWatched };
        librarySearchDelay.Tick += (_, _) =>
        {
            librarySearchDelay.Stop();
            ShowLibrary(libraryQuery with { Text = LibrarySearchBox.Text?.Trim() ?? "" });
        };
        LibrarySearchBox.TextChanged += (_, _) => { librarySearchDelay.Stop(); librarySearchDelay.Start(); };
        LibraryStatusBox.SelectionChanged += (_, _) => Choose<LibraryStatus>(LibraryStatusBox, value => libraryQuery with { Status = value });
        LibraryYearBox.SelectionChanged += (_, _) => Choose<int?>(LibraryYearBox, value => libraryQuery with { Decade = value });
        LibraryGenreBox.SelectionChanged += (_, _) => Choose<string?>(LibraryGenreBox, value => libraryQuery with { Genre = value });
        LibraryRatingBox.SelectionChanged += (_, _) => Choose<double>(LibraryRatingBox, value => libraryQuery with { MinRating = value });
        LibraryLetterboxdBox.SelectionChanged += (_, _) => Choose<LetterboxdFilter>(LibraryLetterboxdBox, value => libraryQuery with { Letterboxd = value });
        LibrarySortBox.SelectionChanged += (_, _) => Choose<LibrarySort>(LibrarySortBox, value =>
        {
            SaveSettings(prefs with { LibrarySort = value.ToString() });
            return libraryQuery with { Sort = value };
        });
        LibraryClearFilters.Click += (_, _) => ClearLibraryFilters();
        LibraryEmptyClear.Click += (_, _) => ClearLibraryFilters();
        LibraryAddRatings.Click += async (_, _) =>
        {
            LibraryFiltersButton.Flyout?.Hide();
            await Settings("library");
        };
        foreach (var credit in new[] { ImdbCreditLink, SeriesImdbCredit })
        {
            credit.Content = LibraryRatings.ImdbCredit;
            credit.Click += (_, _) => OpenWebPage("https://www.imdb.com");
        }
        FillLibraryFilters();
    }

    private async void OpenWebPage(string url)
    {
        try { await Launcher.LaunchUriAsync(new Uri(url)); }
        catch (Exception) { }
    }

    private void Choose<TValue>(ComboBox box, Func<TValue, LibraryQuery> query)
    {
        if (!fillingLibraryFilters && box.SelectedItem is LibraryChoice<TValue> choice) ShowLibrary(query(choice.Value));
    }

    private void ClearLibraryFilters()
    {
        librarySearchDelay.Stop();
        LibrarySearchBox.Text = "";
        librarySearchDelay.Stop();
        libraryQuery = new() { Sort = libraryQuery.Sort };
        UpdateFilterTabs();
        FillLibraryFilters();
        RenderLibraryGrid();
    }

    private void ShowLibrary(LibraryQuery query)
    {
        if (query == libraryQuery) return;
        libraryQuery = query;
        ShowFilterState();
        RenderLibraryGrid();
    }

    private void ShowFilterState()
    {
        LibraryFiltersButton.Content = libraryQuery.MoreFilters is > 0 and var count ? T("library.filtersCount", ("count", count)) : T("library.filters");
        LibraryClearFilters.IsVisible = libraryQuery.MoreFilters > 0 || libraryQuery.Status != LibraryStatus.All;
    }

    /// <summary>Lists only what the Library has. Called after a scan and when the language changes.</summary>
    private void FillLibraryFilters()
    {
        fillingLibraryFilters = true;
        var cards = librarySnapshot.Cards;
        var imdb = cards.Any(c => c.Imdb != null);
        var letterboxd = Ratings.Letterboxd != null;

        TValue Fill<TValue>(ComboBox box, TValue chosen, params LibraryChoice<TValue>[] choices)
        {
            box.ItemsSource = choices;
            // A choice that is gone falls back to the first one, which shows everything.
            var selected = choices.FirstOrDefault(c => EqualityComparer<TValue>.Default.Equals(c.Value, chosen)) ?? choices[0];
            box.SelectedItem = selected;
            return selected.Value;
        }

        var status = Fill(LibraryStatusBox, libraryQuery.Status, new(T("library.statusAll"), LibraryStatus.All), new(T("library.statusUnwatched"), LibraryStatus.Unwatched),
            new(T("library.statusInProgress"), LibraryStatus.InProgress), new(T("library.watched"), LibraryStatus.Watched));
        var sorts = new List<LibraryChoice<LibrarySort>>
        {
            new(T("library.sortRecent"), LibrarySort.RecentlyWatched), new(T("library.sortAdded"), LibrarySort.RecentlyAdded),
            new(T("library.sortTitle"), LibrarySort.Title), new(T("library.sortYear"), LibrarySort.Year)
        };
        if (imdb) sorts.Add(new(T("library.sortImdb"), LibrarySort.ImdbRating));
        if (letterboxd) sorts.Add(new(T("library.sortLetterboxd"), LibrarySort.LetterboxdRating));
        var preferred = Enum.TryParse<LibrarySort>(prefs.LibrarySort, out var saved) ? saved : libraryQuery.Sort;
        var sort = Fill(LibrarySortBox, preferred, sorts.ToArray());
        var decades = cards.Select(c => c.ReleaseYear / 10 * 10).OfType<int>().Distinct().OrderDescending();
        var decade = Fill<int?>(LibraryYearBox, libraryQuery.Decade, [new(T("library.anyYear"), null), .. decades.Select(d => new LibraryChoice<int?>(Loc.Instance.Mark($"{d}–{d + 9}"), d))]);
        var genres = cards.SelectMany(c => c.Imdb?.Genres ?? []).Distinct().Select(g => new LibraryChoice<string?>(GenreName(g), g)).OrderBy(g => g.Label, StringComparer.CurrentCulture);
        var genre = Fill<string?>(LibraryGenreBox, libraryQuery.Genre, [new(T("library.anyGenre"), null), .. genres]);
        var rating = Fill(LibraryRatingBox, libraryQuery.MinRating, [new(T("library.anyRating"), 0), .. new double[] { 9, 8, 7, 6, 5 }.Select(r => new LibraryChoice<double>(T("library.ratingFrom", ("rating", r)), r))]);
        var lists = Fill(LibraryLetterboxdBox, libraryQuery.Letterboxd, new(T("library.letterboxdAll"), LetterboxdFilter.All),
            new(T("library.letterboxdWatchlist"), LetterboxdFilter.Watchlist), new(T("library.letterboxdNotWatched"), LetterboxdFilter.NotWatched));

        LibraryImdbFilters.IsVisible = imdb;
        LibraryLetterboxdFilters.IsVisible = letterboxd;
        LibraryAddRatings.IsVisible = Ratings.Imdb == null || !letterboxd;
        libraryQuery = libraryQuery with
        {
            Status = status, Sort = sort, Decade = decade, Genre = imdb ? genre : null, MinRating = imdb ? rating : 0,
            Letterboxd = letterboxd ? lists : LetterboxdFilter.All
        };
        fillingLibraryFilters = false;
        ShowFilterState();
    }

    private static string GenreName(string genre) => genre switch
    {
        "Action" => T("genre.action"), "Adult" => T("genre.adult"), "Adventure" => T("genre.adventure"), "Animation" => T("genre.animation"),
        "Biography" => T("genre.biography"), "Comedy" => T("genre.comedy"), "Crime" => T("genre.crime"), "Documentary" => T("genre.documentary"),
        "Drama" => T("genre.drama"), "Family" => T("genre.family"), "Fantasy" => T("genre.fantasy"), "Film-Noir" => T("genre.filmNoir"),
        "Game-Show" => T("genre.gameShow"), "History" => T("genre.history"), "Horror" => T("genre.horror"), "Music" => T("genre.music"),
        "Musical" => T("genre.musical"), "Mystery" => T("genre.mystery"), "News" => T("genre.news"), "Reality-TV" => T("genre.realityTv"),
        "Romance" => T("genre.romance"), "Sci-Fi" => T("genre.sciFi"), "Short" => T("genre.short"), "Sport" => T("genre.sport"),
        "Talk-Show" => T("genre.talkShow"), "Thriller" => T("genre.thriller"), "War" => T("genre.war"), "Western" => T("genre.western"),
        _ => genre
    };

    private static string ImdbRating(double rating) => "IMDb " + rating.ToString("0.0", CultureInfo.CurrentCulture);

    private static string[] RatingBadges(LibraryCard card)
    {
        var badges = new List<string>();
        if (card.Imdb is { } title) badges.Add(ImdbRating(title.Rating));
        if (card.Letterboxd?.Rating is { } stars) badges.Add("Letterboxd " + stars.ToString("0.#", CultureInfo.CurrentCulture));
        return badges.ToArray();
    }

    private static string CardSubtitle(LibraryCard card) =>
        card.Kind == LibraryKind.Movie && card.ReleaseYear is { } year && !card.Title.Contains(year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            ? Loc.Instance.Mark($"{year} · {card.Subtitle}") : card.Subtitle;
}
