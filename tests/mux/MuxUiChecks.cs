using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace SideRow.Desktop;

internal static class MuxUiChecks
{
    [STAThread]
    public static void Main(string[] args)
    {
        var tools=DependencyManager.Discover(null).GetAwaiter().GetResult() ?? throw new Exception("FFmpeg required");
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        var prefs=new PlayerPreferences();
        prefs.ConfigureTools(Task.FromResult<ToolPair?>(tools),true);
        if(prefs.FindControl<TabControl>("Sections")!.SelectedItem!=prefs.FindControl<TabItem>("ToolsTab"))
            throw new Exception("Tools tab not selected");
        var mux=new MuxCoordinator(tools);
        var batch=new BatchEmbed(mux);
        var editor=new TrackEditor(mux,null);
        editor.EnableReplacement((_,_,_,_,_)=>throw new Exception("Test must not replace files"));
        editor.ShowActivated=false;
        editor.Show();
        var check=editor.CheckPreview(Path.GetFullPath(args[0]));
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while(!check.IsCompleted)
        {
            limit.Token.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        check.GetAwaiter().GetResult();
        if(OperatingSystem.IsWindows()) WindowsIconCheck.Shell(args.Length>1 ? args[1] : Environment.ProcessPath!);
        if(OperatingSystem.IsMacOS() && args.Length>1) MacIconCheck.Bundle(args[1]);
        foreach(var window in new Window[]{editor,batch,prefs,new CommandPalette(),new Window()})
        {
            if(!window.IsVisible) {window.ShowActivated=false; window.Show();}
            if(OperatingSystem.IsWindows()) WindowsIconCheck.Check(window);
            if(OperatingSystem.IsMacOS() && (window.SystemDecorations!=SystemDecorations.Full ||
                window.TryGetPlatformHandle()?.Handle is null or 0))
                throw new Exception($"Missing native window chrome on {window.GetType().Name}");
            if(window.Icon==null) throw new Exception("Missing window icon");
            window.Measure(new Size(960,680));
            window.Arrange(new Rect(0,0,960,680));
            window.Close();
        }
        Console.WriteLine("Tools tab, editor probe/preview and batch layout passed");
    }
}

public partial class TrackEditor
{
    internal async Task CheckPreview(string path)
    {
        var dir=Directory.CreateDirectory(Path.GetFullPath("artifacts/track-"+Guid.NewGuid().ToString("N"))).FullName;
        var movie=Path.Combine(dir,"Sweet.Tooth.S01E01"+Path.GetExtension(path));
        File.Copy(path,movie);
        var sub=Path.Combine(dir,"Sweet.Tooth.S01E01.tr.forced.srt");
        File.WriteAllText(sub,"1\n00:00:00,100 --> 00:00:01,000\nMerhaba dünya\n\n");
        File.Copy(sub,Path.Combine(dir,"Sweet.Tooth.S01E02.tr.srt"));
        var audioDir=Directory.CreateDirectory(Path.Combine(dir,"Audio")).FullName;
        var dub=Path.Combine(audioDir,"Sweet.Tooth.S01E01.en.m4a");
        var info=ToolPlatform.Start(mux.Tools.Ffmpeg);
        foreach(var arg in new[]{"-v","error","-nostdin","-i",movie,"-map","0:a:0","-c:a","aac",dub})
            info.ArgumentList.Add(arg);
        using(var proc=System.Diagnostics.Process.Start(info)!)
        {
            await proc.WaitForExitAsync();
            if(proc.ExitCode!=0) throw new Exception(await proc.StandardError.ReadToEndAsync());
        }
        await Open(movie,[sub]);
        if(job==null || Rows.Items.Count==0) throw new Exception(Status.Text);
        var external=job.Tracks.Where(t=>!t.IsOriginal).ToArray();
        if(external.Length!=2 || !external.Any(t=>t.SourcePath==dub && t.TrackType=="audio" && t.Language=="eng") ||
            !external.Any(t=>t.SourcePath==sub && t.TrackType=="subtitle") || !external.All(t=>t.Enabled && !t.IsDefault))
            throw new Exception("External matching failed. "+Status.Text);
        if(Activity.IsVisible || LanguageField.IsVisible || Flags.IsVisible || !CopyMode.IsVisible)
            throw new Exception("Unexpected video controls");
        int audio=job.Tracks.FindIndex(t=>t.TrackType=="audio");
        if(audio>=0)
        {
            Rows.SelectedIndex=audio;
            if(Forced.IsVisible || !LanguageField.IsVisible || !Mode.IsVisible) throw new Exception("Audio inspector");
            Mode.SelectedIndex=1;
            if(ModeHint.Text!=T("tools.reencodingAudio")) throw new Exception("Audio mode");
            Mode.SelectedIndex=0;
        }
        await AddFiles([sub,dub],default);
        if(job.Tracks.Count(t=>!t.IsOriginal)!=2) throw new Exception("Duplicate external tracks");
        int subtitle=job.Tracks.FindIndex(t=>t.SourcePath==sub);
        Rows.SelectedIndex=subtitle;
        if(!Forced.IsVisible || !Hearing.IsVisible || LanguagePicker.SelectedItem is not TrackLanguage { Code:"tur" } || Forced.IsChecked!=true)
            throw new Exception("Subtitle inspector");
        TrackTitle.Text="Turkish dialogue";
        Delay.Text="125";
        Rows.SelectedIndex=0;
        Rows.SelectedIndex=subtitle;
        if(TrackTitle.Text!="Turkish dialogue" || Delay.Text!="125") throw new Exception("Selection lost edits");
        await Task.Delay(250);
        var view=(Control)Content!;
        view.UpdateLayout();
        if(Rows.GetVisualDescendants().OfType<TextBlock>().Count(t=>t.Text==T("tools.external"))!=2)
            throw new Exception("External badges missing");
        using var bitmap=new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)view.Bounds.Width,(int)view.Bounds.Height));
        bitmap.Render(view);
        bitmap.Save("artifacts/editor-external.png");
        await PreviewPlan(default);
        if(!Review.IsVisible || !SaveCopy.IsEnabled) throw new Exception(Report.Text);
    }
}
