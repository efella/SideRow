using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace SideRow.Desktop;

public partial class BatchEmbed : Window
{
    readonly MuxCoordinator mux = null!;
    readonly ToolWork work;
    readonly List<(string Source, Companion Sub, CheckBox Choice)> choices = [];

    public BatchEmbed()
    {
        InitializeComponent();
        FlowDirection = Localization.Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);
        work = new(this, Workspace, StopJob, Bar, Status, Activity, Actions);
        Workspace.IsEnabled = false;
    }

    internal BatchEmbed(MuxCoordinator mux) : this()
    {
        this.mux = mux;
        Workspace.IsEnabled = true;
        Browse.Click += async (_, _) => await work.Run(T("tools.scanningSeason"), Scan);
        SaveCopies.Click += async (_, _) => await work.Run(T("tools.saveCopies"), Save);
    }

    async Task<string?> Pick(string title) => (await StorageProvider.OpenFolderPickerAsync(new() { Title = title })).FirstOrDefault()?.TryGetLocalPath();

    async Task Scan(CancellationToken token)
    {
        var folder = await Pick(T("tools.openSeasonFolder"));
        if (folder == null) { work.Update(""); return; }
        var rows = await mux.Scan(folder, token);
        FolderName.Text = new DirectoryInfo(folder).Name;
        ToolTip.SetTip(FolderName, folder);
        choices.Clear();
        Matches.Children.Clear();
        Skipped.Children.Clear();
        Tabs.SelectedIndex = 0;
        foreach (var row in rows)
        {
            var title = new TextBlock { Text=TrackLanguage.Title(row.VideoPath), FontWeight=FontWeight.SemiBold,
                TextTrimming=TextTrimming.CharacterEllipsis, Margin=new(14,10) };
            ToolTip.SetTip(title, Path.GetFileName(row.VideoPath));
            if (row.Subtitles.Length == 0) { Skipped.Children.Add(title); continue; }
            Matches.Children.Add(new Border { Background=Brush.Parse("#2D2D2D"), Child=title });
            foreach (var sub in row.Subtitles)
            {
                var choice = new CheckBox { Content=TrackLanguage.Find(sub.Language).Name, IsChecked=true };
                choices.Add((row.VideoPath, sub, choice));
                choice.IsCheckedChanged += (_,_) => UpdateCount();
                var line = new Grid { ColumnDefinitions=new("190,*"), Height=39, Margin=new(14,0) };
                var file = new TextBlock { Text=Path.GetRelativePath(folder, sub.Path), Foreground=Brushes.Silver,
                    TextTrimming=TextTrimming.CharacterEllipsis, VerticalAlignment=Avalonia.Layout.VerticalAlignment.Center };
                ToolTip.SetTip(file, file.Text);
                Grid.SetColumn(file,1);
                line.Children.Add(choice);
                line.Children.Add(file);
                Matches.Children.Add(line);
            }
        }
        Matched.Header = $"{T("tools.tabMatched")} · {rows.Length - Skipped.Children.Count}";
        Missing.Header = $"{T("tools.tabUnmatched")} · {Skipped.Children.Count}";
        NoMissing.IsVisible = Skipped.Children.Count == 0;
        Empty.IsVisible = choices.Count == 0;
        Empty.Text = T("tools.noneMatched");
        UpdateCount();
        work.Update("");
    }

    void UpdateCount()
    {
        int n = choices.Count(c => c.Choice.IsChecked == true);
        Count.Text = $"{n} selected";
        SaveCopies.IsEnabled = n > 0;
    }

    async Task Save(CancellationToken token)
    {
        var groups = choices.Where(c => c.Choice.IsChecked == true).GroupBy(c => c.Source).ToArray();
        if (groups.Length == 0) { work.Update(T("tools.selectSubtitle")); return; }
        var folder = await Pick(T("tools.saveCopies"));
        if (folder == null) { work.Update(T("tools.cancelled")); return; }
        var outputs = groups.Select(g => Path.Combine(folder, Path.GetFileName(g.Key) + ".embedded.mkv")).ToArray();
        if (outputs.FirstOrDefault(Path.Exists) is { } conflict) throw new IOException(T("tools.errorExists", ("path", conflict)));
        work.StartMux();
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            var label = $"{i + 1} / {groups.Length}   ·   {Path.GetFileName(group.Key)}";
            work.Update(label, 100d * i / groups.Length);
            var job = await mux.Open(group.Key, token);
            job.OutputPath = outputs[i];
            foreach (var entry in group) await mux.Add(job, entry.Sub, token);
            await mux.SaveAs(job, token, (p, s) => work.Update($"{label}   ·   {p:F1}%   {s}", (100 * i + p) / groups.Length));
            foreach (var entry in group) entry.Choice.IsChecked = false;
        }
        work.Update(T("tools.savedCopies", ("count", groups.Length), ("path", folder)), 100);
    }
}
