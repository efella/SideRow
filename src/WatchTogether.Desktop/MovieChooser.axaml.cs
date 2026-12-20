using System.ComponentModel;
using System.Text;
using System.Runtime.InteropServices;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;

namespace WatchTogether.Desktop;

public partial class MovieChooser : UserControl
{
    internal sealed class Row(string name, int depth, string? file=null) : INotifyPropertyChanged
    {
        private static readonly Geometry Right=Geometry.Parse("M0,0 L6,5 L0,10 Z");
        private static readonly Geometry Down=Geometry.Parse("M0,0 L10,0 L5,6 Z");
        public string Name { get; }=name;
        public Row? Parent { get; init; }
        public Episode? EpisodeInfo { get; }=file==null ? null : Episode.Parse(file);
        public string Label => EpisodeInfo switch
        {
            { Title.Length: 0 } => Path.GetFileNameWithoutExtension(Name),
            { Token.Length: >0, Series.Length: >0 } ep => $"{ep.Series} — {ep.Token}" + (ep.Title==ep.Series?"":" · "+ep.Title),
            { Token.Length: >0 } episode when episode.Token!=episode.Title => $"{episode.Token}  {episode.Title}",
            {} episode => episode.Title,
            _ => Name
        };
        public string Badges => EpisodeInfo?.Badges ?? "";
        public bool HasBadges => Badges.Length>0;
        public bool Watched { get; init; }
        public string? FilePath { get; }=file;
        public bool Folder => FilePath==null;
        public bool Expanded { get; set; }
        public int Count { get; set; }
        public string Detail => Folder ? Count==1 ? "1 movie" : $"{Count} movies" : Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
        public Geometry Chevron => Expanded ? Down : Right;
        public FontWeight Weight => Folder ? FontWeight.SemiBold : FontWeight.Normal;
        public Thickness Indent => new(Math.Min(depth,8)*14,0,0,0);
        public List<Row> Children { get; }=[];
        public long Bytes { get; private set; }=-1;
        public long Milliseconds { get; private set; }=-1;
        public string Video { get; private set; }="";
        public string Subtitles { get; private set; }="";
        public bool HasSubtitles { get; private set; }
        public bool HasSubtitleStatus => Subtitles.Length>0;
        public bool PreferredMissing { get; private set; }
        public string Size => Folder ? "" : Bytes switch
        {
            <0 => "—",
            <1024 => $"{Bytes} B",
            <1024*1024 => $"{Bytes/1024d:0.#} KB",
            <1024L*1024*1024 => $"{Bytes/(1024d*1024):0.#} MB",
            _ => $"{Bytes/(1024d*1024*1024):0.#} GB"
        };
        public string Duration => Folder ? "" : Milliseconds<0 ? "—" :
            $"{Milliseconds/3600000}:{Milliseconds/60000%60:00}:{Milliseconds/1000%60:00}";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetMetadata(long bytes, long duration, string? video, IEnumerable<string> languages,
            IReadOnlyList<string> preferred, bool parsed)
        {
            Bytes=bytes;
            Milliseconds=duration;
            Video=video ?? Detail;
            var available=languages.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            HasSubtitles=available.Length>0;
            PreferredMissing=parsed && preferred.Count>0 && !available.Contains(preferred[0]);
            Subtitles=string.Join(" · ",new[] {
                available.Length>0 ? "CC "+string.Join("/",available).ToUpperInvariant() : "",
                PreferredMissing ? "Preferred CC unavailable" : ""
            }.Where(value=>value.Length>0));
            foreach (var property in new[] { nameof(Size), nameof(Duration), nameof(Video),
                nameof(Subtitles), nameof(HasSubtitles), nameof(HasSubtitleStatus), nameof(PreferredMissing) })
                PropertyChanged?.Invoke(this,new(property));
        }
    }

    private static readonly StringComparer NaturalName=StringComparer.Create(CultureInfo.CurrentCulture,
        CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);
    private static readonly string[] AdditionalSubtitleExtensions=[".sub",".idx",".smi",".ttml"];
    private static readonly IComparer<Row> NaturalRow=Comparer<Row>.Create((a,b)=>
        a.FilePath is {} left && b.FilePath is {} right
            ? Episode.Compare(left,right)
            : NaturalName.Compare(a.Name,b.Name));
    private readonly Row root=new("",-1);
    private readonly List<Row> folders=[];
    private TaskCompletionSource<string?>? choice;
    private CancellationTokenSource? metadata;
    private int movieCount;

