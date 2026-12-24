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
            async Task Wait(Func<bool> ok, string step, int ms = 10000)
            {
                var t = Stopwatch.StartNew();
                while (!ok())
                {
                    if (t.ElapsedMilliseconds > ms) throw new Exception(step);
                    await Task.Delay(40);
                }
                Log(step);
            }
            async Task<IStorageItem> Fixture(string extension)
            {
                var path = Path.GetFullPath("tests/fixtures/sample." + extension);
                return await StorageProvider.TryGetFileFromPathAsync(path)
                    ?? throw new FileNotFoundException("Missing smoke fixture", path);
            }
            async Task Open(string ext)
            {
                var files = new List<IStorageItem> { await Fixture(ext) };
                if (owner) files.Add(await Fixture("srt"));
                OpenFiles(files);
                await Wait(()=>player.IsSeekable &&
                    player.State == VLCState.Paused,"loaded paused");
            }
            try
            {
                Volume.Value = 0;
                var testClock = new TimelineSync();
                testClock.Observe(1000, 6050, 6055, 1105);
                if (testClock.Offset != 5000 || testClock.Ping != 100 ||
                    TimelineSync.Project(new Frame("beat", Position:1000, Playing:true, Rate:1.25, At:5000), 5200) != 1250 ||
                    TimelineSync.Correction(199,false) != 1 || TimelineSync.Correction(300,false) != 1.03 ||
                    TimelineSync.Correction(-300,false) != .97 || TimelineSync.Correction(70,true) != 1)
                    throw new Exception("clock or drift policy");
                await Open(owner ? "mkv" : "mp4");
                if(!owner)
                {
                    var different=Path.GetFullPath("tests/fixtures/early.mp4");
                    LoadVideo(different,[]);
                    await Wait(()=>Duration>20000,"alternate duration");
                }
                if (owner)
                {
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
                    InviteBox.Text = File.ReadAllText(FileName("invite"));
                    File.Delete(FileName("invite"));
                    StartRoom(false,true);
                }
                await Wait(()=>remoteHash.Length == 64 && identity.Length == 64 && identity != remoteHash,"mismatch");
                await Wait(()=>MatchKind=="Mismatch" && remoteDuration>0 && fps>0 && remoteFps>0,"duration mismatch blocked");
                if(ready) throw new Exception("mismatch synced");
                OverrideMatch.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                await Wait(()=>ready && localOverride && remoteOverride,"mutual override");
                File.WriteAllText(FileName((owner?"host":"guest")+"override"),"");
                await Wait(()=>File.Exists(FileName((owner?"guest":"host")+"override")),"both confirmed");
                if(!owner) {await Task.Delay(150); await Open("mp4");}
                await Wait(()=>ready && MatchKind=="Compatible" && !localOverride,"compatible copies");
                if(!owner) SetOffset(700);
                await Wait(()=>offsetMs==700 && (owner || player.Time>=520),"offset applied");
                File.WriteAllText(FileName((owner?"host":"guest")+"offset"),"");
                await Wait(()=>File.Exists(FileName((owner?"guest":"host")+"offset")),"offset confirmed");
                if(owner) SetOffset(0);
                await Wait(()=>offsetMs==0 && player.Time<140,"reset offset");
                // A paused decoder at zero may have no frame. Start both viewers via
                // the shared timeline and keep playing until each sees both JPEGs.
                if (!owner) File.WriteAllText(FileName("guest-ready-for-frame"), "");
                else
                {
                    await Wait(()=>File.Exists(FileName("guest-ready-for-frame")),"both ready for snapshot");
                    Toggle();
                }
                await Wait(()=>running && player.IsPlaying && player.Time>150 && player.VoutCount>0,"snapshot playback");
                await ShareFrame();
                await Wait(()=>LocalStill.Source!=null && RemoteStill.Source!=null,"JPEG frame exchange");
                if (!owner) File.WriteAllText(FileName("guest-got-frame"), "");
                else
                {
                    await Wait(()=>File.Exists(FileName("guest-got-frame")),"both frames confirmed");
                    Toggle();
                }
                await Wait(()=>!running && player.State==VLCState.Paused,"pause after snapshot");
                if (owner) Seek(0);
                await Wait(()=>player.Time<100,"reset snapshot position");
                if(!owner)
                {
                    var match=Path.GetFullPath("tests/fixtures/sample.mkv");
                    IndexLibrary([match]);
                    await Wait(()=>matchingFile==match,"locate exact file");
                }
                else await Task.Delay(300);
                if(running || player.IsPlaying) throw new Exception("compatible copies must load paused");
                TransferPanel.IsVisible = true;
                if (owner)
                {
                    IncludeSubs.IsChecked = true;
                    OfferMovie();
                    await Wait(()=>transfer.State=="sent","partner verified");
                }
                else
                {
                    await Wait(()=>transfer.State=="incoming","movie offered");
                    IncludeSubs.IsChecked=false;
                    if (transfer.Subs!=2 || IncludeSubs.IsChecked==true) throw new Exception("subtitle defaults");
                    SaveMovie(directory);
                    await Wait(()=>transfer.State=="received","verified download");
                    if (transfer.Files?.Length!=1) throw new Exception("unexpected subtitle");
                    await OpenDownload();
                    await Wait(()=>player.State==VLCState.Paused && player.IsSeekable,"download opened");
                }
                await Wait(()=>ready && revision > 0 && MatchKind=="Exact Match","matched");
                await Wait(()=>TransferPanel.IsVisible && OfferButton.IsVisible && !CompareButton.IsVisible,"matched movie transfer controls");
                var initialTime = player.Time;
                await Task.Delay(450);
                if (running || player.IsPlaying || player.Time != initialTime || initialTime > 100)
                    throw new Exception("matched movie advanced before play");
                if (owner) File.WriteAllText(FileName("host-paused"), "");
                else
                {
                    await Wait(() => File.Exists(FileName("host-paused")), "host confirmed paused");
                    Toggle();
                }
                await Wait(()=>player.IsPlaying && running && player.Time>600,"guest play");
                if (!owner) File.WriteAllText(FileName("playing"),"");
                if (owner)
                {
                    await Wait(()=>File.Exists(FileName("playing")),"both playing");
                    Toggle();
                }
                await Wait(()=>!running && !player.IsPlaying,"host pause");
                if (ActionText.Text!=(owner?"You paused":members.Single(m=>m.PeerId!=selfId).Name+" paused") || !Feedback.IsVisible)
                    throw new Exception("host pause feedback");
                // The guest seek replaces the pause notification on both screens.
                // Wait until the host has checked it before issuing that command.
                if (owner) File.WriteAllText(FileName("host-checked-pause"), "");
                else
                {
                    await Wait(()=>File.Exists(FileName("host-checked-pause")), "host checked pause feedback");
                    Seek(3000);
                }
                await Wait(()=>Math.Abs(player.Time-3000)<150,"guest seek");
                // Both native players must have observed the paused seek before
                // changing rate. Otherwise the faster host may resume past the test window.
                if (!owner) File.WriteAllText(FileName("guest-seek"),"");
                else
                {
                    await Wait(()=>File.Exists(FileName("guest-seek")),"guest confirmed seek");
                    SelectRate(1.25f);
                }
                await Wait(()=>baseRate==1.25 && Math.Abs(player.Rate-1.25)<.01,"speed");
                if (owner) { await Task.Delay(300); Toggle(); }
                await Wait(()=>player.IsPlaying && running && player.Time > 3100,"host play");
                var rev = revision;
                var movieIdentity = identity;
                if (!owner)
                {
                    if (sidecars.Count != 0) throw new Exception("unexpected guest subtitles");
                    OpenFiles([await Fixture("ass")]);
                    if (sidecars.Count != 1 || !ready || !running || !player.IsPlaying ||
                        identity != movieIdentity || revision != rev)
                        throw new Exception("adding a guest subtitle disturbed room playback");
                }
                for (int i=0;i<24;i++)
                {
                    Log($"sample {mediaPosition} {revision}");
                    await Task.Delay(100);
                }
                if (revision!=rev) throw new Exception("echo");
                if (!owner && (!ready || !running || !player.IsPlaying || identity != movieIdentity))
                    throw new Exception("room playback changed after adding a guest subtitle");
                // Do not let the guest's deliberate pause land inside the host's
                // no-echo sample window when one dispatcher is running slower.
                if (owner) File.WriteAllText(FileName("host-sampled"), "");
                else
                {
                    await Wait(()=>File.Exists(FileName("host-sampled")), "host finished sampling");
                    if (revision!=rev) throw new Exception("echo before guest pause");
                    Toggle();
                }
                await Wait(()=>!running && !player.IsPlaying,"guest pause");
                if (ActionText.Text!=(owner?members.Single(m=>m.PeerId!=selfId).Name+" paused":"You paused") || !Feedback.IsVisible)
                    throw new Exception("guest pause feedback");
                if (owner)
                {
                    await Task.Delay(350);
                    File.WriteAllText(FileName("paused.tmp"),player.Time.ToString());
                    File.Move(FileName("paused.tmp"),FileName("paused"));
                }
                else
                {
                    await Wait(()=>File.Exists(FileName("paused")),"host paused position");
                    var target = long.Parse(File.ReadAllText(FileName("paused")));
                    Log($"host {target}, guest {player.Time}");
                    SeekLocal(target - 2500);
                    await Wait(()=>player.Time < target - 1800,"forced drift");
                    // Correct() seeks a paused player only when the error exceeds 100 ms.
                    await Wait(()=>Math.Abs(player.Time-target)<=100,"direct correction");
                    File.WriteAllText(FileName("corrected"),"");
                }
                if(owner) await Wait(()=>File.Exists(FileName("corrected")),"correction done");
                var before = epoch;
                if (owner) { await Task.Delay(250); peer!.Send(new {op="drop"}); }
                await Wait(()=>epoch!="" && epoch!=before && ready && revision>0,"reconnected");
                if (running || player.IsPlaying) throw new Exception("unexpected resume");
                await Task.Delay(500);
                var previousRevision = revision;
                if (!owner) { await Task.Delay(300); Intent("sync"); }
                await Wait(()=>revision>previousRevision,"sync now");
                if (!owner)
                {
                    var seen = inSeq;
                    Handle(new Frame("state",epoch,seen,revision+1,"host",identity,Position:9000));
                    if (revision!=previousRevision+1) throw new Exception("duplicate replay");
                    Seek(250);
                }
                await Wait(()=>player.Time<500,"return to start");
                if (owner) { await Task.Delay(350); Toggle(); }
                await Wait(()=>running && player.IsPlaying && player.Time>1600,"second play");
                if (!owner)
                {
                    // A backward seek from VLC's coarse Time sample can overshoot
                    // into hard-seek territory. Hold just the guest decoder for
                    // 560 ms at 1.25x to introduce ~700 ms of real playback lag.
                    var connectedEpoch = epoch;
                    player.SetPause(true);
                    await Wait(()=>player.State==VLCState.Paused,"guest decoder held",1000);
                    await Task.Delay(560);
                    player.SetPause(false);
                    await Wait(()=>player.IsPlaying,"guest decoder resumed",1000);
                    long? previousDrift = null;
                    await Wait(()=>{
                        if (epoch != connectedEpoch || !running) throw new Exception("room interrupted during drift test");
                        if (driftMs != previousDrift)
                        {
                            Log($"drift {driftMs} ms, rate {player.Rate}, adjusting {correction}");
                            previousDrift = driftMs;
                        }
                        return correction && player.Rate>1.26;
                    },"gentle correction",4500);
                    File.WriteAllText(FileName("nudged"),"");
                }
                else await Wait(()=>File.Exists(FileName("nudged")),"speed correction done");
                if (owner) Toggle();
                await Wait(()=>!running && !correction && Math.Abs(player.Rate-1.25)<.01,"base speed restored");
                var beforeStep=revision;
                if(!owner) {await Task.Delay(350); Step();}
                await Wait(()=>revision>beforeStep && !running && !player.IsPlaying,"shared frame step");
                await Task.Delay(300);
                var stepRevision=revision;
                if(owner)
                {
                    var generation=operations.BeginReload();
                    File.WriteAllText(FileName("reload"),"");
                    await Wait(()=>operations.PendingCount>0 && File.Exists(FileName("seek-sent")),"queued during decoder reload");
                    await Task.Delay(200);
                    if(revision!=stepRevision) throw new Exception("command applied during decoder reload");
                    FinishReload(generation);
                }
                else
                {
                    await Wait(()=>File.Exists(FileName("reload")),"host decoder busy");
                    Seek(4000);
                    File.WriteAllText(FileName("seek-sent"),"");
                }
                await Wait(()=>revision==stepRevision+1 && Math.Abs(player.Time-4000)<180,"deferred seek applied once");
                AdjustScale(-5);
                await ReloadStyle();
                await Wait(()=>ready && !running && Math.Abs(player.Time-4000)<180 && Math.Abs(player.Rate-1.25)<.01,"subtitle reload retained room position and rate");
                await Task.Delay(600);
                if(revision!=stepRevision+1) throw new Exception("reload caused command echo");
                LeaveRoom("Done");
                if (peer != null || !Bar.PlayButton.IsEnabled) throw new Exception("solo transport disabled");
                Log("PASS");
                await Task.Delay(500);
            }
            catch(Exception e)
            {
                Log($"FAIL {e} connected={epoch!=""} statusVisible={RoomStatus.IsVisible} {RoomStatus.Text} {RoomHelp.Text} {StatusText.Text} {player.State} {player.Time} rev {revision}");
            }
            finally { Close(); }
        };
    }
}
