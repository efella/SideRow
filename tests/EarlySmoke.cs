using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using System.Diagnostics;

namespace SideRow.Desktop;

public partial class MainWindow
{
    partial void ConfigureSmoke()
    {
        useHistory=false;
        Opened += async (_,_) =>
        {
            var owner = Environment.GetCommandLineArgs().Contains("--owner");
            var directory = Environment.GetEnvironmentVariable("WT_TEST_DIR")!;
            string FileName(string name) => Path.Combine(directory,name);
            var log = FileName(owner ? "host.log" : "guest.log");
            void Log(string text) => File.AppendAllText(log,$"{TimelineSync.Now} {text}\n");
            async Task Wait(Func<bool> ok, string step, int ms = 13000)
            {
                var t = Stopwatch.StartNew();
                while (!ok())
                {
                    if (t.ElapsedMilliseconds > ms) throw new Exception(step);
                    await Task.Delay(40);
                }
                Log($"{step} {transfer.State} {transfer.Done} {player.Time}ms rev {revision}");
            }
            try
            {
                Volume.Value=0;
                bool season=Environment.GetEnvironmentVariable("WT_EARLY_SEASON")=="yes";
                if(owner)
                {
                    var fixture=Environment.GetEnvironmentVariable("WT_EARLY_FIXTURE");
                    var path=Path.GetFullPath((fixture=="early.mov"?"artifacts/":"tests/fixtures/")+fixture);
                    var video=await StorageProvider.TryGetFileFromPathAsync(path);
                    var sub=await StorageProvider.TryGetFileFromPathAsync(Path.GetFullPath("tests/fixtures/sample.srt"));
                    OpenFiles([video!,sub!]);
                    await Wait(()=>player.IsSeekable && player.State==VLCState.Paused,"open paused");
                    prefs = prefs with { DefaultKnockToJoin = true };
                    StartRoom(true,true);
                    await Wait(()=>CopyInviteButton.IsVisible,"created");
                    File.WriteAllText(FileName("invite.tmp"),InviteBox.Text);
                    File.Move(FileName("invite.tmp"),FileName("invite"));
                    await Wait(()=>AcceptButton.IsVisible,"request");
                    peer!.Send(new {op="accept"});
                }
                else
                {
                    await Wait(()=>File.Exists(FileName("invite")),"invite");
                    InviteBox.Text=File.ReadAllText(FileName("invite"));
                    File.Delete(FileName("invite"));
                    StartRoom(false,true);
                }
                await Wait(()=>epoch!="","connected");
                if(owner)
                {
                    UploadLimit.Value=3;
                    IncludeSubs.IsChecked=true;
                    if(season)
                    {
                        var first=Path.Combine(Directory.CreateDirectory(FileName("source")).FullName,"Show.S01E01.mp4");
                        var second=Path.Combine(Path.GetDirectoryName(first)!,"Show.S01E02.mkv");
                        File.Copy(movie,first);
                        File.Copy("tests/fixtures/sample.srt",Path.ChangeExtension(first,"tr.srt"));
                        File.Copy("tests/fixtures/sample.mkv",second);
                        pendingSeason=new([first,second],0,false);
                        await OfferSeason();
                    }
                    else OfferMovie();
                }
                else
                {
                    await Wait(()=>transfer.State=="incoming","offer");
                    bool late = Environment.GetEnvironmentVariable("WT_EARLY_FIXTURE")=="early.mkv";
                    EarlyStart.IsChecked=!late;
                    IncludeSubs.IsChecked=true;
                    SaveMovie(season?Directory.CreateDirectory(FileName("destination")).FullName:directory);
                    if(late)
                    {
                        await Wait(()=>transfer.Done>0 && EnableEarlyButton.IsVisible && EnableEarlyButton.IsEnabled,"late opt-in");
                        EnableEarlyButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    }
                    await Wait(()=>preview!=null,"preview");
                    if(preview!.Prefix*4<preview.Size || preview.Prefix>=preview.Size || sidecars.Count!=1)
                        throw new Exception("threshold or subtitles");
                    Log($"contiguous {preview.Prefix}/{preview.Size}");
                    peer!.Send(new {op="transfer",action="pause",paused=true});
                }
                await Wait(()=>transfer.State=="paused" && ready && revision>0,"early ready");
                if(MatchKind!="Exact Match") throw new Exception("early manifest identity");
                var initialTime = player.Time;
                await Task.Delay(400);
                if (running || player.IsPlaying || player.Time != initialTime || initialTime > 100)
                    throw new Exception("partial movie advanced before start");
                var playRev = revision;
                if (owner)
                {
                    await Wait(() => File.Exists(FileName("guest-paused")) &&
                        StartMovieButton.IsVisible && StartMovieButton.IsEnabled, "start available");
                    StartMovieButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(
                        Avalonia.Controls.Button.ClickEvent));
                }
                else File.WriteAllText(FileName("guest-paused"), "");
                await Wait(()=>player.IsPlaying && player.Time>2200 && player.VoutCount>0,"playing partial");
                if (revision > playRev + 1) throw new Exception("unexpected hold during partial start");
                bool lowBuffer=Environment.GetEnvironmentVariable("WT_EARLY_FIXTURE") is "early.mp4" or "early.mov";
                long target=lowBuffer?35000:73000;
                if(owner) {await Task.Delay(400);Seek(target);}
                await Wait(()=>holding && running && !player.IsPlaying,"buffer hold");
                bool manual=Environment.GetEnvironmentVariable("WT_EARLY_FIXTURE")=="early.mkv";
                if(manual)
                {
                    if(owner) {await Task.Delay(300); Toggle();}
                    await Wait(()=>holding && !running,"cancel auto-resume");
                }
                if(!owner)
                {
                    await Task.Delay(600);
                    peer!.Send(new {op="transfer",action="pause",paused=false});
                }
                if(manual)
                {
                    await Wait(()=>!holding && !running && !player.IsPlaying,"still paused after refill",25000);
                    if(!owner) {await Task.Delay(400); Toggle();}
                }
                await Wait(()=>!holding && player.IsPlaying && player.Time>target-500,"resumed together",25000);
                if(lowBuffer)
                {
                    var resumeRev=revision;
                    await Wait(()=>player.Time>target+500,"playing while downloading");
                    if(transfer.Done>=transfer.Total) throw new Exception("resumed too late");
                    await Wait(()=>transfer.State is "received" or "sent","download finished",45000);
                    if(revision!=resumeRev) throw new Exception("repeat hold despite refill");
                }
                await Wait(()=>transfer.State is "received" or "sent","complete",45000);
                await Wait(()=>player.IsPlaying && player.Time>target+1500 && ready,"uninterrupted after verification");
                if(!owner && !previewComplete) throw new Exception("not finalized");
                if(season) await Wait(()=>currentIndex==0 && CanAdvance && player.IsPlaying,"queued next during playback");
                Log("PASS");
                await Task.Delay(800);
            }
            catch(Exception e)
            {
                Log($"FAIL {e} {RoomStatus.Text} {StatusText.Text} {TransferInfo.Text} {player.State} {player.Time} duration {Duration} {preview?.Prefix} block {preview?.Blocked} hold {holding} run {running} rev {revision}");
            }
            finally { Close(); }
        };
    }
}
