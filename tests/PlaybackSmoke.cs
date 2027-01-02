using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using System.Runtime.InteropServices;

namespace SideRow.Desktop;

public partial class MainWindow
{
    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();
    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    private void VerifyEmbedded()
    {
        if (OperatingSystem.IsMacOS() && (player.NsObject == 0 ||
            TopLevel.GetTopLevel(Overlay) is not Window { IsVisible: true } surface ||
            surface == this || surface.TryGetPlatformHandle()?.Handle is null or 0))
            throw new Exception("Missing Cocoa video view or floating overlay window");
        if (!OperatingSystem.IsWindows()) return;
        var host = player.Hwnd;
        var root = TryGetPlatformHandle()!.Handle;
        const uint firstChild = 5;
        if (host == IntPtr.Zero || !IsChild(root, host) || !IsWindowVisible(host) ||
            GetWindow(host, firstChild) == IntPtr.Zero)
            throw new Exception($"Missing embedded VLC output (window {root}, host {host})");
    }

    private void CheckMacChrome()
    {
        if (SystemDecorations != SystemDecorations.Full || !ExtendClientAreaToDecorationsHint ||
            Header.Padding.Left < 72 || MainMenu.IsVisible || MinWindow.IsVisible ||
            MaxWindow.IsVisible || CloseWindow.IsVisible)
            throw new Exception("Incorrect native title bar or traffic light inset");

        var menus = NativeMenu.GetMenu(this)!.Items.OfType<NativeMenuItem>().ToArray();
        foreach (var name in new[] {"Media", "Playback", "Audio", "Subtitles", "Tools", "View"})
            if (!menus.Any(m => m.Header == name && m.Menu?.Items.Count > 0))
                throw new Exception("Missing native menu " + name);
        var app = NativeMenu.GetMenu(Application.Current!)!.Items.OfType<NativeMenuItem>();
        var media = menus.Single(m => m.Header == "Media").Menu!.Items.OfType<NativeMenuItem>();
        if (!app.Any(m => m.Gesture is { Key: Key.OemComma, KeyModifiers: KeyModifiers.Meta }) ||
            !app.Any(m => m.Header == "Quit SideRow" && m.Gesture is { Key: Key.Q, KeyModifiers: KeyModifiers.Meta }) ||
            !media.Any(m => m.Gesture is { Key: Key.O, KeyModifiers: KeyModifiers.Meta }) ||
            ToolTip.GetTip(Gear)?.ToString()?.Contains("⌘") != true)
            throw new Exception("Missing native Settings or Open gesture");
    }

    private bool MacTransportVisible()
    {
        var bounds = FloatingBar.Bounds;
        return OverlayWindow is { IsVisible: true, Opacity: > 0 } surface &&
            TopLevel.GetTopLevel(FloatingBar) == surface && TopLevel.GetTopLevel(DrawerPanel) == surface &&
            TopLevel.GetTopLevel(Feedback) == surface && FloatingBar.IsEffectivelyVisible &&
            FloatingBar.Opacity > 0 && Overlay.Opacity > 0 && bounds.Width > 400 && bounds.Height > 0 &&
            bounds.Top >= 0 && bounds.Left >= 0 && bounds.Right <= Overlay.Bounds.Width + 1 &&
            bounds.Bottom <= Overlay.Bounds.Height + 1 && bounds.Bottom >= Overlay.Bounds.Height - 50 &&
            CocoaOverlay.VisibleAbove(this, surface, player.NsObject);
    }

    private async Task CheckMacSwitches()
    {
        var root = Directory.CreateTempSubdirectory("wt-switch-");
        try
        {
            string[] paths = ["sample.mkv", "sample.mp4"];
            foreach (var path in paths) File.Copy(Path.Combine("tests/fixtures", path), Path.Combine(root.FullName, path));
            for (int i = 0; i < 16; i++)
            {
                var pick = OpenFolder(root.FullName);
                await Until(() => browser.IsVisible && browser.Rows.Count == 2, "stress library rows");
                var target = paths[i % 2];
                browser.Activate(Array.FindIndex(browser.Rows.ToArray(), row => row.Name == target));
                if (i % 4 == 0)
                {
                    var next = OpenFolder(root.FullName);
                    await Until(() => browser.IsVisible && browser.Rows.Count == 2, "superseding selection");
                    target = paths[1];
                    browser.Activate(Array.FindIndex(browser.Rows.ToArray(), row => row.Name == target));
                    await next.WaitAsync(TimeSpan.FromSeconds(6));
                }
                await pick.WaitAsync(TimeSpan.FromSeconds(6));
                if (!loaded || movie != Path.Combine(root.FullName, target) || playbackMedia == null)
                    throw new Exception($"Stale library selection at {i}");
            }
            await Until(() => player.State == VLCState.Paused, "last rapid switch");
            Toggle();
            await Until(() => player.IsPlaying && player.Time > 300 && player.VoutCount > 0, "rapid switch video output");
            Toggle();
            await Until(() => player.State == VLCState.Paused, "rapid switch pause");
            File.AppendAllText("artifacts/smoke.log", "20 library selections, 16 decoder switches OK\n");
        }
        finally { root.Delete(true); }
    }

