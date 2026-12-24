using LibVLCSharp.Shared;
using System.Diagnostics;

namespace SideRow.Desktop;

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
                var scenario = Environment.GetEnvironmentVariable("WT_SEASON_SCENARIO");
                if (scenario is "next" or "next-early" or "next-wait" or "next-needed" or "next-eof")
                {
                    var firstPath = Copy("Show.S01E01", ".mkv");
                    var library = owner ? (scenario == "next-eof"
                        ? new[] { firstPath, Copy("Show.S01E02", ".mp4"), Copy("Show.S01E03", ".mkv") }
                        : new[] { firstPath, Copy("Show.S01E02", ".mp4") }) : [firstPath];
                    if (owner)
                    {
                        Copy("Show.S01E02", ".tur.srt");
                        if (scenario == "next-eof") Copy("Show.S01E03", ".tur.srt");
                        if (scenario is "next-early" or "next-wait")
                        {
                            File.Copy("tests/fixtures/early.mp4", library[1], true);
                            UploadLimit.Value = 3;
                        }
                    }
                    LoadVideo(firstPath, []);
                    SetLocalQueue(library, firstPath);
                    await Wait(() => player.State == VLCState.Paused && player.IsSeekable, "loaded");
                    if (owner)
                    {
                        prefs = prefs with { DefaultKnockToJoin = true };
                        StartRoom(true, true);
                        await Wait(() => CopyInviteButton.IsVisible, "created");
                        File.WriteAllText(FileName("invite.tmp"), InviteBox.Text);
                        File.Move(FileName("invite.tmp"), FileName("invite"));
                        await Wait(() => AcceptButton.IsVisible, "request");
                        peer!.Send(new { op = "accept" });
                    }
                    else
                    {
                        await Wait(() => File.Exists(FileName("invite")), "invite");
                        InviteBox.Text = File.ReadAllText(FileName("invite"));
                        StartRoom(false, true);
                    }
                    await Wait(() => ready && BothReady && revision > 0, "matched");
                    await Barrier("matched");
                    if (scenario == "next-eof")
                    {
                        void Click(Avalonia.Controls.Button button) =>
                            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        if (owner) Toggle();
                        await Wait(() => running && player.IsPlaying, "playing first episode");
                        await Barrier("playing-first");
                        if (owner)
                        {
                            Click(Bar.NextEpisodeButton);
                            await Wait(() => movie == library[1] && WaitingCard.IsVisible &&
                                player.State == VLCState.Paused, "host loaded next paused");
                            pendingSeason = new([library[1], library[2]], 0, prefs.PreferredOnly);
                            await OfferSeason();
                        }
                        else
                        {
                            await Wait(() => finishingEpisode && player.IsPlaying &&
                                Episode.Parse(movie).Token == "S01E01", "guest finishing first episode");
                            await Wait(() => transfer.State == "incoming" && transfer.Count == 2, "batch offer");
                            EarlyStart.IsChecked = false;
                            SaveMovie(dir);
                        }
                        await Wait(() => transfer.State is "sent" or "received", "batch completed");
                        if (!owner && (!finishingEpisode || !player.IsPlaying || Episode.Parse(movie).Token != "S01E01"))
                            throw new Exception("Batch download interrupted or jumped active guest playback");
                        await Wait(() => ready && MatchKind == "Exact Match" && !WaitingCard.IsVisible &&
                            Episode.Parse(movie).Token == "S01E02" && player.State == VLCState.Paused, "auto-opened exact target after EOF");
                        await Barrier("eof-opened");
                        Log("PASS");
                        return;
                    }
                    if (scenario is "next-wait" or "next-needed")
                    {
                        void Click(Avalonia.Controls.Button button) =>
                            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        if (owner)
                        {
                            if (scenario == "next-wait")
                            {
                                await Wait(() => Following != null && CanSendFollowing(Following), "sendable");
                                await SendFollowing();
                                await Wait(() => transfer.State == "moving" && transfer.Done > 0, "sending");
                            }
                            Click(Bar.NextEpisodeButton);
                            await Wait(() => movie == library[1] && WaitingCard.IsVisible &&
                                player.State == VLCState.Paused, "host loaded next paused");
                            if (scenario == "next-needed")
                            {
                                if (!SendCurrent.IsVisible) throw new Exception("Missing send prompt");
                                Click(SendCurrent);
                            }
                            if (SendCurrent.IsVisible || ChooseWaiting.IsVisible || Flow(currentIndex).CanSend)
                                throw new Exception("Duplicate offer while queued");
                            if (scenario == "next-wait" && WaitingStatus.Text?.Contains('%') != true)
                                throw new Exception("Missing live progress");
                        }
                        else
                        {
                            await Wait(() => transfer.State == "incoming", "single offer");
                            EarlyStart.IsChecked = false;
                            SaveMovie(dir);
                        }
                        await Wait(() => transfer.State is "sent" or "received", "completed");
                        await Wait(() => ready && MatchKind == "Exact Match" && !WaitingCard.IsVisible &&
                            Episode.Parse(movie).Token == "S01E02" && player.State == VLCState.Paused, "partner auto-open");
                        await Barrier("auto-opened");
                        Log("PASS");
                        return;
                    }
                    if (owner)
                    {
                        Toggle();
                        await Wait(() => NextCard.IsVisible && SendNext.IsVisible, "send next visible");
                        SendNext.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                        if (SendNext.IsVisible || currentIndex != 0 || movie != firstPath)
                            throw new Exception("Send next changed playback or stayed enabled");
                    }
                    else
                    {
                        await Wait(() => transfer.State == "incoming" && transfer.Count == 1, "single offer");
                        if (SendNext.IsVisible || transfer.Subs != 1) throw new Exception("Receiver or subtitles");
                        EarlyStart.IsChecked = scenario == "next-early";
                        SaveMovie(dir);
                    }
                    await Wait(() => CanAdvance && NextNow.IsEnabled && NextCard.IsVisible && !SendNext.IsVisible, "next ready");
                    if (currentIndex != 0 || movie != firstPath) throw new Exception("Premature advance");
                    if (scenario == "next-early" && (transfer.Done >= transfer.Total || (!owner && Following?.Early == null)))
                        throw new Exception("Early readiness did not precede completion");
                    await Barrier("next-ready");
                    if (owner) RequestAdvance();
                    else
                    {
                        await Wait(() => finishingEpisode && player.IsPlaying && currentIndex == 0,
                            "host advance preserves active guest playback");
                        Toggle(); // Explicitly join the host before local EOF.
                    }
                    await Wait(() => currentIndex == 1 && ready && player.IsPlaying && sidecars.Count == 1, "next playing");
                    await Barrier("next-playing");
                    if (scenario == "next-early")
                        await Wait(() => transfer.State is "sent" or "received", "next fully verified");
                    Log("PASS");
                    return;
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
                    prefs = prefs with { DefaultKnockToJoin = true };
                    StartRoom(true, true);
                    await Wait(() => CopyInviteButton.IsVisible, "created");
                    File.WriteAllText(FileName("invite.tmp"), InviteBox.Text);
                    File.Move(FileName("invite.tmp"), FileName("invite"));
                    await Wait(() => AcceptButton.IsVisible, "request");
                    peer!.Send(new { op = "accept" });
                    await Wait(() => epoch != "", "connected");
                    SetLocalQueue([first,second,third],first);
                    ShowInspector(0);
                    await Wait(()=>ScopePanel.IsVisible && Scope.ItemCount==3,"series inspector");
                    Scope.SelectedIndex=CustomScope;
                    if (!EpisodePicker.IsVisible || choices.Length != 3 || selection.Indices.Length != 3)
                        throw new Exception("Custom episode picker");
                    ClearEpisodes.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    if (OfferButton.IsEnabled) throw new Exception("Empty selection allowed");
                    choices[2].IsChecked = choices[0].IsChecked = true;
                    if (!selection.Indices.SequenceEqual([0,2]) || !OfferButton.IsEnabled)
                        throw new Exception("Non-contiguous selection");
                    if (scenario != "subset") Scope.SelectedIndex=WholeScope;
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
                    await Wait(() => transfer.State == "incoming" && transfer.Count == (scenario == "subset" ? 2 : 3), "season offered");
                    SaveMovie(dir);
                }
                if (scenario == "subset")
                {
                    await Wait(() => transfer.State is "sent" or "received", "subset complete");
                    if (queue.Length != 2 || !queue.All(e => e.Files?.Length == 2) ||
                        !queue.Select(e => Episode.Parse(e.Name).Number).SequenceEqual([1, 3]))
                        throw new Exception("Wrong subset or missing sidecars");
                    await Barrier("subset-complete");
                    Log("PASS");
                    return;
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
                // Selecting the previous episode clears remote availability during reload.
                if(!PartnerHas(1)) throw new Exception("previous episode availability missing after switch");
                await Barrier("finished");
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
                Log($"FAIL {e} {RoomStatus.Text} {StatusText.Text} transfer={transfer.State} index={currentIndex} ready={ready} running={running} player={player.State} subs={sidecars.Count} spu={player.Spu} canAdvance={CanAdvance} q={queue.Length} qid={queueId.Length > 0}");
            }
            finally { Close(); }
        };
    }
}
