using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private string? activeSeriesCardId;
    private int? activeSeriesSeasonNumber;
    private SeriesDetailState? activeSeriesState;
    private Dictionary<(int Season, int Episode), double> activeSeriesRatings = [];
    private CancellationTokenSource? seriesDetailThumbCts;
    private CancellationTokenSource? seriesDetailParseCts;
    private readonly Dictionary<string, (long Duration, string[] SubtitleLanguages)> seriesMediaCache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> seriesRowMetaBlocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly IBrush watchedBadgeBgBrush = Brush.Parse("#25211B");
    private static readonly IBrush watchedBadgeBorderBrush = Brush.Parse("#4D3D26");
    private static readonly IBrush watchedBadgeTextBrush = Brush.Parse("#DDE1E7");
    private static readonly IBrush episodeRowBgBrush = Brush.Parse("#19191C");
    private static readonly IBrush episodeRowBorderBrush = Brush.Parse("#2A2A30");
    private static readonly IBrush episodeRowHoverBrush = Brush.Parse("#222226");
    private static readonly IBrush episodeRowHoverBorderBrush = Brush.Parse("#59E59A38");

    private void SetupSeriesDetail()
    {
        SeriesOpenFolderLabel.Text = T("mediaInfo.showInFolder");
        SeriesBackButton.Click += (_, _) => CloseSeriesDetail();
        SeriesRefreshButton.Click += (_, _) =>
        {
            seriesMediaCache.Clear();
            RefreshLibrary();
        };
        SeriesPrimaryButton.Click += async (_, _) =>
        {
            if (activeSeriesState is not { } state) return;
            var allPaths = state.Seasons.SelectMany(s => s.Episodes).Select(e => e.Path).ToArray();
            await OpenLibraryPathAsync(state.PrimaryAction.Target.Path, allPaths, startFromBeginning: false, autoPlay: true);
        };
        SeriesOpenFolderButton.Click += (_, _) =>
        {
            if (activeSeriesState is not { } state) return;
            var folder = !string.IsNullOrEmpty(state.ArtworkRoot) && Directory.Exists(state.ArtworkRoot)
                ? state.ArtworkRoot
                : Path.GetDirectoryName(state.PrimaryAction.Target.Path) ?? state.PrimaryAction.Target.Path;
            PlatformFiles.RevealInFileManager(folder);
        };
        SeriesMoreButton.Click += (_, _) =>
        {
            if (activeSeriesState is not { } state) return;
            var allPaths = state.Seasons.SelectMany(s => s.Episodes).Select(e => e.Path).ToArray();
            var items = new List<MenuItem>();
            if (state.WatchedEpisodes < state.TotalEpisodes)
            {
                var markAll = new MenuItem { Header = T("library.markWatched") };
                markAll.Click += (_, _) => SetWatchedStatus(allPaths, true);
                items.Add(markAll);
            }
            if (state.WatchedEpisodes > 0)
            {
                var unmarkAll = new MenuItem { Header = T("library.markUnwatched") };
                unmarkAll.Click += (_, _) => SetWatchedStatus(allPaths, false);
                items.Add(unmarkAll);
            }
            if (items.Count == 0) return;
            var flyout = new MenuFlyout
            {
                ItemsSource = items,
                Placement = PlacementMode.BottomEdgeAlignedLeft
            };
            flyout.ShowAt(SeriesMoreButton);
        };
        SeriesMarkSeasonButton.Click += (_, _) =>
        {
            if (activeSeriesState is not { } state) return;
            var season = state.Seasons.FirstOrDefault(s => s.SeasonNumber == activeSeriesSeasonNumber)
                ?? state.Seasons.FirstOrDefault();
            if (season == null) return;
            SetWatchedStatus(season.Episodes.Select(e => e.Path), !season.AllWatched);
        };

        AddHandler(PointerPressedEvent, OnSeriesBackPointerPressed, RoutingStrategies.Tunnel);
        Closed += (_, _) => CancelSeriesDetailWork();
        UpdateSeriesDetailChrome();
    }

    private void OnSeriesBackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (closed || loaded || browser.IsVisible || !SeriesDetailView.IsVisible) return;
        if (e.GetCurrentPoint(this).Properties.IsXButton1Pressed)
        {
            e.Handled = true;
            CloseSeriesDetail();
        }
    }

    private void CancelSeriesDetailWork()
    {
        seriesDetailThumbCts?.Cancel();
        seriesDetailParseCts?.Cancel();
    }

    private void UpdateSeriesDetailChrome()
    {
        if (SeriesDetailTopBar == null) return;
        var left = OperatingSystem.IsMacOS() && !Header.IsVisible
            ? Math.Max(20, Header.Padding.Left)
            : 20;
        SeriesDetailTopBar.Padding = new Thickness(left, 0, 18, 0);
    }

    private static Border BuildWatchedBadge(double fontSize = 11, Thickness? padding = null) =>
        new()
        {
            Background = watchedBadgeBgBrush,
            BorderBrush = watchedBadgeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = padding ?? new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = "✓",
                        FontSize = fontSize,
                        FontWeight = FontWeight.Bold,
                        Foreground = amberBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = T("library.watched"),
                        FontSize = fontSize,
                        FontWeight = FontWeight.Medium,
                        Foreground = watchedBadgeTextBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };

    private void OpenSeriesDetail(LibraryCard card, int? preserveSeasonNumber = null)
    {
        CancelSeriesDetailWork();
        seriesDetailThumbCts = new CancellationTokenSource();
        seriesDetailParseCts = new CancellationTokenSource();

        var downloadMap = new Dictionary<string, bool>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in librarySnapshot.AllEntries)
            downloadMap[entry.Path] = entry.IsDownload;

        var state = SeriesDetailLogic.Build(card, downloadMap, path =>
        {
            var d = ProgressDetailsOf(path);
            return new PlaybackProgress(d.Position, d.Duration, d.Watched, d.Updated);
        });

        activeSeriesCardId = card.Id;
        activeSeriesState = state;
        activeSeriesRatings = Ratings.Episodes(card.Imdb);
        SeriesImdbCredit.IsVisible = card.Imdb != null;
        if (preserveSeasonNumber is int preserved && state.Seasons.Any(s => s.SeasonNumber == preserved))
            activeSeriesSeasonNumber = preserved;
        else
            activeSeriesSeasonNumber = state.Seasons[state.DefaultSeasonIndex].SeasonNumber;

        EmptyHero.IsVisible = false;
        LibraryView.IsVisible = false;
        SeriesDetailView.IsVisible = true;
        UpdateSeriesDetailChrome();

        RenderSeriesDetailHeader(state, seriesDetailThumbCts.Token);
        if (card.Imdb is { } imdb) SeriesMetaText.Text = ImdbRating(imdb.Rating) + " · " + SeriesMetaText.Text;
        RenderSeriesSeasonBarAndEpisodes(state, seriesDetailThumbCts.Token, seriesDetailParseCts.Token);
    }

    private void RefreshActiveSeriesDetailInPlace()
    {
        if (activeSeriesCardId == null) return;
        var card = librarySnapshot.Cards.FirstOrDefault(c => c.Id == activeSeriesCardId);
        if (card == null) return;
        OpenSeriesDetail(card, preserveSeasonNumber: activeSeriesSeasonNumber);
    }

    private void CloseSeriesDetail(bool refreshLibrary = true)
    {
        CancelSeriesDetailWork();
        activeSeriesCardId = null;
        activeSeriesSeasonNumber = null;
        activeSeriesState = null;
        seriesRowMetaBlocks.Clear();
        SeriesDetailView.IsVisible = false;
        var populated = (prefs.LibraryFolders ?? []).Length > 0 || librarySnapshot.Cards.Length > 0;
        EmptyHero.IsVisible = !populated;
        LibraryView.IsVisible = populated;
        if (refreshLibrary && useHistory) RefreshLibrary();
    }

    private void RenderSeriesDetailHeader(SeriesDetailState state, CancellationToken thumbToken)
    {
        SeriesTitleText.Text = state.Title;
        SeriesMetaText.Text = SeriesDetailLogic.FormatHeaderMetadata(state.Seasons.Length, state.TotalEpisodes, state.WatchedEpisodes);
        SeriesPrimaryLabel.Text = state.PrimaryAction.Label;
        SeriesDownloadedBadge.IsVisible = state.IsDownload;

        SeriesArtworkImage.Source = null;
        SeriesArtworkPlaceholder.IsVisible = true;
        _ = LoadImageAsync(
            SeriesArtworkImage,
            SeriesArtworkPlaceholder,
            state.PrimaryAction.Target.Path,
            preferFolderArtwork: true,
            state.ArtworkRoot,
            thumbToken);
    }

    private void RenderSeriesSeasonBarAndEpisodes(
        SeriesDetailState state,
        CancellationToken thumbToken,
        CancellationToken parseToken)
    {
        SeriesSeasonTabs.Children.Clear();
        SeriesEpisodeRows.Children.Clear();
        seriesRowMetaBlocks.Clear();

        var selectedSeason = state.Seasons.FirstOrDefault(s => s.SeasonNumber == activeSeriesSeasonNumber)
            ?? state.Seasons[0];
        activeSeriesSeasonNumber = selectedSeason.SeasonNumber;

        foreach (var season in state.Seasons)
        {
            var tab = new Button { Content = season.Label };
            tab.Classes.Add("libtab");
            if (season.SeasonNumber == selectedSeason.SeasonNumber)
                tab.Classes.Add("active");
            var capturedSeason = season.SeasonNumber;
            tab.Click += (_, _) =>
            {
                if (activeSeriesSeasonNumber == capturedSeason || activeSeriesState is not { } cur) return;
                activeSeriesSeasonNumber = capturedSeason;
                CancelSeriesDetailWork();
                seriesDetailThumbCts = new CancellationTokenSource();
                seriesDetailParseCts = new CancellationTokenSource();
                RenderSeriesSeasonBarAndEpisodes(cur, seriesDetailThumbCts.Token, seriesDetailParseCts.Token);
            };
            SeriesSeasonTabs.Children.Add(tab);
        }

        SeriesMarkSeasonButton.Content = selectedSeason.AllWatched
            ? T("library.markUnwatched")
            : T("library.markWatched");

        var allSeriesPaths = state.Seasons.SelectMany(s => s.Episodes).Select(e => e.Path).ToArray();
        var toParse = new List<SeriesEpisodeInfo>();

        foreach (var ep in selectedSeason.Episodes)
        {
            var (row, metaBlock, needsParse) = BuildSeriesEpisodeRow(ep, allSeriesPaths, thumbToken);
            SeriesEpisodeRows.Children.Add(row);
            seriesRowMetaBlocks[ep.Path] = metaBlock;
            if (needsParse) toParse.Add(ep);
        }

        if (toParse.Count > 0)
            _ = ParseSeriesSeasonMediaAsync(toParse, selectedSeason.SeasonNumber, parseToken);
    }

    private string BuildEpisodeMetadataText(SeriesEpisodeInfo ep, long durationMs, string[] subtitleLanguages, bool hasExternalAudio)
    {
        var parts = new List<string>();
        if (ep.EpisodeNumber is { } number && activeSeriesRatings.TryGetValue((ep.SeasonNumber, number), out var rating)) parts.Add(ImdbRating(rating));
        var effectiveDur = durationMs > 0 ? durationMs : ep.Duration;
        if (ep.IsInProgress)
        {
            if (effectiveDur > 0)
                parts.Add($"{Clock(ep.Position, effectiveDur >= 3600000)} / {Clock(effectiveDur, effectiveDur >= 3600000)}");
            else
                parts.Add(Clock(ep.Position, ep.Position >= 3600000));
        }
        else if (effectiveDur > 0)
        {
            parts.Add(Clock(effectiveDur, effectiveDur >= 3600000));
        }

        var langCodes = subtitleLanguages
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.Equals("und", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (langCodes.Length > 0)
            parts.Add($"CC {string.Join("/", langCodes)}");
        else if (subtitleLanguages.Length > 0)
            parts.Add("CC");

        if (hasExternalAudio)
            parts.Add(T("player.audioLabel"));

        return parts.Count > 0 ? string.Join("  ·  ", parts) : T("transfer.readyToPlay");
    }

    private MenuItem[] BuildEpisodeRowMenuItems(SeriesEpisodeInfo ep, string[] allSeriesPaths)
    {
        var items = new List<MenuItem>();
        var play = new MenuItem { Header = T(ep.IsInProgress ? "library.resume" : "player.play") };
        play.Click += async (_, _) => await OpenLibraryPathAsync(ep.Path, allSeriesPaths, startFromBeginning: false, autoPlay: true);
        items.Add(play);

        if (ep.IsInProgress || ep.Watched || ep.Position > 0)
        {
            var restart = new MenuItem { Header = T("library.startOver") };
            restart.Click += async (_, _) => await OpenLibraryPathAsync(ep.Path, allSeriesPaths, startFromBeginning: true, autoPlay: true);
            items.Add(restart);
        }

        var toggleWatched = new MenuItem { Header = T(ep.Watched ? "library.markUnwatched" : "library.markWatched") };
        toggleWatched.Click += (_, _) => SetWatchedStatus([ep.Path], !ep.Watched);
        items.Add(toggleWatched);

        var reveal = new MenuItem { Header = T("mediaInfo.showInFolder") };
        reveal.Click += (_, _) => PlatformFiles.RevealInFileManager(ep.Path);
        items.Add(reveal);

        return items.ToArray();
    }

    private (Border Row, TextBlock Meta, bool NeedsParse) BuildSeriesEpisodeRow(
        SeriesEpisodeInfo ep,
        string[] allSeriesPaths,
        CancellationToken thumbToken)
    {
        var thumbImage = new Image { Stretch = Stretch.UniformToFill };
        var placeholder = new Avalonia.Controls.Shapes.Path
        {
            Data = (Geometry)this.FindResource("PlayIcon")!,
            FlowDirection = Avalonia.Media.FlowDirection.LeftToRight,
            Fill = amberBrush,
            Width = 16,
            Height = 18,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.55
        };

        var thumbBox = new Grid { Width = 144, Height = 81, Background = thumbPlaceholderBrush };
        thumbBox.Children.Add(placeholder);
        thumbBox.Children.Add(thumbImage);
        thumbBox.Children.Add(new Border { Background = thumbGradientBrush, IsHitTestVisible = false });

        var playOverlay = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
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
                Width = 11,
                Height = 13,
                Margin = new Thickness(2, 0, 0, 0),
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        thumbBox.Children.Add(playOverlay);

        if (ep.IsInProgress)
        {
            var fraction = ep.Duration > 0 ? Math.Clamp((double)ep.Position / ep.Duration, 0.02, 1.0) : 0.25;
            var fillWidth = Math.Max(4, Math.Round(144 * fraction));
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
            Width = 144,
            Height = 81,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = thumbBox
        };

        var sidecarLangs = File.Exists(ep.Path)
            ? Sidecar.Find(ep.Path).Select(s => s.Language).ToArray()
            : [];
        var hasExtAudio = File.Exists(ep.Path) && Sidecar.FindAudio(ep.Path).Length > 0;
        var cached = seriesMediaCache.TryGetValue(ep.Path, out var mediaInfo);
        var combinedLangs = cached
            ? sidecarLangs.Concat(mediaInfo.SubtitleLanguages).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : sidecarLangs;
        var effectiveDuration = cached && mediaInfo.Duration > 0 ? mediaInfo.Duration : ep.Duration;

        var titleText = new TextBlock
        {
            Text = ep.DisplayTitle,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var metaText = new TextBlock
        {
            Text = BuildEpisodeMetadataText(ep, effectiveDuration, combinedLangs, hasExtAudio),
            FontSize = 12,
            Foreground = mutedTextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var metaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { metaText }
        };
        if (ep.IsDownload)
        {
            metaRow.Children.Add(new Border
            {
                Background = badgeBgBrush,
                BorderBrush = badgeBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = T("app.downloaded"),
                    FontSize = 10,
                    FontWeight = FontWeight.Medium,
                    Foreground = badgeTextBrush
                }
            });
        }

        var center = new StackPanel
        {
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText, metaRow }
        };

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (ep.Watched)
            right.Children.Add(BuildWatchedBadge());

        var moreBtn = new Button
        {
            Content = "⋯",
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(0),
            FontSize = 15,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = mutedTextBrush,
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center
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
                ItemsSource = BuildEpisodeRowMenuItems(ep, allSeriesPaths),
                Placement = PlacementMode.BottomEdgeAlignedRight
            };
            flyout.ShowAt(moreBtn);
        };
        right.Children.Add(moreBtn);

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 14,
            Margin = new Thickness(10, 9, 10, 9)
        };
        rowGrid.Children.Add(thumbBorder);
        Grid.SetColumn(center, 1);
        rowGrid.Children.Add(center);
        Grid.SetColumn(right, 2);
        rowGrid.Children.Add(right);

        var openBtn = new Button
        {
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = rowGrid
        };
        openBtn.Click += async (_, _) => await OpenLibraryPathAsync(ep.Path, allSeriesPaths, startFromBeginning: false, autoPlay: true);

        var outer = new Border
        {
            Background = episodeRowBgBrush,
            BorderBrush = episodeRowBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = openBtn,
            ContextMenu = new ContextMenu
            {
                ItemsSource = BuildEpisodeRowMenuItems(ep, allSeriesPaths)
            }
        };
        outer.PointerEntered += (_, _) =>
        {
            outer.Background = episodeRowHoverBrush;
            outer.BorderBrush = episodeRowHoverBorderBrush;
            playOverlay.Opacity = 1;
        };
        outer.PointerExited += (_, _) =>
        {
            outer.Background = episodeRowBgBrush;
            outer.BorderBrush = episodeRowBorderBrush;
            playOverlay.Opacity = 0;
        };

        _ = LoadImageAsync(thumbImage, placeholder, ep.Path, preferFolderArtwork: false, showRoot: null, thumbToken);
        return (outer, metaText, !cached && File.Exists(ep.Path));
    }

    private async Task ParseSeriesSeasonMediaAsync(
        IReadOnlyList<SeriesEpisodeInfo> episodes,
        int seasonNumber,
        CancellationToken ct)
    {
        foreach (var ep in episodes)
        {
            if (ct.IsCancellationRequested || closed || activeSeriesSeasonNumber != seasonNumber) break;
            try
            {
                var info = await browser.ReadEpisodeMedia(ep.Path, ct);
                if (ct.IsCancellationRequested || closed || activeSeriesSeasonNumber != seasonNumber) break;
                var embedded = info.Languages;
                seriesMediaCache[ep.Path] = (info.Duration, embedded);
                var sidecarLangs = File.Exists(ep.Path)
                    ? Sidecar.Find(ep.Path).Select(s => s.Language).ToArray()
                    : [];
                var hasExtAudio = File.Exists(ep.Path) && Sidecar.FindAudio(ep.Path).Length > 0;
                var combined = sidecarLangs.Concat(embedded).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var text = BuildEpisodeMetadataText(ep, info.Duration, combined, hasExtAudio);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && !closed &&
                        activeSeriesSeasonNumber == seasonNumber &&
                        seriesRowMetaBlocks.TryGetValue(ep.Path, out var block))
                    {
                        block.Text = text;
                    }
                });
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { }
        }
    }
}