    private async Task CheckMacDrawer()
    {
        var surface = OverlayWindow ?? throw new Exception("Missing overlay");
        WindowState = WindowState.Minimized;
        await Until(() => !surface.IsVisible, "hide overlay while minimized");
        await Task.Delay(800);
        WindowState = WindowState.Normal;
        await Until(() => surface.IsVisible && IsActive, "restore playback owner and overlay");
        ToggleDrawer();
        await Until(() => DrawerPanel.IsEffectivelyVisible && DrawerPanel.Opacity >= .99, "drawer open");
        if (Math.Abs(Overlay.Bounds.Height - DrawerPanel.Bounds.Bottom - DrawerPanel.Margin.Bottom) > 2)
            throw new Exception("Windowed drawer anchor");
        await Until(() => PlayerActive, "active playback window before fullscreen");
        var windowedSize = Bounds.Size;
        var toggle = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.F,
            KeyModifiers = KeyModifiers.Control | KeyModifiers.Meta };
        RaiseEvent(toggle);
        if (!toggle.Handled) throw new Exception("Control-Command-F ignored");
        await Until(() => WindowState == WindowState.FullScreen && !Header.IsVisible &&
            !Controls.IsVisible && Bounds.Size != windowedSize && FloatingBar.IsEffectivelyVisible &&
            DrawerPanel.Bounds.Top >= 0 && DrawerPanel.Bounds.Bottom <= FloatingBar.Bounds.Top,
            "Control-Command-F and drawer clearance");
        // AppKit resizes before the Space transition accepts another fullscreen toggle.
        await Task.Delay(800);
        await Until(MacTransportVisible, $"native fullscreen surface {surface.TryGetPlatformHandle()?.HandleDescriptor} bar={FloatingBar.Bounds} overlay={Overlay.Bounds}");
        File.AppendAllText("artifacts/smoke.log", $"Cocoa fullscreen bar {FloatingBar.Bounds} inside {Overlay.Bounds}\n");
        void Escape()
        {
            var e = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape };
            Overlay.RaiseEvent(e);
            if (!e.Handled) throw new Exception($"Escape ignored (active={PlayerActive}, state={WindowState})");
        }
        var fullSize = Bounds.Size;
        Escape();
        await Until(() => !EpisodeDrawer.IsVisible && WindowState == WindowState.FullScreen, "drawer Escape");
        Escape();
        try
        {
            await Until(() => WindowState != WindowState.FullScreen && Header.IsVisible &&
                Controls.IsVisible && !FloatingBar.IsVisible && Bounds.Size != fullSize,
                "fullscreen Escape");
        }
        catch (TimeoutException ex)
        {
            throw new Exception($"Escape state={WindowState} header={Header.IsVisible} controls={Controls.IsVisible} floating={FloatingBar.IsVisible} size={Bounds.Size} initial={windowedSize}", ex);
        }
    }

    private static void CheckPlaybackRouting()
    {
        if (!PlaybackBlocked(new TextBox(), null, false) ||
            !PlaybackBlocked(null, new NumericUpDown(), false) ||
            !PlaybackBlocked(new Button(), null, true) ||
            PlaybackBlocked(new Slider(), new Button(), false))
            throw new Exception("Text, popup or transport shortcut guard");

        var choices = MapSubtitles(
            [(-1, "Disable"), (19, "Forced"), (7, "Turkish"), (31, "English"), (11, "External.srt")],
            [(11, "spa"), (7, "tur"), (19, "eng"), (31, "eng"), (99, "fra")]);
        if (choices.Count != 5 || choices[-1].Label != "Off" || choices[19].Label != "Forced" ||
            choices[7].Label != "Turkish" || choices[31].Label != "English" ||
            choices[11].Label != "External.srt" || PreferredSubtitle(choices, ["tr"]) != 7 ||
            PreferredSubtitle(choices, ["en"]) != 31 || PreferredSubtitle(choices, ["es"]) != 11 ||
            PreferredSubtitle(choices, ["fr"]) != null || PreferredSubtitle(choices, ["off"]) != -1)
            throw new Exception("Subtitle ES ID mismatch");
    }

    private void CheckTransportKeys()
    {
        static void Press(Control target, Key key)
        {
            var down = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key };
            target.RaiseEvent(down);
            if (!down.Handled) throw new Exception($"Missed {key} on {target}");
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyUpEvent, Key = key });
        }
        var surface = OverlayWindow ?? throw new Exception("No overlay window");
        Press(surface, Key.Up);
        if (Volume.Value != 5 || ActionText.Text != "5%") throw new Exception("Overlay volume feedback");
        Press(Bar.PlayButton, Key.Down);
        if (Volume.Value != 0) throw new Exception("Main window volume");
        Press(Overlay, Key.M);
        Press(this, Key.M);
        if (Volume.Value != 0) throw new Exception("Mute shortcut");
    }

    partial void ConfigureSmoke()
    {
        useHistory=false;
        Localization.Loc.Instance.SetLanguage("en");
        Opened += async (_, _) =>
        {
            var log = Path.GetFullPath("artifacts/smoke.log");
            File.WriteAllText(log, "Window opened\n");
            try
            {
                if (OperatingSystem.IsWindows()) WindowsIconCheck.Check(this);
                if (OperatingSystem.IsMacOS()) CheckMacChrome();
                Volume.Value = 0;
                var guard=new MediaOperationCoordinator();
                var stale=guard.BeginReload();
                guard.Defer(new("seek",Position:9000));
                guard.ChangeMedia();
                var active=guard.BeginReload();
                guard.Defer(new("pause"));
                if(guard.Finish(stale).Length!=0 || !guard.Busy || guard.Finish(active) is not [{Type:"pause"}])
                    throw new Exception("decoder operation generation isolation");
                CheckPlaybackRouting();
                await PolishChecks.Run();
                await CheckFingerprints();
                CheckAss();
                CheckEpisodes();
                CheckPass2();
                CheckSubtitleCache();
                if(OperatingSystem.IsWindows())
                {
                    var root=Path.GetFullPath("artifacts/registry-test-"+Guid.NewGuid().ToString("N"));
                    var managedRoot=DownloadOrganizer.EnsureManagedRoot(root);
                    var managed=Directory.CreateDirectory(Path.Combine(managedRoot,"Series","Show","Show_Season_1")).FullName;
                    var video=Path.Combine(managed,"Episode.mkv");
                    File.WriteAllBytes(video,[1,2,3]);
                    var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(video)));
                    var local=new ReceivedStorage(Path.Combine(root,"records"));
                    local.Register(video,[new(video,hash,3),new(Path.GetFullPath("tests/fixtures/sample.mkv"),hash,3)]);
                    if(!local.Summary().Any || !local.Summary().Text.StartsWith("Files: 1 ") || !local.Summary().Text.Contains("3 B")) throw new Exception("Storage registry");
                    File.WriteAllBytes(video,[3,2,1]);
                    if(await local.RemoveWatchedAsync(this,_=>true,_=>false)!=T("prefs.nothingWatched") || !File.Exists(video))
                        throw new Exception("Changed files must not be deleted");
                    File.AppendAllText(log,"Received storage and tamper protection OK\n");
                }
                static void Click(Avalonia.Controls.Button button)=>button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                if (Controls.IsVisible || Bar.IsVisible)
                    throw new Exception("Idle bottom transport bar must be hidden before media loads");
                Click(LandingRoom);
                if(!Inspector.IsVisible || Pages.SelectedIndex!=0) throw new Exception("Landing room");
                Pages.SelectedIndex=1;
                Click(RoomButton);
                if(!RoomButton.Classes.Contains("active") || Pages.SelectedIndex!=0) throw new Exception("Switch inspector");
                Click(RoomButton);
                if(Inspector.IsVisible) throw new Exception("Close inspector");
                Click(RoomButton);
                await Task.Delay(350);
                Capture("window",Content as Avalonia.Controls.Control);
                ToggleInspector();
                var legacy=System.Text.Json.JsonSerializer.Deserialize<AppPreferences>("{\"Version\":1}");
                if(legacy is not {Capacity:8,UploadStreams:3,HostOnly:false} || string.IsNullOrWhiteSpace(legacy.DisplayName))
                    throw new Exception("Legacy room defaults");
                var dialog=new PlayerPreferences(prefs,storage.Summary,Cleanup,false);
                if(dialog.Sections.Items.Count!=9 || !dialog.UpNextCard.IsVisible) throw new Exception("Preferences pages");
                dialog.Show(this);
                await Task.Delay(200);
                Capture("preferences",dialog.Content as Avalonia.Controls.Control);
                dialog.Close();
                await CheckFormats();
                if (OperatingSystem.IsMacOS()) await CheckMacDrawer();
                File.AppendAllText(log,"MOV, M4V, WebM, AVI and TS playback and subtitles OK\n");
                if (OperatingSystem.IsMacOS()) await CheckMacSwitches();
                for (int repeat=0;repeat<3;repeat++) await CheckFolders();
                File.AppendAllText(log, "Folder selection OK\n");
                testStorage=Directory.CreateDirectory(Path.GetFullPath($"artifacts/studio-{Guid.NewGuid():N}")).FullName;
                useHistory=true;
                settingsEnabled=true;
                EarlyStart.IsChecked=true;
                EarlyPercent.Value=35;
                IncludeSubs.IsChecked=false;
                UploadLimit.Value=1.5m;
                var gate=new TransferStatus("waiting",Id:"test",Total:1048576,CanRelay:true);
                ShowTransfer(gate);
                if(!RelayButton.IsVisible || !AlwaysRelayButton.IsVisible || !CancelTransferButton.IsVisible ||
                   !TransferInfo.Text!.Contains("1 MiB") || RouteBadge.IsVisible)
                    throw new Exception("Missing relay choices or wrong transfer size.");
                ShowTransfer(gate with {State="moving",CanRelay=false,Route="Direct"});
                if(RelayButton.IsVisible || AlwaysRelayButton.IsVisible || !RouteBadge.IsVisible || RouteLabel.Text!="Direct")
                    throw new Exception("Direct upgrade did not replace the relay prompt.");
                ShowTransfer(gate);
                AlwaysRelayButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                ShowTransfer(gate with {State="moving",CanRelay=false,Route="Relay"});
                if(!RouteBadge.IsVisible || RouteLabel.Text!="Relay") throw new Exception("Missing relay badge.");
                ShowTransfer(new());
                var stored=System.Text.Json.JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(SettingsFile));
                if(stored is not {Version:1, Early:true, Threshold:35, IncludeSubs:false, Limit:1.5m, AutoAllowRelayTransfers:true})
                    throw new Exception("Transfer defaults did not persist.");
                settingsEnabled=false;
                File.AppendAllText(log,"Inspector defaults saved to isolated JSON settings\n");
                var palette = new CommandPalette([("Frame step","E"),("Stats","I")]);
                var result=palette.ShowDialog<string?>(this);
                palette.SearchBox.Text="Stats";
                await Task.Delay(150);
                palette.RaiseEvent(new Avalonia.Input.KeyEventArgs {RoutedEvent=KeyDownEvent,Key=Avalonia.Input.Key.Enter});
                if(await result!="Stats") throw new Exception("command filter");
                foreach (var ext in new[] { "mkv", "mp4" })
                {
                    if(ext=="mp4") ToggleNight();
                    if(ext=="mp4")
                        style=new SubtitleStyle { Font="Arial", Color=0xFFFF00, RelativeSize=12, Bold=true,
                            Outline=4, BackgroundOpacity=96, Margin=20 };
                    var items = new List<IStorageItem>();
                    foreach (var suffix in new[] { ext, "srt", "ass" })
                        items.Add(await StorageProvider.TryGetFileFromPathAsync(
                            Path.GetFullPath("tests/fixtures/sample." + suffix)) ?? throw new Exception(suffix));
                    OpenFiles(items);
                    await Until(() => player.State == VLCState.Paused && player.IsSeekable, "loaded paused");
                    if (!Controls.IsVisible || !Bar.IsVisible)
                        throw new Exception("Transport bar must appear once media loads");
                    if(IsSeries || Bar.EpisodesButton.IsVisible || Hud.EpisodesButton.IsVisible || Bar.NextEpisodeButton.IsVisible || Hud.NextEpisodeButton.IsVisible || ScopePanel.IsVisible || SeasonStatus.IsVisible || browser.AllowSeasonSelection || NextCard.IsVisible) throw new Exception("movie mode");
                    if(ext=="mkv")
                    {
                        var count=sidecars.Count;
                        var old=player;
                        AdjustScale(-25);
                        await Until(()=>!operations.Busy && player!=old && player.IsSeekable && player.State==VLCState.Paused && player.SpuCount>=4,"reload scale");
                        if(style.Percent!=75 || sidecars.Count!=count) throw new Exception("scale or subtitle reload");
                        File.AppendAllText(log,"Scale reload verified\n");
                    }
                    var initialTime = player.Time;
                    await Task.Delay(400);
                    if (player.State != VLCState.Paused || player.Time != initialTime || initialTime > 100)
                        throw new Exception("movie advanced before play");
                    await Until(HasPlayGlyph, "paused play glyph");
                    if(Bar.PlayButton.Focusable || Hud.Volume.Focusable) throw new Exception("Transport focus");
                    CheckTransportKeys();
                    Click(Bar.PlayButton);
                    await Until(()=>player.IsPlaying,"transport click");
                    void Space(Avalonia.Controls.Control target)
                    {
                        var down=new Avalonia.Input.KeyEventArgs{RoutedEvent=KeyDownEvent,Key=Avalonia.Input.Key.Space};
                        target.RaiseEvent(down);
                        if(!down.Handled) throw new Exception("Space missed");
                        target.RaiseEvent(new Avalonia.Input.KeyEventArgs{RoutedEvent=KeyDownEvent,Key=Avalonia.Input.Key.Space});
                        target.RaiseEvent(new Avalonia.Input.KeyEventArgs{RoutedEvent=KeyUpEvent,Key=Avalonia.Input.Key.Space});
                    }
                    Space(Bar.PlayButton);
                    await Until(()=>player.State==VLCState.Paused,"Space after click");
                    RestoreFocus();
                    await Task.Delay(80);
                    var key = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.K };
                    Overlay.RaiseEvent(key);
                    if (!key.Handled) throw new Exception("K missed");
                    Overlay.RaiseEvent(new KeyEventArgs { RoutedEvent = KeyUpEvent, Key = Key.K });
                    await Until(() => player.Time > 500 && player.VoutCount > 0, "video");
                    await Until(() => player.IsPlaying && HasPlayGlyph(), "playing pause glyph");
                    VerifyEmbedded();
                    await Until(() => player.AudioTrackCount >= 3 && player.SpuCount >= 4, "tracks");
                    await Until(() => AudioTracks.Items.Count >= 3 && SubTracks.Items.Count >= 4, "track menus");
                    if(engineStyle!=style) throw new Exception("style not applied");
                    ShowInspector(1);
                    ToggleStats();
                    await Task.Delay(300);
                    Capture("filters",Inspector);
                    if(ext=="mkv")
                    {
                        ShowAction("seek");
                        await Until(()=>Feedback.Opacity>.99,"fade in");
                        feedbackMotion.Hide();
                        await Until(()=>Feedback.Opacity is >0 and <.95,"fade out");
                        ShowAction("pause");
                        await Task.Delay(350);
                        if(!Feedback.IsVisible || Feedback.Opacity<.99) throw new Exception("Interrupted fade");
                        File.AppendAllText(log,"Room toggle, landing, Space and interruptible fade OK\n");
                        foreach(var action in new[]{"play","pause","seek","volume","end"})
                        {
                            ShowAction(action,position:80);
                            Feedback.UpdateLayout();
                            Capture("osd-"+action,Feedback);
                        }
                    }
                    File.AppendAllText(log,string.Join(", ",Bar.Timeline.Chapters)+"\n");
                    if(ext=="mkv" && (Bar.Timeline.Chapters.Length!=2 || Hud.Timeline.Chapters[1]!=(5000L,"Finale")))
                        throw new Exception($"chapter markers {Bar.Timeline.Chapters.Length}");
                    if(!StatsText.Text!.Contains("640") || eqBandSliders.Count!=10) throw new Exception("stats or filters");
                    pictureSliders[VideoAdjustOption.Contrast].Value=1.1;
                    Filters.ResetPicture.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    if(pictureSliders.Values.Any(s=>s.Value!=1)) throw new Exception("picture reset");
                    Bar.ClockButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    await Until(()=>Bar.ClockText.Text!.Contains("−"),"remaining time");
                    Hud.ClockButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                    ToggleStats();
                    ToggleInspector();
                    Delay(false,50);
                    Delay(true,-50);
                    if (player.AudioDelay!=50000 || player.SpuDelay!=-50000) throw new Exception("local timing");
                    Delay(false,0);
                    Delay(true,0);
                    equalizer=0;
                    ApplyEqualizer();
                    equalizer=-1;
                    ApplyEqualizer();
                    aspect="4:3"; crop="16:9"; scale=.5f;
                    ApplyFraming();
                    if (player.AspectRatio!="4:3" || player.CropGeometry!="16:9" || player.Scale!=.5f)
                        throw new Exception("framing");
                    aspect=crop=null; scale=0;
                    ApplyFraming();
                    ToggleMute();
                    if (Volume.Value == 0) throw new Exception("volume restore");
                    ToggleMute();
                    if (Volume.Value != 0) throw new Exception("mute");
                    Minimal();
                    await Task.Delay(150);
                    if (Header.IsVisible || Controls.IsVisible) throw new Exception("minimal");
                    VerifyEmbedded();
                    Minimal();
                    Toggle();
                    await Until(() => player.State == VLCState.Paused, "pause");
                    Seek(4500);
                    Toggle();
                    await Until(() => player.Time >= 4300 && player.IsPlaying, "seek");
                    SelectRate(1.25f);
                    await Until(() => Math.Abs(player.Rate - 1.25) < 0.01, "speed");
                    Fullscreen();
                    await Task.Delay(350);
                    if (Controls.IsVisible || !FloatingBar.IsEffectivelyVisible || FloatingBar.Bounds.Width<400 ||
                        FloatingBar.Bounds.Height>86 || Hud.PlayGlyph.Data==null) throw new Exception($"fullscreen overlay {FloatingBar.Bounds} {Overlay.Bounds}");
                    var center = new Avalonia.Point(Bounds.Width/2, Bounds.Height/2);
                    UpdateFullscreenBar(center, false, controlsUntil+1);
                    if (FloatingBar.IsVisible && !FloatingBar.IsPointerOver) throw new Exception("fullscreen controls did not hide");
                    if (OperatingSystem.IsMacOS())
                    {
                        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                        Overlay.RaiseEvent(new PointerEventArgs(PointerMovedEvent, Overlay, pointer, OverlayWindow!,
                            center, 0, new PointerPointProperties(), KeyModifiers.None));
                        if (!FloatingBar.IsVisible) throw new Exception("Pointer move did not wake transport");
                        await Until(MacTransportVisible, "native pointer wake and bounds");
                    }
                    else UpdateFullscreenBar(center, true, TimelineSync.Now);
                    if (!FloatingBar.IsVisible) throw new Exception("pointer movement did not restore controls");
                    Space(Hud.PlayButton);
                    await Until(()=>player.State==VLCState.Paused && Feedback.IsEffectivelyVisible &&
                        ActionText.Text=="You paused" && ActionIcon.Bounds.Width>0,"fullscreen pause feedback");
                    await Task.Delay(300);
                    if (Overlay.Bounds.Width < Video.Bounds.Width-5 || Overlay.Bounds.Height < Video.Bounds.Height-5)
                        throw new Exception($"overlay misaligned {Overlay.Bounds} vs {Video.Bounds}");
                    try
                    {
                        // Hosted Windows VMs can have no audio endpoint. Keep testing both
                        // controls, their readouts and the icon even without a native mixer.
                        var noOutput = OperatingSystem.IsWindows() && waveOutGetNumDevs() == 0;
#if HOSTED_MAC_TEST
                        noOutput = player.Volume < 0;
#endif
                        if (noOutput) File.AppendAllText(log, $"No audio output device (VLC volume {player.Volume}), checking volume controls only\n");
                        Task CheckVolume(int expected) => Until(() => Volume.Value == expected &&
                            Hud.Volume.Value == expected && (noOutput || player.Volume == expected) &&
                            Bar.VolumePercent.Text == $"{expected}%" && Hud.VolumePercent.Text == $"{expected}%" &&
                            Hud.VolumeGlyph.Data == PlayerIcon(expected==0 ? "MutedIcon" : "VolumeIcon"), $"volume {expected}% (bar {Volume.Value}, HUD {Hud.Volume.Value}, VLC {player.Volume})");
                        void Press(Avalonia.Input.Key key) => RaiseEvent(new Avalonia.Input.KeyEventArgs
                            { RoutedEvent = KeyDownEvent, Key = key });

                        Hud.Volume.SetFromPointer(Hud.Volume.Bounds.Width);
                        await CheckVolume(125);
                        if (ext == "mkv")
                        {
                            using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)FloatingBar.Bounds.Width,80));
                            image.Render(FloatingBar);
                            image.Save("artifacts/fullscreen-toolbar.png");
                        }
                        Press(Avalonia.Input.Key.Up);
                        await CheckVolume(130);
                        for (var step = 0; step < 15; step++) Press(Avalonia.Input.Key.Up);
                        await CheckVolume(200);
                        ToggleMute();
                        await CheckVolume(0);
                        ToggleMute();
                        await CheckVolume(200);
                        Press(Avalonia.Input.Key.Down);
                        await CheckVolume(195);
                        for (var step = 0; step < 40; step++) Press(Avalonia.Input.Key.Down);
                        await CheckVolume(0);
                    }
                    finally { Volume.Value = 0; }
                    Snapshot();
                    await Until(()=>Directory.GetFiles(testStorage,"*.png",SearchOption.AllDirectories).Length>0,"snapshot");
                    Toggle();
                    VerifyEmbedded();
                    Fullscreen();
                    await Task.Delay(250);
                    VerifyEmbedded();
                    File.AppendAllText(log, $"{ext} OK {player.Length}ms {player.AudioTrackCount} audio choices {player.SpuCount} subtitle choices\n");
                    Toggle();
                    await Until(()=>player.State==VLCState.Paused,"pause before saving");
                    SeekLocal(3750);
                    await Until(()=>Math.Abs(player.Time-3750)<150,"history position");
                    Delay(false,50);
                    OpenFiles(items);
                    await Until(()=>pending==null && player.State==VLCState.Paused && Math.Abs(player.Time-3750)<1000 && player.AudioDelay==50000 && StatusText.Text?.StartsWith("Resumed at ")==true,"history round trip");
                    Align(Avalonia.Input.Key.H);
                    Loop();
                    SeekLocal(4800);
                    await Until(()=>player.Time>=4700,"mark B");
                    Loop();
                    Align(Avalonia.Input.Key.J);
                    Align(Avalonia.Input.Key.K);
                    if (player.SpuDelay>=0 || loopB==null) throw new Exception("alignment or loop");
                    Toggle();
                    await Until(()=>player.Time<4600 && player.IsPlaying,"loop back to A");
                    Loop();
                    Toggle();
                    await Until(()=>player.State==VLCState.Paused,"after loop");
                }
                await CheckPartialDownloads();
                File.AppendAllText(log,"Unfinished downloads listed and deleted OK\n");
                await CheckTiming();
                File.AppendAllText(log,"Automatic timing by sound, its failures and Cancel, and waiting ratings OK\n");
                await CheckConfirmation();
                File.AppendAllText(log,"Discord invites and web addresses from others wait for a click OK\n");
                File.AppendAllText(log, "PASS\n");
            }
            catch (Exception ex) { File.AppendAllText(log, $"FAIL {ex} {StatusText.Text} {player.State} {player.Time} {player.SpuCount}\n"); }
            finally { Close(); }
        };
    }

    private async Task CheckFolders()
    {
        var folder=Directory.CreateDirectory(Path.GetFullPath($"artifacts/folder-{Guid.NewGuid():N}/Movie night")).FullName;
        string Item(string name)=>Path.Combine(folder,name);
        File.Copy("tests/fixtures/sample.srt",Item("Episode 10.srt"));
        Directory.CreateDirectory(Item("Show/Season 10"));
        await OpenFolder(folder);
        if (StatusText.Text!="No supported videos in this folder.") throw new Exception("folder filter");
        var welcome=OpenFolder(Path.GetFullPath("tests/fixtures"));
        await Until(()=>browser.IsEffectivelyVisible && browser.Parent==(loaded?Overlay:EmptyState),"welcome browser");
        browser.RaiseEvent(new Avalonia.Input.KeyEventArgs
            { RoutedEvent=KeyDownEvent,Key=Avalonia.Input.Key.Escape });
        await welcome.WaitAsync(TimeSpan.FromSeconds(2));
        if (browser.IsVisible || !WelcomeButton.IsVisible) throw new Exception("welcome escape");
        string Nested(string name)=>Path.Combine("Show","Season 10",name);
        var first=Item(Nested("Episode 10.MKV"));
        File.Copy("tests/fixtures/sample.mkv",first);
        await OpenFolder(folder);
        await Until(()=>movie==first && player.State==VLCState.Paused,"single nested movie");
        Directory.CreateDirectory(Item("Show/Season 2"));
        var other=Path.Combine("Show","Season 2","Episode 2.mp4");
        File.Copy("tests/fixtures/sample.mp4",Item(other));
        File.Copy("tests/fixtures/sample.mp4",Item(Nested("Episode 2.mp4")));
        File.Copy("tests/fixtures/sample.mp4",Item("Intro.mp4"));
        if (browser.IsVisible) throw new Exception("folder browser was visible before opening");
        var cancel=OpenFolder(folder);
        await Until(()=>browser.IsEffectivelyVisible,"inline folder browser");
        if (browser.Parent!=Overlay ||
            OwnedWindows.Any(window=>window.GetType().Name==nameof(MovieChooser)))
            throw new Exception("folder browser opened outside the player");
        browser.Cancel();
        await cancel;
        if (browser.IsVisible || movie!=first) throw new Exception("cancel did not restore the player");
        File.AppendAllText("artifacts/smoke.log","Starting library metadata\n");
        var choose=OpenFolder(folder);
        await Until(()=>browser.IsEffectivelyVisible,"choose movie in folder browser");
        int RowIndex(string name)=>Array.FindIndex(browser.Rows.ToArray(),row=>row.Name==name);
        var show=RowIndex("Show");
        if (show<0 || !browser.Rows[show].Folder || browser.Rows[show].Count!=3 ||
            browser.Rows[show].Expanded || RowIndex("Season 2")>=0)
            throw new Exception("show folder should start collapsed");
        browser.Activate(show);
        var season2=RowIndex("Season 2");
        var season10=RowIndex("Season 10");
        if (season2<0 || season10<=season2 || !browser.Rows[season2].Folder ||
            !browser.Rows[season10].Folder || browser.Rows[season10].Expanded ||
            RowIndex("Episode 2.mp4")>=0)
            throw new Exception("collapsed seasons or numeric folder ordering");
        browser.Activate(season10);
        var episode2=RowIndex("Episode 2.mp4");
        var episode10=RowIndex("Episode 10.MKV");
        if (!browser.Rows[season10].Expanded || episode2!=season10+1 || episode10!=episode2+1 ||
            browser.Rows[episode2].Folder || browser.Rows[episode10].Folder)
            throw new Exception("expanded season or numeric movie ordering");
        await Task.Delay(250);
        await Until(()=>browser.Rows[episode2].Milliseconds>0 && browser.Rows[episode2].Video.Contains("640"),"metadata");
        File.AppendAllText("artifacts/smoke.log","Metadata ready, rendering library\n");
        var size=new Avalonia.PixelSize((int)Math.Ceiling(browser.Bounds.Width),
            (int)Math.Ceiling(browser.Bounds.Height));
        using (var image=new Avalonia.Media.Imaging.RenderTargetBitmap(size))
        {
            browser.SeasonPanel.IsExpanded=true;
            browser.UpdateLayout();
            image.Render(browser);
            image.Save("artifacts/folder-browser.png");
        }
        File.AppendAllText("artifacts/smoke.log","Choosing library row\n");
        browser.FocusSearch();
        browser.SearchBox.Text="Intro";
        await Until(()=>browser.Rows.Count==1 && browser.Rows[0].Name=="Intro.mp4","filter rows");
        browser.SearchBox.Text="";
        await Until(()=>RowIndex("Episode 2.mp4")>=0,"clear filter");
        browser.Activate(RowIndex("Episode 2.mp4"));
        await choose;
        await Until(()=>movie==Item(Nested("Episode 2.mp4")) && player.State==VLCState.Paused,"duplicate filename selection");
    }

    private static void Capture(string name,Avalonia.Controls.Control? view)
    {
        if(view==null) return;
        using var bitmap=new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)view.Bounds.Width,(int)view.Bounds.Height));
        bitmap.Render(view);
        bitmap.Save("artifacts/"+name+".png");
    }

    private bool HasPlayGlyph() =>
        Bar.PlayGlyph is Avalonia.Controls.Shapes.Path { Data: not null } glyph &&
        glyph.Bounds.Width > 0 && glyph.Bounds.Height > 0 &&
        glyph.Data == PlayerIcon(player.IsPlaying ? "PauseIcon" : "PlayIcon");

    private static async Task Until(Func<bool> condition, string stage)
    {
        for (var n = 0; n < 80; n++)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException(stage);
    }
}

public partial class MovieChooser
{
    partial void TraceProbe(string stage)
    {
        if (OperatingSystem.IsWindows()) File.AppendAllText("artifacts/probe.log", stage + "\n");
    }
}
