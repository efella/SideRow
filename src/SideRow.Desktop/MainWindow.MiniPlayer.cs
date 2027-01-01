using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly record struct MiniPlayerSnapshot(
        double Width,
        double Height,
        PixelPoint Position,
        WindowState WindowState,
        bool Topmost,
        bool Minimal,
        bool InspectorVisible);

    private bool miniPlayer;
    private MiniPlayerSnapshot? miniSnapshot;
    private long miniControlsUntil;
    private bool miniDragging;
    private PixelPoint miniDragCursorStart;
    private PixelPoint miniDragWindowStart;

    private void SetupMiniPlayer()
    {
        MiniPlayerMenu.Click += (_, _) => ToggleMiniPlayer();
        MiniPlayButton.Click += (_, _) => { Toggle(); RestoreFocus(); };
        MiniMuteButton.Click += (_, _) => { ToggleMute(); RestoreFocus(); };
        MiniExitButton.Click += (_, _) => ExitMiniPlayer();
        MiniVolume.ValueChanged += (_, _) =>
        {
            if (updating) return;
            Volume.Value = MiniVolume.Value;
        };

        MiniTimeline.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(MiniTimeline).Properties.IsLeftButtonPressed)
            {
                activeDrag = MiniTimeline;
                dragSeekOrigin = Math.Max(0, player.Time);
            }
        }, RoutingStrategies.Tunnel);

        void FinishMiniSeek()
        {
            if (activeDrag != MiniTimeline) return;
            activeDrag = null;
            var origin = dragSeekOrigin;
            dragSeekOrigin = -1;
            if (!closed && loaded)
            {
                var target = (long)(MiniTimeline.Value * Duration / 1000);
                if (origin >= 0 && Math.Abs(target - origin) >= 500 && (peer == null || (ready && BothReady && CanControl)))
                    seekHistory.Push(origin);
                Seek(target, recordHistory: false);
            }
            RestoreFocus();
        }
        MiniTimeline.PointerCaptureLost += (_, _) => FinishMiniSeek();
        MiniTimeline.AddHandler(PointerReleasedEvent, (_, _) => FinishMiniSeek(), RoutingStrategies.Bubble, true);

        Overlay.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!miniPlayer || e.Source != Overlay || !e.GetCurrentPoint(Overlay).Properties.IsLeftButtonPressed)
                return;
            miniDragging = true;
            miniDragWindowStart = Position;
            var local = e.GetPosition(Overlay);
            miniDragCursorStart = Overlay.PointToScreen(local);
            e.Pointer.Capture(Overlay);
            e.Handled = true;
        }, RoutingStrategies.Bubble);

        Overlay.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (miniPlayer)
                miniControlsUntil = Now + 2200;
            if (!miniDragging || !miniPlayer) return;
            var currentScreen = Overlay.PointToScreen(e.GetPosition(Overlay));
            var dx = currentScreen.X - miniDragCursorStart.X;
            var dy = currentScreen.Y - miniDragCursorStart.Y;
            Position = new PixelPoint(miniDragWindowStart.X + dx, miniDragWindowStart.Y + dy);
        }, RoutingStrategies.Bubble);

        void EndMiniDrag(IPointer pointer)
        {
            if (!miniDragging) return;
            miniDragging = false;
            if (pointer.Captured == Overlay) pointer.Capture(null);
            RestoreFocus();
        }
        Overlay.AddHandler(PointerReleasedEvent, (_, e) => EndMiniDrag(e.Pointer), RoutingStrategies.Bubble);
        Overlay.PointerCaptureLost += (_, e) => EndMiniDrag(e.Pointer);
    }

    private void ToggleMiniPlayer()
    {
        if (miniPlayer) ExitMiniPlayer();
        else EnterMiniPlayer();
    }

    private void EnterMiniPlayer()
    {
        if (miniPlayer || !loaded || browser.IsVisible) return;
        if (WindowState == WindowState.FullScreen) Fullscreen();

        var snapState = WindowState;
        var snapW = snapState == WindowState.Normal && Bounds.Width >= 780 ? Bounds.Width : normalWidth;
        var snapH = snapState == WindowState.Normal && Bounds.Height >= 410 ? Bounds.Height : normalHeight;
        var snapPos = snapState == WindowState.Normal
            ? Position
            : new PixelPoint(normalX ?? Position.X, normalY ?? Position.Y);

        miniSnapshot = new MiniPlayerSnapshot(snapW, snapH, snapPos, snapState, Topmost, minimal, Inspector.IsVisible);
        miniPlayer = true;
        miniDragging = false;

        HideDrawer();
        Header.IsVisible = false;
        Inspector.IsVisible = false;
        FloatingBar.IsVisible = false;
        UpdateBanner.IsVisible = false;
        DiscordBanner.IsVisible = false;
        DiscordToast.IsVisible = false;
        ReadyCheckBanner.IsVisible = false;
        ReadyCheckToast.IsVisible = false;
        CloseChatInput(restoreFocus: false);
        RefreshChatOverlay();
        SkipIntroButton.IsVisible = false;
        UpdateLibraryButtonVisibility();
        UpdateControlsVisibility();

        WindowState = WindowState.Normal;
        MinWidth = 360;
        MinHeight = 203;
        Width = 480;
        Height = 270;

        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        if (screen != null)
        {
            var scale = screen.Scaling > 0 && double.IsFinite(screen.Scaling) ? screen.Scaling : 1.0;
            var area = screen.WorkingArea;
            var physW = (int)Math.Round(Width * scale);
            var physH = (int)Math.Round(Height * scale);
            var margin = (int)Math.Round(24 * scale);
            Position = new PixelPoint(
                area.X + Math.Max(0, area.Width - physW - margin),
                area.Y + Math.Max(0, area.Height - physH - margin));
        }

        Topmost = true;
        TopMenu.Header = T("menu.disableAlwaysOnTop");
        MiniPlayerMenu.Header = T("menu.exitMiniPlayer");
        miniControlsUntil = Now + 2500;
        UpdateMiniBarControls();
        MiniBar.IsVisible = true;
        RestoreFocus();
    }

    private void ExitMiniPlayer()
    {
        if (!miniPlayer) return;
        miniDragging = false;
        miniPlayer = false;
        MiniBar.IsVisible = false;

        var snap = miniSnapshot;
        miniSnapshot = null;

        MinWidth = 780;
        MinHeight = 410;

        if (snap is { } s)
        {
            Topmost = s.Topmost;
            TopMenu.Header = Topmost ? T("menu.disableAlwaysOnTop") : T("menu.alwaysOnTop");
            minimal = s.Minimal;
            Inspector.IsVisible = s.InspectorVisible;
            Width = Math.Max(MinWidth, s.Width);
            Height = Math.Max(MinHeight, s.Height);
            Position = s.Position;
            if (s.WindowState == WindowState.Maximized)
                WindowState = WindowState.Maximized;
        }
        else
        {
            Topmost = false;
            TopMenu.Header = T("menu.alwaysOnTop");
            minimal = false;
        }

        Header.IsVisible = !minimal;
        MiniPlayerMenu.Header = T("menu.miniPlayer");
        RefreshUpdateBanner();
        RefreshDiscordBanner();
        RefreshReadyCheckBanner();
        RefreshChatOverlay();
        UpdateSeriesDetailChrome();
        UpdateLibraryButtonVisibility();
        UpdateControlsVisibility();
        RestoreFocus();
    }

    private void UpdateMiniBarControls()
    {
        var enabled = loaded && (peer == null || ready);
        MiniPlayButton.IsEnabled = MiniTimeline.IsEnabled = enabled;
        MiniPlayGlyph.Data = PlayerIcon((peer == null ? player.IsPlaying : running) ? "PauseIcon" : "PlayIcon");
        MiniTimeline.DurationMs = Duration;
        MiniTimeline.DownloadFraction = DownloadProgress;
        MiniTimeline.SafeRanges = EveryoneHas();
        if (activeDrag != MiniTimeline)
            MiniTimeline.Value = Duration > 0 ? Math.Max(0, player.Time) * 1000d / Duration : 0;
    }

    private void UpdateMiniBarVisibility(Point point, long now)
    {
        var over = new Rect(Overlay.Bounds.Size).Contains(point);
        if (over && MiniBar.Bounds.Contains(point))
            miniControlsUntil = now + 2200;
        MiniBar.IsVisible = !player.IsPlaying || activeDrag == MiniTimeline || MiniBar.IsPointerOver || (over && now < miniControlsUntil);
    }
}