    internal IReadOnlyList<Row> Rows { get; private set; }=[];
    public bool SendSelected { get; private set; }
    public bool PlaySelected { get; private set; }
    public string[] PreferredLanguages { get; set; }=[];
    public Func<string,(long Position,bool Watched,long Updated)> Progress { get; set; }=_=>default;
    public string[] LibraryOrder { get; private set; }=[];
    public string[] SeasonSelection { get; private set; }=[];
    public int SeasonStart { get; private set; }
    public bool DefaultPreferredOnly {get;set;}
    public bool PreferredOnly { get; private set; }
    private sealed record SeasonGroup(string Label, Row[] Files)
    {
        public override string ToString()=>Label;
    }
    public event Action? RefreshRequested;

    public MovieChooser()
    {
        InitializeComponent();
        SearchBox.Watermark = DesktopKeys.Label(SearchBox.Watermark ?? "");
        IsVisible=false;
        CloseButton.Click+=(_,_)=>Cancel();
        RefreshButton.Click+=(_,_)=>RefreshRequested?.Invoke();
        SearchBox.TextChanged+=(_,_)=>RefreshRows();
        SortBox.SelectionChanged+=(_,_)=>RefreshRows(MovieList.SelectedItem as Row);
        ExpandButton.Click+=(_,_)=>{
            bool expand=folders.Any(row=>!row.Expanded);
            foreach(var folder in folders) folder.Expanded=expand;
            RefreshRows();
        };
        MovieList.AddHandler(TappedEvent, (_,e)=>{
            if(e.Source is Visual v && v.FindAncestorOfType<Button>(includeSelf:true)==null &&
               v.FindAncestorOfType<ListBoxItem>(includeSelf:true) is {} item)
                Activate(MovieList.IndexFromContainer(item));
        }, RoutingStrategies.Bubble, true);
        MovieList.AddHandler(KeyDownEvent, Navigate, RoutingStrategies.Tunnel);
        SeasonGroupBox.SelectionChanged+=(_,_)=>SetSeasonRange();
        RangeFrom.SelectionChanged+=(_,_)=>SetStartingEpisode();
        RangeTo.SelectionChanged+=(_,_)=>SetStartingEpisode();
        SendSeasonButton.Click+=(_,_)=>SendSeason();
    }

