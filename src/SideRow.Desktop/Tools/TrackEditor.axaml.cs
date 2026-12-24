using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace SideRow.Desktop;

public partial class TrackEditor : Window
{
    readonly MuxCoordinator mux = null!;
    readonly ToolWork work;
    readonly Dictionary<MuxTrack, Action> refresh = [];
    readonly Dictionary<MuxTrack, string> delays = [];
    MuxTrack? selected;
    MuxJob? job;
    string chapterText = "";
    bool binding;
    static readonly string[] Videos = [".mp4",".mkv",".m4v",".mov",".avi",".ts",".webm"];

    public TrackEditor()
    {
        InitializeComponent();
        FlowDirection = Localization.Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);
        work = new(this, Workspace, StopJob, Bar, Status, Activity, Actions, ReviewActions);
        Workspace.IsEnabled = false;
    }

    internal TrackEditor(MuxCoordinator mux, string? source, string[]? attached = null) : this()
    {
        this.mux = mux;
        Workspace.IsEnabled = true;
        Opened += async (_, _) => { if (source != null) await Open(source, attached); };
        Browse.Click += async (_, _) => await Open(null);
        AddTrack.Click += async (_, _) => await work.Run("Adding tracks…", async token =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Add subtitles or audio", AllowMultiple = true });
            await AddFiles(files.Select(f => f.TryGetLocalPath()).OfType<string>(), token);
        });
        DragDrop.SetAllowDrop(this,true);
        AddHandler(DragDrop.DragOverEvent, (_,e) =>
        {
            DropHint.IsVisible = Workspace.IsEnabled && Edit.IsVisible && e.DataTransfer.TryGetFiles()?.Any() == true;
            e.DragEffects = DropHint.IsVisible ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragLeaveEvent, (_,_) => DropHint.IsVisible = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, async (_,e) =>
        {
            e.Handled = true;
            DropHint.IsVisible = false;
            if (!Workspace.IsEnabled || !Edit.IsVisible) return;
            var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            if (job == null)
            {
                var video = files.FirstOrDefault(p => Videos.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase));
                if (video == null) { work.Update("Open a video before adding tracks."); return; }
                await Open(video);
                files.Remove(video);
            }
            if (job != null && files.Count != 0) await work.Run("Adding tracks…", token => AddFiles(files, token));
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        Rows.SelectionChanged += (_,_) => Inspect((Rows.SelectedItem as Control)?.Tag as MuxTrack);
        TrackTitle.TextChanging += (_,_) => Change(t => t.Title = TrackTitle.Text);
        LanguagePicker.SelectionChanged += (_,_) =>
        {
            if (LanguagePicker.SelectedItem is TrackLanguage l) Change(t => t.Language = l.Code);
        };
        Delay.TextChanging += (_,_) => Change(t => delays[t] = Delay.Text ?? "");
        Standard.IsCheckedChanged += (_,_) => Change(t => t.IsDefault = Standard.IsChecked == true);
        Forced.IsCheckedChanged += (_,_) => Change(t => t.IsForced = Forced.IsChecked == true);
        Hearing.IsCheckedChanged += (_,_) => Change(t => t.IsHearingImpaired = Hearing.IsChecked == true);
        Mode.SelectionChanged += (_,_) => Change(t =>
        {
            if (t.TrackType == "audio") t.AudioAction = Mode.SelectedIndex == 1 ? new { kind="convertAac", bitrateKbps=192 } : null;
            if (t.TrackType == "subtitle") t.SubtitleMode = Mode.SelectedIndex == 1 ? "burnIn" : "soft";
        });
        Replace.IsCheckedChanged += (_,_) => Preview.Content = Replace.IsChecked == true ? "Replace Original" : "Save As…";
        ToolTip.SetTip(Details, "Video and audio are copied unless conversion is selected. Click to review compatibility and the FFmpeg command.");
        Details.Click += async (_,_) => { if (job != null) await work.Run("Checking compatibility…", PreviewPlan); };
        Preview.Click += async (_, _) => await work.Run("Checking compatibility…", async token =>
        {
            await PreviewPlan(token);
            if (issues) return;
            Review.IsVisible = false;
            Edit.IsVisible = true;
            if (Replace.IsChecked == true) await ReplaceFile(token);
            else await Save(token);
        });
        SaveCopy.Click += async (_, _) => await work.Run("Choose a new file…", Save);
        Back.Click += (_, _) => { Review.IsVisible = false; Edit.IsVisible = true; work.Update(""); };
    }

    static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    async Task AddFiles(IEnumerable<string> files, CancellationToken token) =>
        await Import(files.Select(Sidecar.Describe), token, automatic: false);

    async Task Import(IEnumerable<Sidecar> files, CancellationToken token, bool automatic)
    {
        var known = job!.Tracks.Select(t => Path.GetFullPath(t.SourcePath)).ToHashSet(Paths);
        var skipped = new List<string>();
        foreach (var sidecar in files)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(sidecar.Path);
            if (!known.Add(path)) continue;
            var first = job.Tracks.Count;
            try
            {
                await mux.Add(job, new(path, sidecar.Language == "und" ? null : EpisodeEmbedQueue.Language(sidecar.Language),
                    sidecar.Forced, sidecar.Sdh), token);
            }
            catch (Exception ex) when (automatic && ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
            {
                skipped.Add(Path.GetFileName(path));
                continue;
            }
            foreach (var track in job.Tracks.Skip(first))
            {
                // A standalone audio file often marks its only stream as default.
                if (automatic) track.IsDefault = false;
                AddRow(track);
            }
            if (automatic) continue;
            Pages.SelectedIndex = 0;
            Rows.SelectedIndex = first;
            Rows.ScrollIntoView(first);
        }
        work.Update(skipped.Count == 0 ? "" : "Could not read external files · " + string.Join(", ", skipped));
    }

    Task Open(string? path, string[]? attached = null) => work.Run("Reading streams…", async token =>
    {
        if (path == null)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Choose a video",
                FileTypeFilter = [new FilePickerFileType("Video") { Patterns = Videos.Select(v => "*" + v).ToArray() }]
            });
            path = files.FirstOrDefault()?.TryGetLocalPath();
        }
        if (path == null) { work.Update(""); return; }
        job = await mux.Open(path, token);
        SourceName.Text = TrackLanguage.Title(path);
        ToolTip.SetTip(SourceName, new TextBlock { Text=Path.GetFileName(path), Foreground=Brushes.Silver });
        Rows.Items.Clear();
        delays.Clear();
        refresh.Clear();
        foreach (var track in job.Tracks) AddRow(track);
        Empty.IsVisible = false;
        DropTitle.Text = "Drop to add tracks";
        Rows.SelectedIndex = 0;
        Replace.IsChecked = false;
        Replace.IsEnabled = replacement != null && job.SourceId.Length > 0;
        bool keep = Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".mp4" or ".mov" or ".m4v";
        ((ComboBoxItem)Format.Items[0]!).IsEnabled = keep;
        Format.SelectedIndex = keep ? 0 : 1;
        var meta = job.Metadata;
        MovieTitle.Text = meta.Title;
        ShowName.Text = meta.Show;
        Season.Text = meta.SeasonNumber?.ToString();
        Episode.Text = meta.EpisodeNumber?.ToString();
        Year.Text = meta.Year;
        Genre.Text = meta.Genre;
        Comment.Text = meta.Comment;
        Chapters.Text = chapterText = string.Join("\n", job.Chapters!.Select(c => $"{c.StartMs} {c.Title}"));
        Pages.SelectedIndex = 0;
        Pages.IsEnabled = AddTrack.IsEnabled = Preview.IsEnabled = true;
        work.Update("Checking for external tracks…");
        var companions = await Task.Run(() => Sidecar.Find(path).Concat(Sidecar.FindAudio(path))
            .Concat((attached ?? []).Where(p => File.Exists(p) && !EmbeddedSubtitleRegistry.Suppressed(path,p))
                .Select(Sidecar.Describe)).ToArray(), token);
        await Import(companions, token, automatic: true);
        if (!keep) work.Update(("This input cannot be saved in its original container. MKV is selected. " + Status.Text).TrimEnd());
        UpdateMode();
    });

    void Change(Action<MuxTrack> apply)
    {
        if (binding || selected == null) return;
        apply(selected);
        refresh[selected]();
        UpdateMode();
    }

    void UpdateMode()
    {
        if (job == null) return;
        var active = job.Tracks.Where(t => t.Enabled);
        ModeHint.Text = active.Any(t => t.SubtitleMode == "burnIn") ? "Re-encoding video" :
            active.Any(t => t.AudioAction != null) ? "Re-encoding audio" : "Lossless · Fast";
    }

    void Inspect(MuxTrack? track)
    {
        selected = track;
        Inspector.IsVisible = track?.TrackType is "video" or "audio" or "subtitle";
        if (!Inspector.IsVisible || track == null) return;
        binding = true;
        try
        {
            bool video = track.TrackType == "video", sub = track.TrackType == "subtitle";
            TrackTitle.Text = track.Title;
            Flags.IsVisible = LanguageField.IsVisible = DelayField.IsVisible = !video;
            Forced.IsVisible = Hearing.IsVisible = sub;
            CopyMode.IsVisible = video;
            ModeField.IsVisible = !sub || mux.BurnIn;
            Mode.IsVisible = !video;
            if (video) return;
            var language = TrackLanguage.Find(track.Language);
            LanguagePicker.ItemsSource = TrackLanguage.Choices.Contains(language) ? TrackLanguage.Choices : [language, ..TrackLanguage.Choices];
            LanguagePicker.SelectedItem = language;
            Delay.Text = delays.GetValueOrDefault(track, track.DelayMs.ToString());
            Standard.IsChecked = track.IsDefault;
            Forced.IsChecked = track.IsForced;
            Hearing.IsChecked = track.IsHearingImpaired;
            Mode.ItemsSource = sub ? new[] { "Soft subtitle", "Burn in" } : new[] { "Stream copy", "AAC 192 kb/s" };
            Mode.SelectedIndex = track.AudioAction != null || track.SubtitleMode == "burnIn" ? 1 : 0;
        }
        finally { binding = false; }
    }

    static string Summary(MuxTrack t)
    {
        var codec = t.CodecName.ToLowerInvariant() switch
        {
            "subrip" => "SRT", "webvtt" => "VTT", "h264" => "H.264", "hevc" => "HEVC",
            "hdmv_pgs_subtitle" => "PGS", "dvd_subtitle" => "VobSub", _ => t.CodecName.ToUpperInvariant()
        };
        string? detail = t.TrackType switch
        {
            "video" when t.Height > 0 => $"{t.Height}p",
            "audio" => t.ChannelLayout ?? (t.Channels switch { 1 => "Mono", 2 => "Stereo", > 2 => $"{t.Channels} ch", _ => null }),
            _ => null
        };
        return string.IsNullOrEmpty(detail) ? codec : $"{codec} · {detail}";
    }

    void AddRow(MuxTrack t)
    {
        var row = new Grid { Tag=t, ColumnDefinitions = new("42,64,*,152,132,34"), Margin = new(12,0) };
        void Put(Control control, int column)
        {
            Grid.SetColumn(control,column);
            control.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(control);
        }
        static TextBlock Text(string text) => new() { Text=text, TextTrimming=TextTrimming.CharacterEllipsis, VerticalAlignment=VerticalAlignment.Center };
        var enabled = new CheckBox { IsChecked=t.Enabled };
        Avalonia.Automation.AutomationProperties.SetName(enabled, "Include " + t.TrackType + " " + t.Index);
        Put(enabled,0);
        var (type,fg,bg) = t.TrackType switch
        {
            "video" => ("VID","#C2CDDF","#374050"),
            "audio" => ("AUD","#91DAD8","#203F43"),
            "subtitle" => ("SUB","#F1B95F","#48351F"),
            _ => ("FILE","#C2C2C2","#373737")
        };
        Put(new Border { Background=Brush.Parse(bg),CornerRadius=new(4),HorizontalAlignment=HorizontalAlignment.Left,
            Padding=new(7,3), Child=new TextBlock { Text=type,FontSize=11,FontWeight=FontWeight.Bold,Foreground=Brush.Parse(fg) } },1);
        var label = Text("");
        label.Margin = new(0,0,12,0);
        var description = new DockPanel { Margin=new(0,0,12,0) };
        if (!t.IsOriginal)
        {
            var badge = new Border
            {
                Background=Brush.Parse("#403421"), CornerRadius=new(4), Padding=new(7,2),
                Child=new TextBlock { Text="External", Foreground=Brush.Parse("#F2BB69"), FontSize=11 }
            };
            ToolTip.SetTip(badge, $"Separate file · {Path.GetFileName(t.SourcePath)}\nIncluded in the output only when checked and saved.");
            DockPanel.SetDock(badge,Dock.Right);
            description.Children.Add(badge);
        }
        description.Children.Add(label);
        Put(description,2);
        var lang = Text("");
        lang.Foreground = Brush.Parse("#C7CCD2");
        var languageBadge = new Border
        {
            Background = t.TrackType is "audio" or "subtitle" ? Brush.Parse("#303032") : Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left, Padding = new(7,2), CornerRadius = new(5), Child = lang
        };
        Put(languageBadge,3);
        var tags = new StackPanel { Orientation=Orientation.Horizontal, Spacing=5 };
        Put(tags,4);
        void Tag(string name)
        {
            tags.Children.Add(new Border { Background=Brush.Parse("#383838"),CornerRadius=new(4),Padding=new(6,2),
                Child=new TextBlock { Text=name,FontSize=11,Foreground=Brushes.Silver } });
        }
        refresh[t] = () =>
        {
            var title = t.Title?.Trim();
            var stem = Path.GetFileNameWithoutExtension(t.SourcePath);
            if (string.IsNullOrEmpty(title) || title.Equals(stem,StringComparison.OrdinalIgnoreCase) || title.Equals(Path.GetFileName(t.SourcePath),StringComparison.OrdinalIgnoreCase))
                title = (t.TrackType switch { "video"=>"Video", "audio"=>"Audio", "subtitle"=>"Subtitle", _=>"Attachment" }) +
                    " " + (1 + job!.Tracks.TakeWhile(x => x!=t).Count(x=>x.TrackType==t.TrackType));
            label.Text = $"{title}   ·   {Summary(t)}";
            lang.Text = t.TrackType is "audio" or "subtitle" ? TrackLanguage.Find(t.Language).Name : "—";
            tags.Children.Clear();
            if (t.IsDefault) Tag("Default");
            if (t.IsForced) Tag("Forced");
            label.Opacity = lang.Opacity = t.Enabled ? 1 : .45;
        };
        refresh[t]();
        enabled.IsCheckedChanged += (_,_) =>
        {
            t.Enabled = enabled.IsChecked == true;
            Rows.SelectedItem = row;
            refresh[t]();
            UpdateMode();
        };
        if (!t.IsOriginal)
        {
            var remove = new Button { Content="×", FontSize=17, Padding=new(7,0), Background=Brushes.Transparent };
            ToolTip.SetTip(remove,"Remove added track");
            remove.Click += (_,_) =>
            {
                int index = job!.Tracks.IndexOf(t);
                job.Tracks.Remove(t);
                Rows.Items.Remove(row);
                delays.Remove(t);
                refresh.Remove(t);
                Rows.SelectedIndex = Math.Min(index,job.Tracks.Count-1);
                foreach (var update in refresh.Values) update();
                UpdateMode();
            };
            Put(remove,5);
        }
        ToolTip.SetTip(row, Path.GetFileName(t.SourcePath) + " · Stream " + t.Index);
        Rows.Items.Add(row);
    }

    bool issues;
    Func<Window, MuxCoordinator, MuxJob, CancellationToken, Action<double,string>, Task<string>>? replacement;

    static int? Number(string? value) => string.IsNullOrWhiteSpace(value) ? null :
        int.TryParse(value, out int n) && n >= 0 ? n : throw new FormatException("Season and episode must be non-negative integers.");

    async Task PreviewPlan(CancellationToken token)
    {
        foreach (var (track, text) in delays)
        {
            if (!track.Enabled) continue;
            if (!int.TryParse(text, out var ms))
            {
                Pages.SelectedIndex = 0;
                Rows.SelectedIndex = job!.Tracks.IndexOf(track);
                throw new FormatException("Enter a whole number for delay in milliseconds.");
            }
            track.DelayMs = ms;
        }
        var meta = job!.Metadata;
        meta.Title = MovieTitle.Text;
        meta.Show = ShowName.Text;
        meta.SeasonNumber = Number(Season.Text);
        meta.EpisodeNumber = Number(Episode.Text);
        meta.Year = Year.Text;
        meta.Genre = Genre.Text;
        meta.Comment = Comment.Text;
        if (Chapters.Text != chapterText)
        {
            var chapters = new List<MuxChapter>();
            foreach (var line in (Chapters.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split(' ', 2);
                if (parts.Length != 2 || !long.TryParse(parts[0], out long ms) || ms < 0 ||
                    (job.TotalDurationMs > 0 && ms >= job.TotalDurationMs) || (chapters.Count > 0 && chapters[^1].StartMs >= ms))
                    throw new FormatException("Use ascending chapter starts within the video, followed by a space and title.");
                chapters.Add(new(chapters.Count.ToString(), parts[1], ms, null));
            }
            job.Chapters = chapters.ToArray();
            chapterText = Chapters.Text ?? "";
        }
        var ext = Format.SelectedIndex switch
        {
            1 => "mkv", 2 => "mp4", _ => Path.GetExtension(job.PrimaryInput).TrimStart('.').ToLowerInvariant()
        };
        var stem = Path.Combine(Path.GetDirectoryName(job.PrimaryInput)!, Path.GetFileNameWithoutExtension(job.PrimaryInput) + ".edited");
        job.OutputPath = stem + "." + ext;
        for (int i = 2; Path.Exists(job.OutputPath); i++) job.OutputPath = $"{stem}-{i}.{ext}";
        var plan = await mux.Plan(job, token);
        Report.Text = plan.Summary + "\n\nFFmpeg preview\n" + plan.DisplayCommand;
        issues = plan.HasBlockingErrors || plan.Issues.Any(i => !i.Severity.Equals("info", StringComparison.OrdinalIgnoreCase));
        ReplaceButton.IsVisible = Replace.IsChecked == true;
        SaveCopy.IsVisible = !ReplaceButton.IsVisible;
        ReplaceButton.IsEnabled = SaveCopy.IsEnabled = !plan.HasBlockingErrors;
        Edit.IsVisible = false;
        Review.IsVisible = true;
        work.Update(plan.HasBlockingErrors ? "Resolve conflicts or choose MKV." : "");
    }

    internal void EnableReplacement(Func<Window, MuxCoordinator, MuxJob, CancellationToken, Action<double, string>, Task<string>> replace)
    {
        replacement = replace;
        Replace.IsEnabled = true;
        ReplaceButton.Click += async (_, _) => await work.Run("Review replacement…", ReplaceFile);
    }

    async Task ReplaceFile(CancellationToken token)
    {
        if (replacement == null) return;
        var target = Path.ChangeExtension(job!.PrimaryInput, job.OutputContainer);
        var prompt = new Window
        {
            Title = "Replace original",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark
        };
        var yes = new Button { Content = "Replace original" };
        var no = new Button { Content = "Cancel" };
        yes.Click += (_, _) => prompt.Close(true);
        no.Click += (_, _) => prompt.Close(false);
        prompt.Content = new StackPanel
        {
            Margin = new(20),
            Spacing = 14,
            Children ={
            new TextBlock{Text=$"Replace {job.PrimaryInput} with the verified output at {target}? The backup is removed after success. Transfer preferences apply to newly embedded subtitles.",TextWrapping=TextWrapping.Wrap},
            new StackPanel{Orientation=Avalonia.Layout.Orientation.Horizontal,Spacing=10,Children={no,yes}}}
        };
        if (!await prompt.ShowDialog<bool>(this)) { work.Update("Replacement cancelled."); return; }
        work.StartMux();
        var path = await replacement(this, mux, job, token, (p, s) => work.Update($"Merging   ·   {p:F1}%   {s}", p));
        ReplaceButton.IsEnabled = SaveCopy.IsEnabled = false;
        Edit.IsVisible = false;
        Review.IsVisible = true;
        Back.IsEnabled = false;
        work.Update("Saved " + path, 100);
    }

    async Task Save(CancellationToken token)
    {
        var ext = job!.OutputContainer;
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Save a new copy",
            SuggestedFileName = Path.GetFileName(job.OutputPath),
            DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(ext.ToUpperInvariant()) { Patterns = ["*." + ext] }]
        });
        if (file?.TryGetLocalPath() is not { } path) { work.Update("Save As cancelled."); return; }
        if (!Path.GetExtension(path).Equals("." + ext, StringComparison.OrdinalIgnoreCase)) throw new IOException("Use the reviewed ." + ext + " extension.");
        job.OutputPath = path;
        work.StartMux();
        await mux.SaveAs(job, token, (p, s) => work.Update($"Saving   ·   {p:F1}%   {s}", p));
        work.Update("Saved " + path, 100);
    }
}
