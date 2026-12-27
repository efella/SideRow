using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private ThumbnailService thumbnails = null!;
    private LibrarySnapshot librarySnapshot = new([], [], [], []);
    private string[] libraryKnownPaths = [];
    private CancellationTokenSource? libraryScanCts;
    private CancellationTokenSource? libraryThumbCts;
    private static readonly IBrush cardBrush = Brush.Parse("#19191C");
    private static readonly IBrush cardBorderBrush = Brush.Parse("#2D2D32");
    private static readonly IBrush cardHoverBrush = Brush.Parse("#222226");
    private static readonly IBrush cardHoverBorderBrush = Brush.Parse("#80E59A38");
    private static readonly IBrush thumbPlaceholderBrush = Brush.Parse("#121215");
    private static readonly IBrush amberBrush = Brush.Parse("#E59A38");
    private static readonly IBrush amberTintBrush = Brush.Parse("#392D1E");
    private static readonly IBrush mutedTextBrush = Brush.Parse("#9A9FA8");
    private static readonly IBrush badgeBgBrush = Brush.Parse("#88101014");
    private static readonly IBrush badgeBorderBrush = Brush.Parse("#2BFFFFFF");
    private static readonly IBrush badgeTextBrush = Brush.Parse("#E6E9EE");
    private static readonly IBrush progressTrackBrush = Brush.Parse("#A6000000");
    private static readonly IBrush playOverlayBgBrush = Brush.Parse("#BD121216");
    private static readonly IBrush playOverlayBorderBrush = Brush.Parse("#55E59A38");
    private static readonly IBrush moreHoverBrush = Brush.Parse("#2E2E36");
    private static readonly IBrush thumbGradientBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0.45, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1.0, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#00000000"), 0),
            new GradientStop(Color.Parse("#8C000000"), 1),
        }
    };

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
        LibraryHeaderButton.Click += (_, _) => ReturnToLibrary();
        LibraryMenu.Click += (_, _) => ReturnToLibrary();

        foreach (var (tab, name) in new[]
        {
            (FilterAll, "All"), (FilterSeries, "Series"),
            (FilterMovies, "Movies"), (FilterDownloads, "Downloads")
        })
        {
            tab.Click += (_, _) =>
            {
                ShowLibrary(libraryQuery with { Category = name });
                UpdateFilterTabs();
            };
        }

        UpdateFilterTabs();
        SetupLibraryFilters();
        SetupSeriesDetail();
        if (useHistory)
            RefreshLibrary();
    }

    private string[] EffectiveDownloadRoots()
    {
        var roots = new List<string>(prefs.DownloadRoots ?? []);
        if (!string.IsNullOrWhiteSpace(prefs.Folder))
            roots.Add(prefs.Folder);
        if (useHistory && PlatformFiles.Supported)
            roots.AddRange(storage.DiscoveredRoots());
        return roots
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task AddLibraryFolderAsync()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = T("app.addLibraryFolder").TrimStart('+', ' '),
                AllowMultiple = false
            });
            if (closed || folders.FirstOrDefault()?.TryGetLocalPath() is not string dir) return;
            var updated = DownloadOrganizer.MergeRoot(prefs.LibraryFolders, dir);
            SaveSettings(prefs with { LibraryFolders = updated });
            RefreshLibrary();
        }
        catch (Exception) { Notice(T("errors.folderPickerFailed")); }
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
        panel.Children.Add(new TextBlock { Text = T("library.foldersTitle"), FontWeight = FontWeight.SemiBold, FontSize = 14 });

        var userFolders = prefs.LibraryFolders ?? [];
        if (userFolders.Length == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = T("library.noFolders"),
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
                var remove = new Button { Content = T("library.remove"), FontSize = 11, Padding = new Thickness(8, 3) };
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

        var downloads = LibraryService.ResolveDownloadRoots(prefs.LibraryFolders ?? [], EffectiveDownloadRoots());
        if (downloads.Length > 0)
        {
            panel.Children.Add(new Separator());
            panel.Children.Add(new TextBlock { Text = T("library.downloadFolders"), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = mutedTextBrush });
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
        var addBtn = new Button { Content = T("library.addFolder"), Padding = new Thickness(10, 4) };
        addBtn.Classes.Add("primary");
        addBtn.Click += async (_, _) =>
        {
            (LibFoldersButton.Flyout as Flyout)?.Hide();
            await AddLibraryFolderAsync();
        };
        var refreshBtn = new Button { Content = T("app.refresh"), Padding = new Thickness(10, 4) };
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
        var hidden = useHistory ? PlaybackHistory.ReadHiddenSeries(HistoryRoot) : [];

        _ = Task.Run(async () =>
        {
            try
            {
                var snapshot = await LibraryService.ScanAsync(userFolders, dlRoots, ProgressDetailsOf, cts.Token, Ratings, id => hidden.GetValueOrDefault(id));
                if (cts.IsCancellationRequested || closed) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cts.IsCancellationRequested || closed) return;
                    librarySnapshot = snapshot;
                    episodeLookup.UpdateEntries(snapshot.AllEntries);
                    if (peer != null && remoteQuick.Length == 64 && MatchKind != "Exact Match")
                        Locate();
                    var populated = hasUserFolders || snapshot.Cards.Length > 0;
                    if (activeSeriesCardId != null)
                    {
                        var activeCard = snapshot.Cards.FirstOrDefault(c => c.Id == activeSeriesCardId);
                        if (activeCard != null)
                        {
                            EmptyHero.IsVisible = false;
                            LibraryView.IsVisible = false;
                            SeriesDetailView.IsVisible = true;
                            OpenSeriesDetail(activeCard, preserveSeasonNumber: activeSeriesSeasonNumber);
                        }
                        else
                        {
                            CloseSeriesDetail(refreshLibrary: false);
                        }
                    }
                    else
                    {
                        SeriesDetailView.IsVisible = false;
                        EmptyHero.IsVisible = !populated;
                        LibraryView.IsVisible = populated;
                    }
                    FillLibraryFilters();
                    if (populated && !SeriesDetailView.IsVisible)
                        RenderLibraryGrid();
                    if (snapshot.AllEntries.Length > 0)
                        IndexLibrary(snapshot.AllEntries.Select(e => e.Path).ToArray());
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }, cts.Token);
    }

    private void UpdateFilterTabs()
    {
        foreach (var (tab, name) in new[]
        {
            (FilterAll, "All"), (FilterSeries, "Series"),
            (FilterMovies, "Movies"), (FilterDownloads, "Downloads")
        })
        {
            var active = string.Equals(libraryQuery.Category, name, StringComparison.Ordinal);
            tab.Classes.Set("active", active);
        }
    }

    private void ResetLibraryThumbCts()
    {
        libraryThumbCts?.Cancel();
        libraryThumbCts = new CancellationTokenSource();
    }

    private MenuItem[] BuildCardMenuItems(
        string path,
        string[]? knownPaths,
        bool hasResume,
        bool allowRemoveContinue,
        LibraryCard? seriesCard = null,
        bool isWatched = false,
        string[]? watchedTargets = null,
        bool canMarkWatched = true,
        bool canMarkUnwatched = false,
        LibraryCard? card = null,
        Action? removeContinue = null)
    {
        var items = new List<MenuItem>();
        if (seriesCard != null)
        {
            var view = new MenuItem { Header = T("library.viewSeries") };
            view.Click += (_, _) => OpenSeriesDetail(seriesCard);
            items.Add(view);
        }

        var primaryLabel = seriesCard != null && !allowRemoveContinue
            ? SeriesPlayActionLabel(seriesCard)
            : T(hasResume ? "library.resume" : "player.play");
        var primary = new MenuItem { Header = primaryLabel };
        primary.Click += async (_, _) => await OpenLibraryPathAsync(
            path,
            knownPaths ?? seriesCard?.AllVideoPaths,
            startFromBeginning: false,
            autoPlay: true);
        items.Add(primary);

        if (hasResume)
        {
            var restart = new MenuItem { Header = T("library.startOver") };
            restart.Click += async (_, _) => await OpenLibraryPathAsync(
                path,
                knownPaths ?? seriesCard?.AllVideoPaths,
                startFromBeginning: true,
                autoPlay: true);
            items.Add(restart);
        }

        var targets = watchedTargets ?? knownPaths ?? [path];
        if (seriesCard != null && !allowRemoveContinue)
        {
            if (canMarkWatched)
            {
                var markAll = new MenuItem { Header = T("library.markWatched") };
                markAll.Click += (_, _) => SetWatchedStatus(targets, true);
                items.Add(markAll);
            }
            if (canMarkUnwatched)
            {
                var unmarkAll = new MenuItem { Header = T("library.markUnwatched") };
                unmarkAll.Click += (_, _) => SetWatchedStatus(targets, false);
                items.Add(unmarkAll);
            }
        }
        else
        {
            var toggle = new MenuItem { Header = T(isWatched ? "library.markUnwatched" : "library.markWatched") };
            toggle.Click += (_, _) => SetWatchedStatus(targets, !isWatched);
            items.Add(toggle);
        }

        var reveal = new MenuItem { Header = T("mediaInfo.showInFolder") };
        reveal.Click += (_, _) => PlatformFiles.RevealInFileManager(path);
        items.Add(reveal);

        if ((card ?? seriesCard)?.Imdb is { } title)
        {
            var imdb = new MenuItem { Header = T("library.openImdb") };
            imdb.Click += (_, _) => OpenWebPage($"https://www.imdb.com/title/{title.Id}/");
            items.Add(imdb);
            // Letterboxd finds a film by its IMDb number. It has no series.
            if (!title.Series)
            {
                var letterboxd = new MenuItem { Header = T("library.openLetterboxd") };
                letterboxd.Click += (_, _) => OpenWebPage($"https://letterboxd.com/imdb/{title.Id}/");
                items.Add(letterboxd);
            }
        }

        if (allowRemoveContinue)
        {
            var remove = new MenuItem { Header = T("library.removeContinue") };
            remove.Click += (_, _) =>
            {
                if (removeContinue != null) removeContinue();
                else ClearResumeProgress(path);
            };
            items.Add(remove);
        }

        return items.ToArray();
    }

    private string SeriesPlayActionLabel(LibraryCard seriesCard)
    {
        try
        {
            var state = SeriesDetailLogic.Build(seriesCard, null, path =>
            {
                var d = ProgressDetailsOf(path);
                return new PlaybackProgress(d.Position, d.Duration, d.Watched, d.Updated);
            });
            return state.PrimaryAction.Label;
        }
        catch (Exception)
        {
            return T("player.play");
        }
    }

    private Border BuildMediaCard(
        int thumbWidth,
        int thumbHeight,
        string title,
        string subtitle,
        string primaryPath,
        string[]? knownPaths,
        string? showRoot,
        string? badgeText,
        HorizontalAlignment badgeAlign,
        long resumePosition,
        long resumeDuration,
        bool showProgressAlways,
        bool allowRemoveContinue,
        Thickness? margin,
        CancellationToken token,
        Action? onClickOverride = null,
        LibraryCard? seriesCard = null,
        bool showWatchedBadge = false,
        bool isWatched = false,
        string[]? watchedTargets = null,
        bool canMarkWatched = true,
        bool canMarkUnwatched = false,
        LibraryCard? card = null,
        string[]? ratings = null,
        Action? removeContinue = null)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var playGlyph = new Avalonia.Controls.Shapes.Path
        {
            Data = (Geometry)this.FindResource("PlayIcon")!,
            FlowDirection = Avalonia.Media.FlowDirection.LeftToRight,
            Fill = amberBrush,
            Width = 20,
            Height = 22,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.55
        };

        var thumbBox = new Grid { Width = thumbWidth, Height = thumbHeight, Background = thumbPlaceholderBrush };
        thumbBox.Children.Add(playGlyph);
        thumbBox.Children.Add(image);

        // Subtle dark gradient along the bottom edge so progress bars and artwork stay grounded.
        thumbBox.Children.Add(new Border
        {
            Background = thumbGradientBrush,
            IsHitTestVisible = false
        });

        var playOverlay = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(19),
            Background = playOverlayBgBrush,
            BorderBrush = playOverlayBorderBrush,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0,
            IsHitTestVisible = false,
            Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(140) }],
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = (Geometry)this.FindResource("PlayIcon")!,
                FlowDirection = Avalonia.Media.FlowDirection.LeftToRight,
                Fill = amberBrush,
                Width = 14,
                Height = 16,
                Margin = new Thickness(2, 0, 0, 0),
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        thumbBox.Children.Add(playOverlay);

        if (!string.IsNullOrEmpty(badgeText))
        {
            thumbBox.Children.Add(new Border
            {
                Background = badgeBgBrush,
                BorderBrush = badgeBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(8),
                HorizontalAlignment = badgeAlign,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 10,
                    FontWeight = FontWeight.Medium,
                    Foreground = badgeTextBrush
                }
            });
        }

        if (showWatchedBadge)
        {
            var watchedBadge = BuildWatchedBadge(fontSize: 10, padding: new Thickness(6, 2));
            watchedBadge.HorizontalAlignment = HorizontalAlignment.Left;
            watchedBadge.VerticalAlignment = VerticalAlignment.Top;
            watchedBadge.Margin = new Thickness(8);
            thumbBox.Children.Add(watchedBadge);
        }

        if (ratings is { Length: > 0 })
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false
            };
            foreach (var rating in ratings)
                row.Children.Add(new Border
                {
                    Background = badgeBgBrush,
                    BorderBrush = badgeBorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2),
                    Child = new TextBlock { Text = rating, FontSize = 10, FontWeight = FontWeight.Medium, Foreground = badgeTextBrush, FlowDirection = FlowDirection.LeftToRight }
                });
            thumbBox.Children.Add(row);
        }

        var hasResume = resumePosition > 0;
        if (showProgressAlways || (resumePosition > 0 && resumeDuration > 0))
        {
            var fraction = resumeDuration > 0 ? Math.Clamp((double)resumePosition / resumeDuration, 0.02, 1.0) : 0.25;
            var fillWidth = Math.Max(4, Math.Round(thumbWidth * fraction));
            thumbBox.Children.Add(new Border
            {
                Height = 3,
                Background = progressTrackBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsHitTestVisible = false,
                Child = new Border
                {
                    Height = 3,
                    Width = fillWidth,
                    Background = amberBrush,
                    HorizontalAlignment = HorizontalAlignment.Left
                }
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
            Margin = new Thickness(10, 8, 30, 9),
            Children =
            {
                new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = subtitle, FontSize = 11, Foreground = mutedTextBrush, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };

        var openBtn = new Button
        {
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new StackPanel { Children = { thumbBorder, info } }
        };
        openBtn.Click += async (_, _) =>
        {
            if (onClickOverride != null) onClickOverride();
            else await OpenLibraryPathAsync(primaryPath, knownPaths, startFromBeginning: false, autoPlay: true);
        };

        var moreBtn = new Button
        {
            Content = "⋯",
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(0),
            FontSize = 14,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = mutedTextBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 9),
            Opacity = 0.65,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(moreBtn, T("library.moreActions"));
        moreBtn.PointerEntered += (_, _) =>
        {
            moreBtn.Background = moreHoverBrush;
            moreBtn.Foreground = Brushes.White;
        };
        moreBtn.PointerExited += (_, _) =>
        {
            moreBtn.Background = Brushes.Transparent;
            moreBtn.Foreground = mutedTextBrush;
        };
        moreBtn.Click += (_, e) =>
        {
            e.Handled = true;
            var flyout = new MenuFlyout
            {
                ItemsSource = BuildCardMenuItems(primaryPath, knownPaths, hasResume, allowRemoveContinue, seriesCard, isWatched, watchedTargets, canMarkWatched, canMarkUnwatched, card, removeContinue),
                Placement = PlacementMode.BottomEdgeAlignedRight
            };
            flyout.ShowAt(moreBtn);
        };

        var outer = new Border
        {
            Width = thumbWidth,
            Margin = margin ?? default,
            Background = cardBrush,
            BorderBrush = cardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = new Grid { Children = { openBtn, moreBtn } },
            ContextMenu = new ContextMenu
            {
                ItemsSource = BuildCardMenuItems(primaryPath, knownPaths, hasResume, allowRemoveContinue, seriesCard, isWatched, watchedTargets, canMarkWatched, canMarkUnwatched, card, removeContinue)
            }
        };
        outer.PointerEntered += (_, _) =>
        {
            outer.Background = cardHoverBrush;
            outer.BorderBrush = cardHoverBorderBrush;
            playOverlay.Opacity = 1;
            moreBtn.Opacity = 1;
        };
        outer.PointerExited += (_, _) =>
        {
            outer.Background = cardBrush;
            outer.BorderBrush = cardBorderBrush;
            playOverlay.Opacity = 0;
            moreBtn.Opacity = 0.65;
        };

        _ = LoadImageAsync(image, playGlyph, primaryPath, preferFolderArtwork: true, showRoot, token);
        return outer;
    }

    private void RenderContinueWatching()
    {
        ContinueRow.Children.Clear();
        var items = librarySnapshot.ContinueWatching;
        // A search or a filter is about the whole Library, so its results come first.
        ContinueSection.IsVisible = items.Length > 0 && !libraryQuery.Narrowed;
        if (!ContinueSection.IsVisible) return;

        var token = libraryThumbCts?.Token ?? CancellationToken.None;
        foreach (var item in items)
        {
            var timeText = item.Duration > 0
                ? $"{Clock(item.Position, item.Duration >= 3600000)} / {Clock(item.Duration, item.Duration >= 3600000)}"
                : Clock(item.Position, item.Position >= 3600000);
            var badge = item.IsSeries && !string.IsNullOrEmpty(item.Badge) ? item.Badge : null;
            var seriesCard = item.SeriesCardId != null
                ? librarySnapshot.Cards.FirstOrDefault(c => c.Id == item.SeriesCardId)
                : null;
            var prog = ProgressDetailsOf(item.Path);
            ContinueRow.Children.Add(BuildMediaCard(
                thumbWidth: 248,
                thumbHeight: 140,
                title: item.Title,
                subtitle: item.IsUpNext ? item.UpNext!.Length > 0 ? $"{T("library.upNext")} · {item.UpNext}" : T("library.upNext") : timeText,
                primaryPath: item.Path,
                knownPaths: seriesCard?.AllVideoPaths,
                showRoot: null,
                badgeText: badge,
                badgeAlign: HorizontalAlignment.Left,
                resumePosition: item.Position,
                resumeDuration: item.Duration,
                showProgressAlways: !item.IsUpNext,
                allowRemoveContinue: true,
                margin: null,
                token: token,
                seriesCard: seriesCard,
                isWatched: prog.Watched,
                watchedTargets: [item.Path],
                card: librarySnapshot.Cards.FirstOrDefault(c => c.PrimaryPath == item.Path),
                removeContinue: item is { IsUpNext: true, SeriesCardId: { } id } ? () => { PlaybackHistory.HideSeries(HistoryRoot, id); RefreshLibrary(); } : null));
        }
    }

    private void RenderLibraryGrid()
    {
        ResetLibraryThumbCts();
        RenderContinueWatching();
        LibraryGrid.Children.Clear();
        var filtered = libraryQuery.Apply(librarySnapshot.Cards);
        var filters = libraryQuery.MoreFilters > 0 || libraryQuery.Status != LibraryStatus.All;

        LibraryEmptyFilter.IsVisible = filtered.Length == 0;
        LibraryEmptyClear.IsVisible = filtered.Length == 0 && librarySnapshot.Cards.Length > 0 && (filters || libraryQuery.Text.Length > 0);
        LibraryEmptyFilter.Text = librarySnapshot.Cards.Length == 0 ? T("library.noVideos")
            : filters ? T("library.nothingFits")
            : libraryQuery.Text.Length > 0 ? T("library.noMatch", ("query", libraryQuery.Text))
            : T(libraryQuery.Category switch { "Downloads" => "library.noDownloads", "Series" => "library.noSeries", _ => "library.noMovies" });
        ImdbCreditLink.IsVisible = filtered.Any(card => card.Imdb != null);

        var token = libraryThumbCts?.Token ?? CancellationToken.None;
        foreach (var item in filtered)
        {
            var isSeriesCard = item.Kind == LibraryKind.Series;
            LibraryGrid.Children.Add(BuildMediaCard(
                thumbWidth: 236,
                thumbHeight: 133,
                title: item.Title,
                subtitle: CardSubtitle(item),
                primaryPath: item.PrimaryPath,
                knownPaths: item.AllVideoPaths,
                showRoot: item.ArtworkRoot,
                badgeText: item.IsDownload ? T("app.downloaded") : null,
                badgeAlign: HorizontalAlignment.Right,
                resumePosition: item.ResumePosition,
                resumeDuration: item.ResumeDuration,
                showProgressAlways: false,
                allowRemoveContinue: !isSeriesCard && item.ResumePosition > 0,
                margin: new Thickness(0, 0, 12, 12),
                token: token,
                onClickOverride: isSeriesCard ? () => OpenSeriesDetail(item) : null,
                seriesCard: isSeriesCard ? item : null,
                showWatchedBadge: item.IsFullyWatched,
                isWatched: item.IsFullyWatched,
                watchedTargets: item.AllVideoPaths,
                canMarkWatched: !item.IsFullyWatched,
                canMarkUnwatched: item.WatchedCount > 0,
                card: item,
                ratings: RatingBadges(item)));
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

    private async Task OpenLibraryPathAsync(string path, string[]? knownPaths, bool startFromBeginning = false, bool autoPlay = false)
    {
        if (closed || !File.Exists(path))
        {
            Notice(T("errors.fileGone"));
            RefreshLibrary();
            return;
        }
        try
        {
            CancelSeriesDetailWork();
            var file = await StorageProvider.TryGetFileFromPathAsync(path);
            if (closed || file == null) return;
            libraryKnownPaths = knownPaths ?? librarySnapshot.AllEntries.Select(e => e.Path).ToArray();
            if (startFromBeginning) skipNextResume = true;
            OpenFiles([file]);
            if (loaded && movie == path)
            {
                if (knownPaths is { Length: > 0 })
                    SetLocalQueue(knownPaths, path);
                if (autoPlay && peer == null)
                    playOnLoad = true;
            }
        }
        catch (Exception) { Notice(T("errors.openFailed")); }
    }

    private void FocusLibrarySearch()
    {
        LibrarySearchBox.Focus();
        LibrarySearchBox.SelectAll();
    }

    private void UpdateLibraryButtonVisibility()
    {
        LibraryHeaderButton.IsVisible = LibraryReturn.ButtonVisible(loaded, miniPlayer);
        LibraryMenu.IsEnabled = loaded;
    }

    private void ReturnToLibrary()
    {
        if (closed || replacing) return;
        switch (LibraryReturn.Next(loaded, InRoom))
        {
            case LibraryReturn.Step.Ask: AskBeforeLibrary(); break;
            case LibraryReturn.Step.CloseVideo: CloseToLibrary(); break;
        }
    }

    /// <summary>Closing a video in a room stops it for the others too, so say so before doing it.</summary>
    private void AskBeforeLibrary()
    {
        if (miniPlayer) ExitMiniPlayer();
        var stay = new Button { Content = T("app.closeVideo"), Classes = { "primary" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var leave = new Button { Content = T("app.leaveRoomToo"), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var panel = new StackPanel
        {
            Width = 280,
            Spacing = 8,
            FlowDirection = Localization.Loc.Instance.FlowDirection,
            Children =
            {
                new TextBlock { Text = T("app.libraryInRoomTitle"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = T(TransferSection.Running(transfer.State) ? "app.libraryInRoomTransfer" : "app.libraryInRoomBody"), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                stay,
                leave
            }
        };
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        stay.Click += (_, _) => { flyout.Hide(); CloseToLibrary(); };
        leave.Click += (_, _) =>
        {
            flyout.Hide();
            LeaveRoom(T("room.roomClosed"));
            CloseToLibrary();
        };
        // In the minimal interface the button is hidden together with the header.
        flyout.ShowAt(LibraryHeaderButton.IsEffectivelyVisible ? LibraryHeaderButton : PlayerFocus);
    }

    /// <summary>The host's video that this viewer closed on purpose. It is not opened again by itself.</summary>
    private string closedInRoom = "";

    private void CloseToLibrary()
    {
        if (closed || !loaded) return;
        if (miniPlayer) ExitMiniPlayer();
        operations.ChangeMedia();
        browser.Cancel();
        if (peer != null)
        {
            closedInRoom = remoteHash;
            hashing?.Cancel();
            PauseRoom();
            if (preview != null) ReleasePreview();
            requestedThreshold = 0;
            identity = "";
            Send(new("media"));
            nextBeat = 0;
        }
        CancelAutoCrop();
        seekHistory.Clear();
        parsedChapters = [];
        introChapter = null;
        SkipIntroButton.IsVisible = false;
        ChaptersMenu.Items.Clear();
        ChaptersMenu.IsEnabled = false;
        activeSeriesKey = null;
        activeSeriesTrackPref = null;
        SavePlayback();
        HideDrawer();
        ResetNext();
        if (WindowState == WindowState.FullScreen) Fullscreen();
        if (minimal) Minimal();
        player.Stop();
        ReleasePlaybackMedia(player);
        movie = "";
        ClearActiveUrl(broadcastIfHost: peer != null);
        // The room playlist and a season being sent belong to everyone.
        if (peer == null || !customPlaylist && queueId == "") queue = [];
        currentIndex = -1;
        detectedSeasons = [];
        activeSeasonIndex = -1;
        sidecars.Clear();
        audioSidecars.Clear();
        Video.IsVisible = false;
        CloseSeriesDetail(refreshLibrary: false);
        EmptyState.IsVisible = true;
        SetLoaded(false);
        UpdateLibraryButtonVisibility();
        Title = "SideRow";
        UpdateSeriesUi();
        RefreshPlaylistUi();
        ShowTransfer(transfer);
        discordLastKnownDuration = 0;
        NotifyDiscordPresence();
        if (useHistory) RefreshLibrary();
    }
}