    public void FocusSearch()
    {
        if(!IsVisible) return;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    internal Task<string?> Choose(string directory, string[] movies)
    {
        Cancel();
        SendSelected=false;
        PlaySelected=false;
        SeasonSelection=[];
        SeasonStart=0;
        PreferredOnly=false;
        SearchBox.Text="";
        var byPath=new Dictionary<string,Row>();
        var files=new List<Row>();
        string? resume=null;
        long resumeUpdated=long.MinValue;
        long resumePosition=0;
        foreach(var path in movies)
        {
            var parts=Path.GetRelativePath(directory,path).Split(Path.DirectorySeparatorChar);
            // Hide internal per-episode storage directories in received seasons.
            if(parts.Length>=2 && System.Text.RegularExpressions.Regex.IsMatch(parts[^2],@"^Watch Together [0-9a-f]{20}$") &&
                System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)))??"", @"^Watch Together Season [0-9a-f]{16}$"))
            {
                parts=[..parts[..^2],parts[^1]];
                if(parts.Length>=2)
                {
                    var item=Episode.Parse(path);
                    parts[^2]=(item.Series==""?"Received episodes":item.Series)+(item.Season is int n?$" · Season {n}":"");
                }
            }
            var parent=root;
            string key="";
            for(int i=0;i<parts.Length-1;i++)
            {
                key=Path.Combine(key,parts[i]);
                if(!byPath.TryGetValue(key,out var folder))
                {
                    byPath[key]=folder=new Row(parts[i],i) {Parent=parent};
                    parent.Children.Add(folder);
                    folders.Add(folder);
                }
                folder.Count++;
                parent=folder;
            }
            var progress=Progress(path);
            var row=new Row(parts[^1],parts.Length-1,path) {Parent=parent,Watched=progress.Watched};
            row.SetMetadata(-1,-1,null,[],[],false);
            if(!progress.Watched && progress.Position>0 && progress.Updated>resumeUpdated)
            {
                resume=path;
                resumeUpdated=progress.Updated;
                resumePosition=progress.Position;
            }
            parent.Children.Add(row);
            files.Add(row);
        }
        rootLabel=new DirectoryInfo(directory).Name;
        ToolTip.SetTip(Crumbs,directory);
        Breadcrumb(root);
        movieCount=movies.Length;
        LibraryOrder=OrderedFiles(root).Select(row=>row.FilePath!).ToArray();
        ContinueCard.IsVisible=resume!=null;
        ResumeButton.CommandParameter=resume;
        if(resume!=null)
            ResumeLabel.Text=$"{files.First(row=>row.FilePath==resume).Label}  ·  {TimeSpan.FromMilliseconds(resumePosition):hh\\:mm\\:ss}";
        ConfigureSeasonGroups(files);
        ExpandButton.IsVisible=folders.Count>0;
        choice=new(TaskCreationOptions.RunContinuationsAsynchronously);
        IsVisible=true;
        RefreshRows();
        MovieList.Focus();
        metadata=new();
        var preferred=PreferredLanguages.TakeWhile(x=>x!="off").Select(Sidecar.LanguageCode)
            .Where(language=>language is not ("off" or "und")).Distinct().ToArray();
        _=LoadMetadata(files,metadata,preferred);
        return choice.Task;
    }

    internal static string CodecName(uint codec) => Encoding.ASCII.GetString(BitConverter.GetBytes(codec)).TrimEnd((char)0).Trim().ToUpperInvariant();
    private readonly SemaphoreSlim parseLock=new(1,1);
    private readonly Lazy<LibVLC> parser = new(() => OperatingSystem.IsWindows()
        ? new LibVLC("--no-metadata-network-access", "--no-sub-autodetect-file",
            "--no-video", "--no-audio", "--no-spu", "--start-paused")
        : new LibVLC("--no-metadata-network-access"));
    internal async Task DrainMetadata()
    {
        // Finish() cancels the queue. Let the in-flight native parse return
        // before switching playback or releasing the parser engine.
        await parseLock.WaitAsync();
        parseLock.Release();
    }

    internal async Task StopParser()
    {
        Cancel();
        await parseLock.WaitAsync();
        try { if(parser.IsValueCreated) parser.Value.Dispose(); }
        finally { parseLock.Release(); }
    }

    // Avoid disposing native media from inside VLC's parse-completion callback.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StartParse(IntPtr media, int options, int timeout);
    private static readonly Lazy<StartParse> parseLocal=new(()=>{
        var library=OperatingSystem.IsWindows()
            ? Path.Combine(AppContext.BaseDirectory,"libvlc","win-x64","libvlc.dll")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(AppContext.BaseDirectory,"vlc","lib","libvlc.dylib")
                : "libvlc.so.5";
        var handle=NativeLibrary.Load(library);
        return Marshal.GetDelegateForFunctionPointer<StartParse>(NativeLibrary.GetExport(handle,"libvlc_media_parse_with_options"));
    });

    private async Task<bool> ParseLocal(Media media)
    {
        // ParsedStatus is published BEFORE LibVLC dispatches ParsedChanged.
        // Polling it can free the event manager underneath the native sender.
        // Resume off the callback thread and detach (under VLC's event lock)
        // before the caller releases its Media. Don't cancel an active parse
        // just because the chooser was closed.
        var result = new TaskCompletionSource<MediaParsedStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Parsed(object? sender, MediaParsedChangedEventArgs e) => result.TrySetResult(e.ParsedStatus);
        // VLC 3.0.24's Windows preparser starts an artwork fetcher even for
        // local-only scans. Its CloseWorker can crash in vlc_join. A paused
        // input publishes the same track metadata without that fetcher.
        using var probe = OperatingSystem.IsWindows() ? new MediaPlayer(parser.Value) : null;
        media.ParsedChanged += Parsed;
        try
        {
            if (probe != null)
            {
                if (!probe.Play(media)) return false;
            }
            else if (parseLocal.Value(media.NativeReference, (int)MediaParseOptions.ParseLocal, 2000) != 0)
                return false;
            if (await Task.WhenAny(result.Task, Task.Delay(3000)).ConfigureAwait(false) != result.Task && probe == null)
                media.ParseStop();
            return result.Task.IsCompletedSuccessfully && result.Task.Result == MediaParsedStatus.Done;
        }
        finally
        {
            media.ParsedChanged -= Parsed;
            if (probe != null)
            {
                probe.Stop();
                probe.Media = null;
            }
        }
    }

    internal async Task<(long Duration, string[] Languages)> ReadEpisodeMedia(string path, CancellationToken token)
    {
        await parseLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                using var media = new Media(parser.Value, path, FromType.FromPath);
                if(path.EndsWith(".ts",StringComparison.OrdinalIgnoreCase)) media.AddOption(":demux=avformat");
                if (!await ParseLocal(media).ConfigureAwait(false))
                    return (0L, Array.Empty<string>());
                var languages = (media.Tracks ?? []).Where(track => track.TrackType == TrackType.Text)
                    .Select(track => Sidecar.LanguageCode(track.Language ?? "")).Distinct().ToArray();
                return (media.Duration, languages);
            }, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or VLCException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return (0L, []);
        }
        finally
        {
            parseLock.Release();
        }
    }

    partial void TraceProbe(string stage);

    private async Task LoadMetadata(List<Row> files, CancellationTokenSource request, string[] preferred)
    {
        var token=request.Token;
        await parseLock.WaitAsync();
        try
        {
            // Avoid starting native probes for a chooser immediately dismissed or reopened.
            await Task.Delay(150, token);
            await Task.Run(async ()=>{
                if(token.IsCancellationRequested) return;

                var engine=parser.Value;

                foreach(var row in files)
                {
                    if(token.IsCancellationRequested) break;
                    var path=row.FilePath!;
                    long bytes=-1, duration=-1;
                    string? video=null;
                    var languages=new List<string>();
                    bool parsed=false;
                    try
                    {
                        bytes=new FileInfo(path).Length;
                        languages.AddRange(Sidecar.Find(path).Select(subtitle=>subtitle.Language));
                        if(AdditionalSubtitleExtensions.Any(extension=>File.Exists(Path.ChangeExtension(path,extension))))
                            languages.Add("und");
                        TraceProbe("Creating media");
                        using var media=new Media(engine,path,FromType.FromPath);
                        if(path.EndsWith(".ts",StringComparison.OrdinalIgnoreCase)) media.AddOption(":demux=avformat");

                        TraceProbe($"Parsing {Path.GetExtension(path)}");
                        if(parsed=await ParseLocal(media).ConfigureAwait(false))
                        {
                            TraceProbe("Reading tracks");
                            duration=media.Duration;
                            foreach(var track in media.Tracks ?? [])
                            {
                                if(track.TrackType==TrackType.Text)
                                    languages.Add(Sidecar.LanguageCode(track.Language ?? ""));
                                if(track.TrackType!=TrackType.Video || video!=null) continue;
                                var format=CodecName(track.Codec);
                                video=$"{track.Data.Video.Width}×{track.Data.Video.Height} {format}".TrimEnd();
                            }
                        }
                        TraceProbe("Releasing media");
                    }
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException or VLCException)
                    {
                        // Keep the metadata already available for an unreadable file.
                    }
                    TraceProbe("Updating metadata");
                    await Dispatcher.UIThread.InvokeAsync(()=>{
                        if(!token.IsCancellationRequested)
                            row.SetMetadata(bytes,duration,video,languages,preferred,parsed);
                    });
                }
            },token);
            if(metadata==request && SortBox.SelectedIndex>=2) RefreshRows(MovieList.SelectedItem as Row);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) {}
        catch(Exception error) when(error is VLCException or DllNotFoundException or EntryPointNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
        finally
        {
            if(metadata==request) metadata=null;
            request.Dispose();
            parseLock.Release();
        }
    }

    private static IEnumerable<Row> OrderedFiles(Row parent)
    {
        foreach(var row in parent.Children.OrderByDescending(row=>row.Folder).ThenBy(row=>row,NaturalRow))
        {
            if(row.Folder)
            {
                foreach(var file in OrderedFiles(row)) yield return file;
            }
            else yield return row;
        }
    }

    private bool allowSeasonSelection=true;
    internal bool AllowSeasonSelection
    {
        get => allowSeasonSelection;
        set
        {
            if (allowSeasonSelection==value) return;
            allowSeasonSelection=value;
            SeasonPanel.IsVisible=value && SeasonGroupBox.ItemCount>0;
            if (!value) SeasonPanel.IsExpanded=false;
        }
    }

    private void ConfigureSeasonGroups(List<Row> files)
    {
        var groups=files.Where(row=>row.EpisodeInfo?.Number!=null).GroupBy(row=>(
                row.Parent,
                Series: row.EpisodeInfo?.Series.ToUpperInvariant() ?? "",
                Season: row.EpisodeInfo?.Season))
            .Select(group=>{
                var ordered=group.OrderBy(row=>row,NaturalRow).ToArray();
                var episode=ordered[0].EpisodeInfo;
                var label=episode?.Season is int season
                    ? $"{episode.Series} · Season {season}"
                    : group.Key.Series!="" ? episode!.Series : group.Key.Parent==root ? rootLabel : group.Key.Parent?.Name ?? rootLabel;
                return new SeasonGroup($"{label} ({ordered.Length})",ordered);
            })
            .OrderByDescending(group=>group.Files.Length>1 && group.Files[0].EpisodeInfo?.Number!=null)
            .ThenBy(group=>group.Label,NaturalName).ToArray();
        SeasonPanel.IsVisible=AllowSeasonSelection && groups.Length>0;
        SeasonGroupBox.ItemsSource=groups;
        SeasonGroupBox.SelectedIndex=groups.Length>0 ? 0 : -1;
        SubtitleMode.SelectedIndex=DefaultPreferredOnly?1:0;
        SetSeasonRange();
    }

    private void SetSeasonRange()
    {
        var files=(SeasonGroupBox.SelectedItem as SeasonGroup)?.Files ?? [];
        var labels=files.Select(row=>row.Label).ToArray();
        RangeFrom.ItemsSource=labels;
        RangeTo.ItemsSource=labels;
        RangeFrom.SelectedIndex=files.Length>0 ? 0 : -1;
        RangeTo.SelectedIndex=files.Length-1;
        SetStartingEpisode();
    }

    private void SetStartingEpisode()
    {
        var files=(SeasonGroupBox.SelectedItem as SeasonGroup)?.Files ?? [];
        int from=RangeFrom.SelectedIndex, to=RangeTo.SelectedIndex;
        bool valid=from>=0 && to>=from && to<files.Length;
        StartingEpisode.ItemsSource=valid ? files[from..(to+1)].Select(row=>row.Label).ToArray() : Array.Empty<string>();
        StartingEpisode.SelectedIndex=valid ? 0 : -1;
        SendSeasonButton.IsEnabled=valid;
    }

    private void SendSeason()
    {
        if(!AllowSeasonSelection || SeasonGroupBox.SelectedItem is not SeasonGroup group) return;
        int from=RangeFrom.SelectedIndex, to=RangeTo.SelectedIndex, start=StartingEpisode.SelectedIndex;
        if(from<0 || to<from || to>=group.Files.Length || start<0 || start>to-from) return;
        SeasonSelection=group.Files[from..(to+1)].Select(row=>row.FilePath!).ToArray();
        SeasonStart=start;
        PreferredOnly=SubtitleMode.SelectedIndex==1;
        SendSelected=true;
        Finish(SeasonSelection[start]);
    }

    private void ResumeClick(object? sender, RoutedEventArgs e)
    {
        if(sender is Button { CommandParameter: string path })
        {
            PlaySelected=true;
            Finish(path);
        }
    }

    private string rootLabel="";

    private void Breadcrumb(Row folder)
    {
        var trail=new Stack<Row>();
        for(Row? p=folder;p!=null;p=p.Parent) trail.Push(p);
        Crumbs.Children.Clear();
        foreach(var part in trail)
        {
            if(part!=root) Crumbs.Children.Add(new TextBlock {Text="›",VerticalAlignment=Avalonia.Layout.VerticalAlignment.Center});
            var button=new Button { Content=part==root?rootLabel:part.Name, Padding=new Thickness(5,2),
                Background=Brushes.Transparent, BorderThickness=new Thickness(0) };
            button.Click+=(_,_)=>{
                SearchBox.Text="";
                foreach(var f in folders) f.Expanded=false;
                for(Row? p=part;p!=null;p=p.Parent) p.Expanded=true;
                RefreshRows(part);
                Breadcrumb(part);
                MovieList.ScrollIntoView(MovieList.SelectedIndex);
            };
            Crumbs.Children.Add(button);
        }
    }

    private void RefreshRows(Row? selected=null)
    {
        if(choice==null) return;
        var rows=new List<Row>();
        string filter=SearchBox.Text?.Trim() ?? "";
        bool filtering=filter.Length>0;
        int shown=0;
        void Append(Row parent, bool insideMatch)
        {
            var ordered=parent.Children.OrderByDescending(x=>x.Folder);
            var sorted=SortBox.SelectedIndex switch
            {
                1 => ordered.ThenByDescending(x=>x,NaturalRow),
                2 => ordered.ThenByDescending(x=>x.Bytes).ThenBy(x=>x,NaturalRow),
                3 => ordered.ThenByDescending(x=>x.Milliseconds).ThenBy(x=>x,NaturalRow),
                _ => ordered.ThenBy(x=>x,NaturalRow)
            };
            foreach(var row in sorted)
            {
                bool matches=insideMatch || row.Name.Contains(filter,StringComparison.CurrentCultureIgnoreCase)
                    || row.Label.Contains(filter,StringComparison.CurrentCultureIgnoreCase);
                if(!row.Folder)
                {
                    if(!filtering || matches) { rows.Add(row); shown++; }
                    continue;
                }
                int index=rows.Count;
                rows.Add(row);
                if(filtering || row.Expanded) Append(row,matches && filtering);
                if(filtering && rows.Count==index+1) rows.RemoveAt(index);
            }
        }
        Append(root,false);
        Rows=rows;
        MovieList.ItemsSource=rows;
        MovieList.SelectedIndex=Math.Max(0,rows.IndexOf(selected!));
        ExpandButton.IsEnabled=!filtering;
        ExpandButton.Content=folders.All(row=>row.Expanded)?"Collapse all":"Expand all";
        Summary.Text=filtering ? $"{shown} of {movieCount} movies" :
            $"{movieCount} movies" + (folders.Count==0 ? "" : $"  ·  {folders.Count} " + (folders.Count==1?"folder":"folders"));
    }

    private void Navigate(object? sender, KeyEventArgs e)
    {
        if(e.Source is Visual view && view.FindAncestorOfType<Button>(includeSelf:true)!=null) return;
        if(MovieList.SelectedItem is not Row row) return;
        if(e.Key is Key.Enter or Key.Space || row.Folder &&
            (e.Key==Key.Right && !row.Expanded || e.Key==Key.Left && row.Expanded))
        {
            e.Handled=true;
            Activate(MovieList.SelectedIndex);
        }
    }

    private void PlayClick(object? sender, RoutedEventArgs e)
    {
        if(sender is Button { DataContext: Row { FilePath: {} path } })
        {
            PlaySelected=true;
            Finish(path);
        }
    }

    private void SendClick(object? sender, RoutedEventArgs e)
    {
        if(sender is Button { DataContext: Row { FilePath: {} path } })
        {
            SendSelected=true;
            Finish(path);
        }
    }

    internal void Activate(int index)
    {
        if(index<0 || index>=Rows.Count) return;
        var row=Rows[index];
        if(!row.Folder) { Finish(row.FilePath); return; }
        if(!ExpandButton.IsEnabled) return;
        row.Expanded=!row.Expanded;
        Breadcrumb(row.Expanded?row:row.Parent??root);
        RefreshRows(row);
        MovieList.Focus();
    }

    internal void Cancel()=>Finish(null);

    private void Finish(string? path)
    {
        metadata?.Cancel();
        metadata=null;
        IsVisible=false;
        MovieList.ItemsSource=null;
        SeasonGroupBox.ItemsSource=null;
        ResumeButton.CommandParameter=null;
        Rows=[];
        folders.Clear();
        root.Children.Clear();
        Crumbs.Children.Clear();
        choice?.TrySetResult(path);
        choice=null;
    }
}
