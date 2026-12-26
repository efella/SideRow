using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private sealed class DrawerRow(QueueItem item, Border card, Button open, Button send, Border activeBar, Border watchedBadge, TextBlock detail, Image thumb, Control placeholder, int seasonIndex, int episodeIndex)
    {
        public readonly QueueItem Item = item;
        public readonly Border Card = card;
        public readonly Button Open = open, Send = send;
        public readonly Border ActiveBar = activeBar;
        public readonly Border WatchedBadge = watchedBadge;
        public readonly TextBlock Detail = detail;
        public readonly Image Thumb = thumb;
        public readonly Control Placeholder = placeholder;
        public readonly int SeasonIndex = seasonIndex;
        public readonly int EpisodeIndex = episodeIndex;
        public string? Path;
        public string? ThumbPath;
        public string[] SidecarLanguages = [], EmbeddedLanguages = [];
        public long Duration, Position;
        public bool Watched, Parsed;
    }

    private static readonly IBrush currentEpisodeBrush = Brush.Parse("#2B231A");
    private static readonly IBrush currentEpisodeBorderBrush = Brush.Parse("#55E59A38");
    private static readonly IBrush episodeBrush = Brush.Parse("#242428");
    private static readonly IBrush episodeBorderBrush = Brush.Parse("#2F2F35");
    private static readonly IBrush drawerThumbBg = Brush.Parse("#141417");
    private readonly List<DrawerRow> drawerRows = [];
    private QueueItem[]? drawerQueue;
    private int viewedSeasonIndex = -1;
    private int renderedSeasonIndex = int.MinValue;
    private SeasonGroup[]? renderedSeasonsRef;
    private CancellationTokenSource? drawerParse;
    private CancellationTokenSource? drawerThumbCts;
    private long drawerHistoryAt;
    OverlayMotion drawerMotion = null!;
    bool drawerOpen;

    void PlaceDrawer()
    {
        var bottom = FloatingBar.IsVisible ? FloatingBar.Bounds.Height + 32 : 10;
        var right = FloatingBar.IsVisible ? Math.Max(12, Overlay.Bounds.Width - FloatingBar.Bounds.Right) : 12;
        DrawerPanel.Width = Math.Clamp(Overlay.Bounds.Width - 24, 1, 472);
        DrawerPanel.MaxHeight = Math.Clamp(Overlay.Bounds.Height - bottom - 12, 1, 560);
        DrawerPanel.Margin = new Thickness(10, 8, right, bottom);
    }

    private void SetupDrawer()
    {
        EpisodeDrawer.ClipToBounds = true;
        drawerMotion = new(DrawerPanel, true);
        FloatingBar.PropertyChanged += (_, e) => { if (drawerOpen && (e.Property == IsVisibleProperty || e.Property == BoundsProperty)) PlaceDrawer(); };
        Overlay.SizeChanged += (_, _) => { if (drawerOpen) PlaceDrawer(); };
        CloseDrawer.Click += (_, _) => HideDrawer();
        DrawerShade.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            HideDrawer();
        };
        Closing += (_, _) => HideDrawer();
    }

    private void ToggleDrawer()
    {
        if (drawerOpen)
            HideDrawer();
        else if (IsSeries && queue.Length > 0)
        {
            drawerOpen = true;
            viewedSeasonIndex = activeSeasonIndex;
            renderedSeasonIndex = int.MinValue;
            EpisodeDrawer.IsVisible = true;
            EpisodeDrawer.IsHitTestVisible = true;
            PlaceDrawer();
            drawerMotion.Show();
            drawerHistoryAt = 0;
            RefreshDrawer();
            if (viewedSeasonIndex == activeSeasonIndex && (uint)currentIndex < drawerRows.Count)
                drawerRows[currentIndex].Open.BringIntoView();
        }
    }

    private async void HideDrawer()
    {
        if (!drawerOpen) return;
        drawerOpen = false;
        EpisodeDrawer.IsHitTestVisible = false;
        drawerMotion.Hide();
        drawerParse?.Cancel();
        drawerThumbCts?.Cancel();
        RestoreFocus();
        await Task.Delay(200);
        if (drawerOpen) return;
        EpisodeDrawer.IsVisible = false;
        if (drawerQueue != queue || !IsSeries)
        {
            drawerQueue = null;
            renderedSeasonIndex = int.MinValue;
            drawerRows.Clear();
            EpisodeRows.Children.Clear();
            SeasonTabs.Children.Clear();
            SeasonTabsBar.IsVisible = false;
            DrawerTitle.Text = "";
        }
    }

    private void RenderSeasonTabs()
    {
        var showTabs = detectedSeasons.Length >= 2;
        SeasonTabsBar.IsVisible = showTabs;
        if (!showTabs)
        {
            SeasonTabs.Children.Clear();
            return;
        }
        SeasonTabs.Children.Clear();
        for (int i = 0; i < detectedSeasons.Length; i++)
        {
            var season = detectedSeasons[i];
            var selected = i == viewedSeasonIndex;
            var tab = new Button
            {
                Content = season.Label,
                FontSize = 12,
                FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = selected ? Brushes.White : mutedTextBrush,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 4, 2, 7),
                Cursor = new Cursor(StandardCursorType.Hand),
                Template = new FuncControlTemplate<Button>((btn, _) => new ContentPresenter
                {
                    [!ContentPresenter.ContentProperty] = btn[!ContentControl.ContentProperty],
                    [!ContentPresenter.ForegroundProperty] = btn[!TemplatedControl.ForegroundProperty],
                    [!ContentPresenter.PaddingProperty] = btn[!TemplatedControl.PaddingProperty],
                    VerticalContentAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                })
            };
            var tabBorder = new Border
            {
                BorderBrush = selected ? amberBrush : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, 2),
                Background = Brushes.Transparent,
                Child = tab
            };
            var capturedIndex = i;
            tab.PointerEntered += (_, _) => { if (!selected) tab.Foreground = Brushes.White; };
            tab.PointerExited += (_, _) => { if (!selected) tab.Foreground = mutedTextBrush; };
            tab.Click += (_, _) =>
            {
                if (viewedSeasonIndex == capturedIndex) return;
                viewedSeasonIndex = capturedIndex;
                renderedSeasonIndex = int.MinValue;
                drawerHistoryAt = 0;
                RefreshDrawer();
            };
            SeasonTabs.Children.Add(tabBorder);
        }
    }

    private void RefreshDrawer()
    {
        if (!drawerOpen) return;
        if (!IsSeries || queue.Length == 0)
        {
            HideDrawer();
            return;
        }

        if (viewedSeasonIndex >= detectedSeasons.Length)
            viewedSeasonIndex = activeSeasonIndex;

        var viewingOtherSeason = detectedSeasons.Length >= 2 &&
            viewedSeasonIndex >= 0 && viewedSeasonIndex != activeSeasonIndex;

        if (drawerQueue != queue || renderedSeasonIndex != viewedSeasonIndex || renderedSeasonsRef != detectedSeasons)
        {
            drawerParse?.Cancel();
            drawerThumbCts?.Cancel();
            drawerThumbCts = new CancellationTokenSource();
            drawerQueue = queue;
            renderedSeasonIndex = viewedSeasonIndex;
            renderedSeasonsRef = detectedSeasons;
            drawerRows.Clear();
            EpisodeRows.Children.Clear();

            var series = Episode.Parse(queue[Math.Clamp(currentIndex, 0, queue.Length - 1)].Name).Series;
            DrawerTitle.Text = series.Length == 0 ? T("player.episodes") : series;
            RenderSeasonTabs();

            if (viewingOtherSeason)
            {
                var season = detectedSeasons[viewedSeasonIndex];
                for (int index = 0; index < season.VideoPaths.Length; index++)
                {
                    var path = season.VideoPaths[index];
                    var item = new QueueItem(Path.GetFileName(path), "", [path]);
                    AddDrawerRow(item, index, viewedSeasonIndex);
                }
            }
            else
            {
                for (int index = 0; index < queue.Length; index++)
                    AddDrawerRow(queue[index], index, activeSeasonIndex);
            }
            drawerHistoryAt = 0;
        }

        var refreshHistory = Now >= drawerHistoryAt;
        if (refreshHistory) drawerHistoryAt = Now + 1500;
        DrawerRow? pendingParse = null;
        var thumbToken = drawerThumbCts?.Token ?? CancellationToken.None;

        for (int index = 0; index < drawerRows.Count; index++)
        {
            var row = drawerRows[index];
            var path = row.Item.Files is { Length: > 0 } files ? files[0] : null;
            var newPath = path != row.Path;
            if (newPath)
            {
                row.Path = path;
                row.Duration = row.Position = 0;
                row.Parsed = row.Watched = false;
                row.EmbeddedLanguages = [];
                row.SidecarLanguages = path == null ? [] : Sidecar.Find(path)
                    .Select(subtitle => subtitle.Language).Distinct().ToArray();
            }
            if (path != null && path != row.ThumbPath)
            {
                row.ThumbPath = path;
                _ = LoadImageAsync(row.Thumb, row.Placeholder, path, preferFolderArtwork: false, showRoot: null, thumbToken);
            }
            if (path != null && (newPath || refreshHistory))
                (row.Position, row.Watched, _) = ProgressOf(path);

            var current = !viewingOtherSeason && index == currentIndex;
            if (current && Duration > 0) row.Duration = Duration;
            if (path != null && !row.Parsed) pendingParse ??= row;
            var duration = row.Duration;
            var position = current ? player.Time : row.Position;
            var status = viewingOtherSeason ? "" : EpisodeStatus(index);
            var canSend = !viewingOtherSeason && OffersEpisode(index);
            var badges = new List<string>();
            if (current) badges.Add(T("player.nowPlaying"));
            if (duration > 0)
                badges.Add(position > 0
                    ? $"{Clock(position, duration >= 3600000)} / {Clock(duration, duration >= 3600000)}"
                    : Clock(duration, duration >= 3600000));
            else if (position > 0)
                badges.Add(Clock(position, position >= 3600000));
            var available = current && subtitleChoices.Count > 0
                ? subtitleChoices.Where(t => t.Key >= 0).Select(t => t.Value.Language).Distinct()
                : row.SidecarLanguages.Union(row.EmbeddedLanguages);
            var languages = string.Join("/", available.Select(language => language.ToUpperInvariant()));
            if (languages.Length > 0) badges.Add($"CC {languages}");
            if (status.Length > 0 && !canSend) badges.Add(status);
            var detail = string.Join("  ·  ", badges);
            if (row.Detail.Text != detail) row.Detail.Text = detail;
            row.ActiveBar.IsVisible = current;
            row.WatchedBadge.IsVisible = row.Watched;
            row.Card.Background = current ? currentEpisodeBrush : episodeBrush;
            row.Card.BorderBrush = current ? currentEpisodeBorderBrush : episodeBorderBrush;
            row.Send.IsVisible = !viewingOtherSeason && epoch != "" && path != null && (!Group || host) && Flow(index).CanSend &&
                transfer.State is "idle" or "sent" or "received";
            row.Send.Content = T(Group ? "playlist.sendToMissing" : "playlist.send");
            if (Group && !viewingOtherSeason)
                ToolTip.SetTip(row.Card, string.Join("\n", members.Where(m => m.PeerId != selfId).Select(m => $"{m.Name} · {T(HasEpisode(m, index) ? "playlist.ready" : "playlist.missing")}")));
        }

        if (drawerParse == null && pendingParse?.Path is string pendingPath)
            _ = ParseDrawerRow(pendingParse, pendingPath);
    }

    private void AddDrawerRow(QueueItem item, int index, int seasonIndex)
    {
        var episode = Episode.Parse(item.Name);
        var title = episode.Title.Length == 0 ? item.Name : episode.Title;
        var label = new TextBlock
        {
            Text = episode.Token.Length == 0 || episode.Token == title ? title : $"{episode.Token}  {title}",
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13
        };
        var detail = new TextBlock
        {
            FontSize = 11,
            Foreground = Brushes.LightGray,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var thumbImage = new Image { Stretch = Stretch.UniformToFill };
        var playGlyph = new Avalonia.Controls.Shapes.Path
        {
            Data = (Geometry)this.FindResource("PlayIcon")!,
            FlowDirection = Avalonia.Media.FlowDirection.LeftToRight,
            Fill = amberBrush,
            Width = 12,
            Height = 14,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.6
        };
        var thumbHost = new Grid { Width = 96, Height = 54, Background = drawerThumbBg };
        thumbHost.Children.Add(playGlyph);
        thumbHost.Children.Add(thumbImage);
        var thumbBorder = new Border
        {
            Width = 96,
            Height = 54,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = thumbHost
        };

        var watchedBadge = BuildWatchedBadge(fontSize: 10, padding: new Thickness(6, 1));
        watchedBadge.IsVisible = false;
        watchedBadge.HorizontalAlignment = HorizontalAlignment.Right;

        var textStack = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Children = { label, detail }
        };

        var send = new Button
        {
            Content = T("playlist.send"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Focusable = false,
            Cursor = new Cursor(StandardCursorType.Hand),
            IsVisible = false
        };
        send.Classes.Add("drawer-send");

        var rightColumn = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { watchedBadge, send }
        };

        var rowContent = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(10, 6, 10, 6),
            Children = { thumbBorder, textStack, rightColumn }
        };
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(rightColumn, 2);

        var activeBar = new Border
        {
            Width = 3,
            Background = amberBrush,
            CornerRadius = new CornerRadius(2, 0, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsVisible = false,
            IsHitTestVisible = false
        };

        var open = new Button
        {
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false,
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var cardBody = new Grid { Children = { open, activeBar, rowContent } };
        var card = new Border
        {
            Background = episodeBrush,
            BorderBrush = episodeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = cardBody
        };
        ToolTip.SetTip(card, item.Name);
        open.Click += (_, _) =>
        {
            if (seasonIndex >= 0 && seasonIndex != activeSeasonIndex && seasonIndex < detectedSeasons.Length)
                SwitchToSeasonEpisode(seasonIndex, index);
            else
                SelectEpisode(index);
        };
        send.Click += (_, e) =>
        {
            e.Handled = true;
            if (seasonIndex != activeSeasonIndex) return;
            if (!Group) { SelectEpisode(index); return; }
            if (!host || item.Files is not { Length: > 0 } paths) return;
            var missing = guests.Where(x => !HasEpisode(x.Value, index)).Select(x => x.Key).ToArray();
            HideDrawer();
            ShowInspector(0);
            _ = StartUpload([paths[0]], 0, false, prefs.PreferredOnly, missing);
            RestoreFocus();
        };
        EpisodeRows.Children.Add(card);
        drawerRows.Add(new DrawerRow(item, card, open, send, activeBar, watchedBadge, detail, thumbImage, playGlyph, seasonIndex, index));
    }

    private void SwitchToSeasonEpisode(int seasonIdx, int episodeIdx)
    {
        if (seasonIdx < 0 || seasonIdx >= detectedSeasons.Length) return;
        var season = detectedSeasons[seasonIdx];
        if (episodeIdx < 0 || episodeIdx >= season.VideoPaths.Length) return;
        var selected = season.VideoPaths[episodeIdx];
        if (!File.Exists(selected)) { Notice(T("errors.fileGone")); return; }

        var allKnown = detectedSeasons.SelectMany(s => s.VideoPaths).ToArray();
        HideDrawer();
        var subs = Sidecar.Find(selected).Select(s => s.Path).ToArray();
        var audios = Sidecar.FindAudio(selected).Select(a => a.Path).ToArray();
        LoadVideo(selected, subs, audios: audios);
        if (loaded && movie == selected)
        {
            SetLocalQueue(allKnown, selected);
            if (peer == null) playOnLoad = true;
        }
    }

    private async Task ParseDrawerRow(DrawerRow row, string path)
    {
        using var request = new CancellationTokenSource();
        drawerParse = request;
        try
        {
            var metadata = await browser.ReadEpisodeMedia(path, request.Token);
            if (!request.IsCancellationRequested && drawerQueue == queue && row.Path == path)
            {
                if (metadata.Duration > 0) row.Duration = metadata.Duration;
                row.EmbeddedLanguages = metadata.Languages;
                row.Parsed = true;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            drawerParse = null;
        }
    }
}
