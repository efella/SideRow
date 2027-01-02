using System.Globalization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

/// <summary>The Library page of Preferences. What it does takes effect at once, without Save.</summary>
public partial class LibraryOptions : UserControl
{
    private LibraryRatings? ratings;
    private string letterboxdProblem = "";

    public LibraryOptions()
    {
        InitializeComponent();
        ImdbCredit.Text = LibraryRatings.ImdbCredit;
        ImdbUpdate.Click += (_, _) => ratings?.StartUpdate(ImdbEpisodes.IsChecked == true);
        // Leaving the episodes out takes effect at once. Adding them needs a download.
        ImdbTitles.IsCheckedChanged += (_, _) => { if (ImdbTitles.IsChecked == true && ratings is { Updating: false }) Try(() => ratings.RemoveEpisodes()); else Refresh(); };
        ImdbCancel.Click += (_, _) => ratings?.CancelUpdate();
        ImdbCheck.IsCheckedChanged += (_, _) =>
        {
            var on = ImdbCheck.IsChecked == true;
            if (ratings == null || ratings.Check.Weekly == on) return;
            // SideRow asks when it starts, and not right away.
            Try(() => ratings.CheckWeekly(on));
        };
        ImdbDelete.Click += (_, _) => Try(() => ratings?.RemoveImdb());
        LetterboxdImport.Click += async (_, _) => await ChooseExport();
        LetterboxdRemove.Click += (_, _) => { letterboxdProblem = ""; Try(() => ratings?.RemoveLetterboxd()); };
        AttachedToVisualTree += (_, _) => { Loc.Instance.LanguageChanged += Update; if (ratings != null) ratings.Changed += Update; Update(null, EventArgs.Empty); };
        DetachedFromVisualTree += (_, _) => { Loc.Instance.LanguageChanged -= Update; if (ratings != null) ratings.Changed -= Update; };
    }

    internal void Use(LibraryRatings source)
    {
        var episodes = source.Imdb?.Episodes == true;
        (ImdbEpisodes.IsChecked, ImdbTitles.IsChecked) = (episodes, !episodes);
        ratings = source;
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ImdbStatus.Text = T("ratings.deleteFailed"); return; }
        Refresh();
    }

    // The download reports from a thread of its own.
    private void Update(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        if (ratings == null) return;
        var imdb = ratings.Imdb;
        var busy = ratings.Updating;
        ImdbStatus.Text = ratings.Waiting ? T("ratings.imdbWaiting")
            : busy ? T("ratings.imdbDownloading", ("percent", (int)(ratings.Progress * 100)))
            : imdb == null ? T("ratings.imdbOff")
            : T("ratings.imdbOn", ("count", imdb.Titles.ToString("N0", CultureInfo.CurrentCulture)), ("date", Date(imdb.Published)), ("size", $"{ratings.ImdbSize / 1048576d:0} MiB"));
        if (!busy && ratings.Problem != "") ImdbStatus.Text = imdb == null ? T(ratings.Problem) : ImdbStatus.Text + "\n" + T(ratings.Problem);
        else if (!busy && imdb is { Episodes: false } && ImdbEpisodes.IsChecked == true) ImdbStatus.Text += "\n" + T("ratings.imdbNeedsUpdate");
        else if (!busy && imdb != null && ratings.Check.Newer) ImdbStatus.Text += "\n" + T("ratings.imdbNewer");
        ImdbWeekly.IsVisible = imdb != null;
        ImdbCheck.IsChecked = ratings.Check.Weekly;
        ImdbChoice.IsEnabled = !busy;
        ImdbProgress.IsVisible = ImdbCancel.IsVisible = busy;
        ImdbProgress.Value = ratings.Progress;
        ImdbUpdate.IsVisible = !busy;
        ImdbUpdate.Content = T(imdb == null ? "ratings.imdbDownload" : "ratings.imdbUpdate");
        ImdbDelete.IsVisible = imdb != null && !busy;

        var films = ratings.Letterboxd;
        LetterboxdRemove.IsVisible = films != null;
        LetterboxdStatus.Text = letterboxdProblem != "" ? T(letterboxdProblem)
            : films == null ? T("ratings.letterboxdOff")
            : T("ratings.letterboxdOn", ("watched", films.Films.Count(f => f.Watched)), ("rated", films.Films.Count(f => f.Rating != null)),
                ("watchlist", films.Films.Count(f => f.Watchlist)), ("date", Date(DateTimeOffset.FromUnixTimeMilliseconds(films.Imported))));
    }

    private static string Date(DateTimeOffset time) => time.LocalDateTime.ToString("d", CultureInfo.CurrentCulture);

    private async Task ChooseExport()
    {
        if (ratings == null || TopLevel.GetTopLevel(this) is not { } window) return;
        letterboxdProblem = "";
        try
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new()
            {
                Title = T("ratings.letterboxdPick"),
                FileTypeFilter = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"], AppleUniformTypeIdentifiers = ["public.zip-archive"], MimeTypes = ["application/zip"] }]
            });
            if (files.Count == 0) { Refresh(); return; }
            await using var zip = await files[0].OpenReadAsync();
            await Task.Run(() => ratings.ImportLetterboxd(zip));
        }
        catch (InvalidDataException) { letterboxdProblem = "ratings.letterboxdWrong"; }
        catch (Exception) { letterboxdProblem = "ratings.letterboxdFailed"; }
        Refresh();
    }
}
