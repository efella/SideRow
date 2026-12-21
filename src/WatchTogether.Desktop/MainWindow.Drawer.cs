using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static WatchTogether.Desktop.TimelineSync;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private sealed class DrawerRow(QueueItem item, Button open, Button send, TextBlock detail)
    {
        public readonly QueueItem Item = item;
        public readonly Button Open = open, Send = send;
        public readonly TextBlock Detail = detail;
        public string? Path;
        public string[] SidecarLanguages = [], EmbeddedLanguages = [];
        public long Duration, Position;
        public bool Watched, Parsed;
    }

    private static readonly IBrush currentEpisodeBrush = Brush.Parse("#403737");
    private static readonly IBrush episodeBrush = Brush.Parse("#282828");
    private readonly List<DrawerRow> drawerRows = [];
    private QueueItem[]? drawerQueue;
    private CancellationTokenSource? drawerParse;
    private long drawerHistoryAt;
    OverlayMotion drawerMotion=null!;
    bool drawerOpen;

    void PlaceDrawer()
    {
        var bottom=FloatingBar.IsVisible?FloatingBar.Bounds.Height+32:10;
        var right=FloatingBar.IsVisible?Math.Max(12,Overlay.Bounds.Width-FloatingBar.Bounds.Right):12;
        DrawerPanel.Width=Math.Clamp(Overlay.Bounds.Width-24,1,446);
        DrawerPanel.MaxHeight=Math.Clamp(Overlay.Bounds.Height-bottom-12,1,520);
        DrawerPanel.Margin=new Thickness(10,8,right,bottom);
    }

    private void SetupDrawer()
    {
        EpisodeDrawer.ClipToBounds=true;
        drawerMotion=new(DrawerPanel,true);
        FloatingBar.PropertyChanged+=(_,e)=>{if(drawerOpen && (e.Property==IsVisibleProperty || e.Property==BoundsProperty)) PlaceDrawer();};
        Overlay.SizeChanged+=(_,_)=>{if(drawerOpen) PlaceDrawer();};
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
            drawerOpen=true;
            EpisodeDrawer.IsVisible=true;
            EpisodeDrawer.IsHitTestVisible=true;
            PlaceDrawer();
            drawerMotion.Show();
            drawerHistoryAt = 0;
            RefreshDrawer();
            if ((uint)currentIndex < drawerRows.Count)
                drawerRows[currentIndex].Open.BringIntoView();

        }
    }

    private async void HideDrawer()
    {
        if(!drawerOpen) return;
        drawerOpen=false;
        EpisodeDrawer.IsHitTestVisible=false;
        drawerMotion.Hide();
        drawerParse?.Cancel();
        RestoreFocus();
        await Task.Delay(200);
        if(drawerOpen) return;
        EpisodeDrawer.IsVisible=false;
        if (drawerQueue != queue || !IsSeries)
        {
            drawerQueue = null;
            drawerRows.Clear();
            EpisodeRows.Children.Clear();
            DrawerTitle.Text = "";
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

        if (drawerQueue != queue)
        {
            drawerParse?.Cancel();
            drawerQueue = queue;
            drawerRows.Clear();
            EpisodeRows.Children.Clear();
            var series = Episode.Parse(queue[Math.Clamp(currentIndex, 0, queue.Length - 1)].Name).Series;
            DrawerTitle.Text = series.Length == 0 ? "Episodes" : series;
            for (int index = 0; index < queue.Length; index++)
                AddDrawerRow(queue[index], index);
            drawerHistoryAt = 0;
        }

        var refreshHistory = Now >= drawerHistoryAt;
        if (refreshHistory) drawerHistoryAt = Now + 1500;
        DrawerRow? pendingParse = null;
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
            if (path != null && (newPath || refreshHistory))
                (row.Position, row.Watched, _) = ProgressOf(path);

            var current = index == currentIndex;
            if (current && Duration > 0) row.Duration = Duration;
            if (path != null && !row.Parsed) pendingParse ??= row;
            var duration = row.Duration;
            var position = current ? player.Time : row.Position;
            var status = EpisodeStatus(index);
            var canSend = status.Equals("Send", StringComparison.OrdinalIgnoreCase);
            var badges = new List<string>();
            if (current) badges.Add("Now playing");
            if (row.Watched) badges.Add("Watched");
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
            row.Open.Background = current ? currentEpisodeBrush : episodeBrush;
            row.Send.IsVisible = epoch != "" && path != null && (!Group || host) && Flow(index).CanSend &&
                transfer.State is "idle" or "sent" or "received";
            row.Send.Content=Group?"Send to missing":"Send";
            if(Group) ToolTip.SetTip(row.Open,string.Join("\n",members.Where(m=>m.PeerId!=selfId).Select(m=>$"{m.Name} · {(HasEpisode(m,index)?"Ready":"Missing")}")));
        }

        if (drawerParse == null && pendingParse?.Path is string pendingPath)
            _ = ParseDrawerRow(pendingParse, pendingPath);
    }

    private void AddDrawerRow(QueueItem item, int index)
    {
        var episode = Episode.Parse(item.Name);
        var title = episode.Title.Length == 0 ? item.Name : episode.Title;
        var label = new TextBlock
        {
            Text = episode.Token.Length == 0 || episode.Token == title ? title : $"{episode.Token}  {title}",
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeight.SemiBold
        };
        var detail = new TextBlock
        {
            FontSize = 11,
            Foreground = Brushes.LightGray,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(label);
        content.Children.Add(detail);
        var open = new Button
        {
            Padding = new Thickness(10, 7),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = content
        };
        var send = new Button
        {
            Content = "Send",
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        send.Classes.Add("flat");
        ToolTip.SetTip(open, item.Name);
        open.Click += (_, _) => SelectEpisode(index);
        send.Click += (_, _) =>
        {
            if(!Group) {SelectEpisode(index);return;}
            if(!host || item.Files is not {Length:>0} paths) return;
            var missing=guests.Where(x=>!HasEpisode(x.Value,index)).Select(x=>x.Key).ToArray();
            HideDrawer(); ShowInspector(0);
            _=StartUpload([paths[0]],0,false,prefs.PreferredOnly,missing);
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(send, 1);
        grid.Children.Add(open);
        grid.Children.Add(send);
        EpisodeRows.Children.Add(grid);
        drawerRows.Add(new DrawerRow(item, open, send, detail));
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
