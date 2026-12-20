using LibVLCSharp.Shared;
using System.Diagnostics;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    partial void ConfigureSmoke()
    {
        useHistory = false;
        Opened += async (_, _) =>
        {
            var owner = Environment.GetCommandLineArgs().Contains("--owner");
            var role = owner ? "host" : "guest";
            var other = owner ? "guest" : "host";
            var root = Environment.GetEnvironmentVariable("WT_TEST_DIR")!;
            string FileName(string name) => Path.Combine(root, name);
            void Log(string text) => File.AppendAllText(FileName(role + ".log"), $"{TimelineSync.Now} {text}\n");
            async Task Wait(Func<bool> ok, string step)
            {
                var timer = Stopwatch.StartNew();
                while (!ok())
                {
                    if (timer.ElapsedMilliseconds > 20000) throw new TimeoutException(step);
                    await Task.Delay(40);
                }
                Log(step);
            }
            async Task Barrier(string step)
            {
                File.WriteAllText(FileName(role + step), "");
                await Wait(() => File.Exists(FileName(other + step)), "both " + step);
            }
            try
            {
                Volume.Value = 0;
                languages = new([], ["tr", "off"], 0);
                var dir = Directory.CreateDirectory(FileName(role)).FullName;
                string Copy(string stem, string extension)
                {
                    var target = Path.Combine(dir, stem + extension);
                    File.Copy("tests/fixtures/sample" + Path.GetExtension(extension), target);
                    return target;
                }
                if (owner)
                {
                    var first = Copy("Show.S01E01", ".mkv");
                    var sub = Copy("Show.S01E01", ".tur.srt");
                    var second = Copy("Show.S01E02", ".mp4");
                    Copy("Show.S01E02", ".tur.srt");
                    var third=Copy("Show.S01E03", ".mkv");
                    Copy("Show.S01E03", ".tur.srt");
                    LoadVideo(first, [sub]);
                    await Wait(() => player.IsSeekable && player.State == VLCState.Paused, "loaded");
                    StartRoom(true, true);
                    await Wait(() => CopyInviteButton.IsVisible, "created");
                    File.WriteAllText(FileName("invite.tmp"), InviteBox.Text);
                    File.Move(FileName("invite.tmp"), FileName("invite"));
                    await Wait(() => AcceptButton.IsVisible, "request");
                    peer!.Send(new { op = "accept" });
                    await Wait(() => epoch != "", "connected");
                    SetLocalQueue([first,second,third],first);
                    ShowInspector(0);
                    await Wait(()=>ScopePanel.IsVisible && Scope.ItemCount==2,"series inspector");
                    Scope.SelectedIndex=1;
                    await Task.Delay(300);
                    void Capture(string name,Avalonia.Controls.Control view)
                    {
                        using var bitmap=new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)view.Bounds.Width,(int)view.Bounds.Height));
                        bitmap.Render(view);
                        bitmap.Save("artifacts/"+name+".png");
                    }
                    Capture("series-inspector",Inspector);
                    ToggleInspector();
                    ToggleDrawer();
                    await Task.Delay(400);
                    if(!drawerOpen || DrawerPanel.Bounds.Bottom>Overlay.Bounds.Height || Math.Abs(Overlay.Bounds.Height-DrawerPanel.Bounds.Bottom-DrawerPanel.Margin.Bottom)>2 || DrawerPanel.Opacity<.99)
                        throw new Exception("Bottom drawer alignment");
                    Capture("drawer",EpisodeDrawer);
                    Fullscreen();
                    await Task.Delay(500);
                    if(!drawerOpen || DrawerPanel.Bounds.Bottom>FloatingBar.Bounds.Top || DrawerPanel.Opacity<.99)
                        throw new Exception("Fullscreen drawer overlaps playback controls");
                    Overlay.RaiseEvent(new Avalonia.Input.KeyEventArgs{RoutedEvent=KeyDownEvent,Key=Avalonia.Input.Key.Escape});
                    await Wait(()=>!EpisodeDrawer.IsVisible && WindowState==Avalonia.Controls.WindowState.FullScreen,"drawer Escape");
                    Fullscreen();
                    OfferButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                }
                else
                {
                    await Wait(() => File.Exists(FileName("invite")), "invite");
                    InviteBox.Text = File.ReadAllText(FileName("invite"));
                    File.Delete(FileName("invite"));
                    StartRoom(false, true);
                    await Wait(() => transfer.State == "incoming" && transfer.Count == 3, "season offered");
                    SaveMovie(dir);
                }
                bool SubtitlesActive() => sidecars.Count == 1 && player.Spu >= 0;
                await Wait(() => currentIndex == 0 && ready && !running && player.State == VLCState.Paused
                    && SubtitlesActive() && CanAdvance, "first episode paused with subtitles");
                await Barrier("paused");
                if (owner) Toggle();
                await Wait(() => running && player.IsPlaying && NextCard.IsVisible, "next episode visible");
                await Barrier("playing");
                if (!owner) RequestAdvance();
                await Wait(() => currentIndex == 1 && ready && running && player.IsPlaying && SubtitlesActive(),
                    "second episode playing with subtitles");
                await Barrier("advanced");
                await Wait(()=>CanAdvance,"third verified by both");
                if(owner) Seek(Duration-2000);
                await Wait(()=>countdown>0,"countdown");
                var started=TimelineSync.Now;
                await Wait(()=>currentIndex==2 && ready && running && player.IsPlaying && SubtitlesActive(),"third auto-started");
                if(TimelineSync.Now-started<9000) throw new Exception("countdown too short");
                await Barrier("finished");
                if(!PartnerHas(1)) throw new Exception("previous episode availability missing after switch");
                if(!owner) SelectEpisode(1);
                await Wait(()=>currentIndex==1 && ready && running && player.IsPlaying,"synchronized previous");
                await Barrier("back");
                await Wait(()=>NextCard.IsVisible,"up next after previous");
                await Barrier("visible-after-previous");
                if(!owner) NextCancel.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                await Wait(()=>cancelledNext && !NextCard.IsVisible,"partner dismissal");
                await Barrier("dismissed");
                await ReloadStyle();
                NextTick();
                if(!cancelledNext || NextCard.IsVisible) throw new Exception("dismissed card reappeared on reload");
                await Barrier("reloaded");
                Log("PASS");
            }
            catch (Exception e)
            {
                Log($"FAIL {e} {RoomStatus.Text} {StatusText.Text} transfer={transfer.State} index={currentIndex} ready={ready} running={running} player={player.State} subs={sidecars.Count} spu={player.Spu}");
            }
            finally { Close(); }
        };
    }
}
