using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private ThumbnailService thumbnails = null!;
    private LibrarySnapshot librarySnapshot = new([], [], [], []);
    private string libraryFilter = "All";
    private string[] libraryKnownPaths = [];
    private CancellationTokenSource? libraryScanCts;
    private CancellationTokenSource? libraryThumbCts;
    private static readonly IBrush cardBrush = Brush.Parse("#19191C");
    private static readonly IBrush cardBorderBrush = Brush.Parse("#2D2D32");
    private static readonly IBrush cardHoverBrush = Brush.Parse("#232327");
    private static readonly IBrush thumbPlaceholderBrush = Brush.Parse("#121215");
    private static readonly IBrush amberBrush = Brush.Parse("#E59A38");
    private static readonly IBrush amberTintBrush = Brush.Parse("#392D1E");
    private static readonly IBrush mutedTextBrush = Brush.Parse("#9A9FA8");
    private static readonly IBrush badgeBgBrush = Brush.Parse("#CC141416");
    private static readonly IBrush progressTrackBrush = Brush.Parse("#33FFFFFF");

    private void SetupLibrary()
    {
        thumbnails = new ThumbnailService(ToolPlatform.ThumbsRoot, () => toolDiscovery);
        Closed += (_, _) =>
        {
            libraryScanCts?.Cancel();
            libraryThumbCts?.Cancel();
            thumbnails.Dispose();
        };

        AddLibraryEmptyButton.Click += async (_, _) => await AddLibraryFolderAsync();
        LibAddFolderButton.Click += async (_, _) => await AddLibraryFolderAsync();
        LibOpenFileButton.Click += async (_, _) => await Pick(false);
        LibOpenFolderButton.Click += async (_, _) => await PickFolder();
        LibRoomButton.Click += (_, _) => ShowInspector(0);
        LibRefreshButton.Click += (_, _) => RefreshLibrary();
        LibFoldersButton.Click += (_, _) => ShowLibraryFoldersFlyout();
        HomeMenu.Click += (_, _) => ReturnToLibrary();

        foreach (var (pill, name) in new[]
        {
            (FilterAll, "All"), (FilterSeries, "Series"),
            (FilterMovies, "Movies"), (FilterDownloads, "Downloads")
        })
        {
            pill.Click += (_, _) =>
            {
                libraryFilter = name;
                UpdateFilterPills();
                RenderLibraryGrid();
            };
        }

        UpdateFilterPills();
        if (useHistory)
            RefreshLibrary();
    }

    private string[] EffectiveDownloadRoots()
    {
        var roots = new List<string>(prefs.DownloadRoots ?? []);
        if (!string.IsNullOrWhiteSpace(prefs.Folder))
            roots.Add(prefs.Folder);
        return roots
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
    }

    private async Task AddLibraryFolderAsync()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "Add library folder",
                AllowMultiple = false
            });
            if (closed || folders.FirstOrDefault()?.TryGetLocalPath() is not string dir) return;
            var updated = DownloadOrganizer.MergeRoot(prefs.LibraryFolders, dir);
            SaveSettings(prefs with { LibraryFolders = updated });
            RefreshLibrary();
        }
        catch (Exception) { Notice("Could not open the folder picker."); }
    }

    private void RemoveLibraryFolder(string folder)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var updated = (prefs.LibraryFolders ?? []).Where(p => !comparer.Equals(p, folder)).ToArray();
        SaveSettings(prefs with { LibraryFolders = updated });
        RefreshLibrary();
    }

    private void ShowLibraryFoldersFlyout()
    {
        var panel = new StackPanel { Spacing = 8, Width = 340, Margin = new Thickness(4) };
        panel.Children.Add(new TextBlock { Text = "Library folders", FontWeight = FontWeight.SemiBold, FontSize = 14 });

        var userFolders = prefs.LibraryFolders ?? [];
        if (userFolders.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No custom folders added yet.",
                FontSize = 12,
                Foreground = mutedTextBrush
            });
        }
        else
        {
            foreach (var folder in userFolders)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                var text = new TextBlock
                {
                    Text = folder,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(text, folder);
                var remove = new Button { Content = "Remove", FontSize = 11, Padding = new Thickness(8, 3) };
                remove.Classes.Add("flat");
                remove.Click += (_, _) =>
                {
                    RemoveLibraryFolder(folder);
                    (LibFoldersButton.Flyout as Flyout)?.Hide();
                };
                Grid.SetColumn(remove, 1);
                row.Children.Add(text);
                row.Children.Add(remove);
                panel.Children.Add(row);
            }
        }

        var downloads = EffectiveDownloadRoots()
            .Where(Directory.Exists)
            .Select(p => DownloadOrganizer.IsManagedRoot(p) ? p : DownloadOrganizer.ResolveManagedRoot(p))
            .Where(Directory.Exists)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        if (downloads.Length > 0)
        {
            panel.Children.Add(new Separator());
            panel.Children.Add(new TextBlock { Text = "Managed downloads", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = mutedTextBrush });
            foreach (var dl in downloads)
            {
                var text = new TextBlock
                {
                    Text = dl,
                    FontSize = 11,
                    Foreground = mutedTextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                ToolTip.SetTip(text, dl);
                panel.Children.Add(text);
            }
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var addBtn = new Button { Content = "+ Add folder", Padding = new Thickness(10, 4) };
        addBtn.Classes.Add("primary");
        addBtn.Click += async (_, _) =>
        {
            (LibFoldersButton.Flyout as Flyout)?.Hide();
            await AddLibraryFolderAsync();
        };
        var refreshBtn = new Button { Content = "Refresh", Padding = new Thickness(10, 4) };
        refreshBtn.Click += (_, _) =>
        {
            (LibFoldersButton.Flyout as Flyout)?.Hide();
            RefreshLibrary();
        };
        actions.Children.Add(addBtn);
        actions.Children.Add(refreshBtn);
        panel.Children.Add(actions);

        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedRight };
        LibFoldersButton.Flyout = flyout;
        flyout.ShowAt(LibFoldersButton);
    }

    private void RefreshLibrary()
    {
        if (closed) return;
        libraryScanCts?.Cancel();
        var cts = libraryScanCts = new CancellationTokenSource();
        var userFolders = (prefs.LibraryFolders ?? []).ToArray();
        var dlRoots = EffectiveDownloadRoots();
        var hasUserFolders = userFolders.Length > 0;

        _ = Task.Run(async () =>
        {
            try
            {
                var snapshot = await LibraryService.ScanAsync(userFolders, dlRoots, ProgressDetailsOf, cts.Token);
                if (cts.IsCancellationRequested || closed) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cts.IsCancellationRequested || closed) return;
                    librarySnapshot = snapshot;
                    episodeLookup.UpdateEntries(snapshot.AllEntries);
                    var populated = hasUserFolders || snapshot.Cards.Length > 0;
                    EmptyHero.IsVisible = !populated;
                    LibraryView.IsVisible = populated;
                    if (populated)
                        RenderLibraryGrid();
                    if (snapshot.AllEntries.Length > 0)
                        IndexLibrary(snapshot.AllEntries.Select(e => e.Path).ToArray());
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }, cts.Token);
    }

    private void UpdateFilterPills()
    {
        foreach (var (pill, name) in new[]
        {
            (FilterAll, "All"), (FilterSeries, "Series"),
            (FilterMovies, "Movies"), (FilterDownloads, "Downloads")
        })
        {
            var active = string.Equals(libraryFilter, name, StringComparison.Ordinal);
            pill.Background = active ? amberTintBrush : cardBrush;
            pill.BorderBrush = active ? amberBrush : cardBorderBrush;
            pill.Foreground = active ? amberBrush : Brushes.LightGray;
        }
    }

    private void ResetLibraryThumbCts()
    {
        libraryThumbCts?.Cancel();
        libraryThumbCts = new CancellationTokenSource();
    }

    private void RenderContinueWatching()
    {
        ContinueRow.Children.Clear();
        var items = librarySnapshot.ContinueWatching;
        ContinueSection.IsVisible = items.Length > 0;
        if (items.Length == 0) return;

        var token = libraryThumbCts?.Token ?? CancellationToken.None;
        foreach (var item in items)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            var playGlyph = new Avalonia.Controls.Shapes.Path
            {
                Data = (Geometry)this.FindResource("PlayIcon")!,
                Fill = amberBrush,
                Width = 18,
                Height = 20,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.65
            };
            var thumbBox = new Grid { Width = 248, Height = 140, Background = thumbPlaceholderBrush };
            thumbBox.Children.Add(playGlyph);
            thumbBox.Children.Add(image);

            var badge = new Border
            {
                Background = badgeBgBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = item.Badge, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
            };
            thumbBox.Children.Add(badge);

            var fraction = item.Duration > 0 ? Math.Clamp((double)item.Position / item.Duration, 0.02, 1.0) : 0.25;
            var barTrack = new Border
            {
                Height = 3,
                Background = progressTrackBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 1,
                    Value = fraction,
                    Height = 3,
                    MinHeight = 3,
                    Background = Brushes.Transparent,
                    Foreground = amberBrush,
                    BorderThickness = new Thickness(0)
                }
            };
            thumbBox.Children.Add(barTrack);

            var thumbBorder = new Border
            {
                CornerRadius = new CornerRadius(5, 5, 0, 0),
                ClipToBounds = true,
                Child = thumbBox
            };

            var timeText = item.Duration > 0
                ? $"{Clock(item.Position, item.Duration >= 3600000)} / {Clock(item.Duration, item.Duration >= 3600000)}"
                : Clock(item.Position, item.Position >= 3600000);
            var info = new StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(10, 8),
                Children =
                {
                    new TextBlock { Text = item.Title, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = timeText, FontSize = 11, Foreground = mutedTextBrush }
                }
            };

            var card = new Button
            {
                Width = 248,
                Padding = new Thickness(0),
                Background = cardBrush,
                BorderBrush = cardBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Children = { thumbBorder, info } }
            };
            var captured = item;
            card.Click += async (_, _) => await OpenLibraryPathAsync(captured.Path, null);
            card.PointerEntered += (_, _) => card.Background = cardHoverBrush;
            card.PointerExited += (_, _) => card.Background = cardBrush;
            ContinueRow.Children.Add(card);

            _ = LoadImageAsync(image, playGlyph, item.Path, preferFolderArtwork: true, showRoot: null, token);
        }
    }

    private void RenderLibraryGrid()
    {
        ResetLibraryThumbCts();
        RenderContinueWatching();
        LibraryGrid.Children.Clear();
        var filtered = librarySnapshot.Cards.Where(card => libraryFilter switch
        {
            "Series" => card.Kind == LibraryKind.Series,
            "Movies" => card.Kind == LibraryKind.Movie,
            "Downloads" => card.IsDownload,
            _ => true
        }).ToArray();

        LibraryEmptyFilter.IsVisible = filtered.Length == 0;
        LibraryEmptyFilter.Text = libraryFilter == "Downloads"
            ? "No downloaded movies or series yet."
            : librarySnapshot.Cards.Length == 0
                ? "No supported videos found in your library folders."
                : $"No {libraryFilter.ToLowerInvariant()} in your library.";

        var token = libraryThumbCts?.Token ?? CancellationToken.None;
        foreach (var item in filtered)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            var playGlyph = new Avalonia.Controls.Shapes.Path
            {
                Data = (Geometry)this.FindResource("PlayIcon")!,
                Fill = amberBrush,
                Width = 20,
                Height = 22,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.55
            };
            var thumbBox = new Grid { Width = 236, Height = 133, Background = thumbPlaceholderBrush };
            thumbBox.Children.Add(playGlyph);
            thumbBox.Children.Add(image);

            var badgeLabel = item.Kind == LibraryKind.Series
                ? (item.SeasonCount > 1 ? $"{item.SeasonCount} Seasons" : $"{item.EpisodeCount} Eps")
                : item.IsDownload ? "Downloaded" : "Movie";
            thumbBox.Children.Add(new Border
            {
                Background = badgeBgBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = badgeLabel, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
            });

            if (item.ResumePosition > 0 && item.ResumeDuration > 0)
            {
                thumbBox.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 1,
                    Value = Math.Clamp((double)item.ResumePosition / item.ResumeDuration, 0.02, 1.0),
                    Height = 3,
                    MinHeight = 3,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Background = progressTrackBrush,
                    Foreground = amberBrush,
                    BorderThickness = new Thickness(0)
                });
            }

            var thumbBorder = new Border
            {
                CornerRadius = new CornerRadius(5, 5, 0, 0),
                ClipToBounds = true,
                Child = thumbBox
            };

            var info = new StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(10, 8),
                Children =
                {
                    new TextBlock { Text = item.Title, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = item.Subtitle, FontSize = 11, Foreground = mutedTextBrush, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };

            var card = new Button
            {
                Width = 236,
                Margin = new Thickness(0, 0, 12, 12),
                Padding = new Thickness(0),
                Background = cardBrush,
                BorderBrush = cardBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Children = { thumbBorder, info } }
            };
            var captured = item;
            card.Click += async (_, _) => await OpenLibraryPathAsync(captured.PrimaryPath, captured.AllVideoPaths);
            card.PointerEntered += (_, _) => card.Background = cardHoverBrush;
            card.PointerExited += (_, _) => card.Background = cardBrush;
            LibraryGrid.Children.Add(card);

            _ = LoadImageAsync(image, playGlyph, item.PrimaryPath, preferFolderArtwork: true, item.ArtworkRoot, token);
        }
    }

    private async Task LoadImageAsync(Image target, Control placeholder, string mediaPath,
        bool preferFolderArtwork, string? showRoot, CancellationToken ct)
    {
        try
        {
            var bitmap = await thumbnails.LoadBitmapAsync(mediaPath, preferFolderArtwork, showRoot, ct);
            if (bitmap == null || ct.IsCancellationRequested || closed) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || closed) return;
                target.Source = bitmap;
                placeholder.IsVisible = false;
            });
        }
        catch (Exception) { }
    }

    private async Task OpenLibraryPathAsync(string path, string[]? knownPaths)
    {
        if (closed || !File.Exists(path))
        {
            Notice("This file is no longer available.");
            RefreshLibrary();
            return;
        }
        try
        {
            var file = await StorageProvider.TryGetFileFromPathAsync(path);
            if (closed || file == null) return;
            libraryKnownPaths = knownPaths ?? librarySnapshot.AllEntries.Select(e => e.Path).ToArray();
            OpenFiles([file]);
            if (loaded && movie == path && knownPaths is { Length: > 0 })
                SetLocalQueue(knownPaths, path);
        }
        catch (Exception) { Notice("Unable to open this file."); }
    }

    private void ReturnToLibrary()
    {
        if (closed || peer != null) return;
        SavePlayback();
        HideDrawer();
        ResetNext();
        player.Stop();
        ReleasePlaybackMedia(player);
        movie = "";
        queue = [];
        currentIndex = -1;
        detectedSeasons = [];
        activeSeasonIndex = -1;
        sidecars.Clear();
        audioSidecars.Clear();
        Video.IsVisible = false;
        EmptyState.IsVisible = true;
        SetLoaded(false);
        Title = "Watch Together";
        UpdateSeriesUi();
        if (useHistory) RefreshLibrary();
    }
}
