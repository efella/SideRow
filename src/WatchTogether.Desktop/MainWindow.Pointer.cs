using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using System.Runtime.InteropServices;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private long topUntil, cursorUntil;
    private bool cursorHidden;
    private System.Drawing.Point lastCursor;

    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern nint LoadCursorW(nint instance, nint id);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(System.Drawing.Point point);

    private void SetupPointer()
    {
        hiddenCursor = new Cursor(StandardCursorType.None);
        // Fully transparent pixels of a layered HWND pass input through to VLC.
        // Keep the entire canvas hit-testable on the floating window.
        if (OperatingSystem.IsWindows()) Overlay.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Overlay.AddHandler(PointerMovedEvent, (_, e) =>
        {
            WakePointer();
            ShowTopBar(e.GetPosition(Overlay), TimelineSync.Now);
        }, RoutingStrategies.Tunnel, true);
        Overlay.PointerExited += (_, _) => WakePointer();
        MainMenu.Opened += (_, _) => WakePointer();
        var pointerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        pointerTimer.Tick += (_, _) => RefreshFullscreen();
        pointerTimer.Start();
        Closing += (_, _) => WakePointer();
        Closed += (_, _) =>
        {
            pointerTimer.Stop();
            BindSurface(null);
            hiddenCursor?.Dispose();
        };
    }

    private void WakePointer()
    {
        cursorUntil = TimelineSync.Now + 2700;
        controlsUntil = TimelineSync.Now + 3000;
        HidePointer(false);
    }

    private void HidePointer(bool hide)
    {
        if (cursorHidden == hide) return;
        cursorHidden = hide;
        Overlay.Cursor = hide ? hiddenCursor : null;
        // SetCursor changes just our input queue. Never decrement the global
        // visibility count. Avalonia maintains the shape on WM_SETCURSOR.
        if (OperatingSystem.IsWindows()) SetCursor(hide ? 0 : LoadCursorW(0, 32512));
    }

    private void ShowTopBar(Point point, long now)
    {
        if (!TopHud.IsVisible) return;
        var slide = (TranslateTransform)TopHud.RenderTransform!;
        var inside = point.X >= 0 && point.X < Overlay.Bounds.Width && point.Y >= 0;
        if (MainMenu.IsOpen || inside && point.Y <= (now < topUntil ? TopHud.Height : 16))
            topUntil = now + 500;
        var y = now < topUntil ? 0 : -TopHud.Height;
        if (TopHud.IsHitTestVisible != (y == 0)) TopHud.IsHitTestVisible = y == 0;
        slide.Y = y;
    }

    private void RefreshFullscreen()
    {
        if (closed || !loaded || browser.IsVisible || operations.Busy || !Video.IsEffectivelyVisible)
        {
            HidePointer(false);
            return;
        }
        var now = TimelineSync.Now;
        var moved = false;
        var canvas = false;
        Point point = new(-1, -1);
        if (OperatingSystem.IsMacOS())
        {
            moved = SyncMacOverlay();
            point = lastMacPointer ?? point;
            canvas = Overlay.IsPointerOver;
        }
        else if (OperatingSystem.IsWindows() && WindowsFocus.GetCursorPos(out var cursor))
        {
            WindowsFocus.Restore(this, OverlayWindow, PlayerFocus, player.Hwnd, PopupOpen, true);
            moved = cursor != lastCursor;
            lastCursor = cursor;
            point = Overlay.PointToClient(new PixelPoint(cursor.X, cursor.Y));
            canvas = WindowFromPoint(cursor) == OverlayWindow?.TryGetPlatformHandle()?.Handle;
        }
        if (moved) WakePointer();
        if (miniPlayer)
        {
            if (moved) miniControlsUntil = now + 2200;
            UpdateMiniBarVisibility(point, now);
        }
        else if (WindowState == WindowState.FullScreen)
        {
            ShowTopBar(point, now);
            if (!Inspector.IsVisible) UpdateFullscreenBar(point, moved, now);
        }
        if (!canvas || !PlayerActive || PopupOpen || !player.IsPlaying || activeDrag != null ||
            !new Rect(Overlay.Bounds.Size).Contains(point) || Overlay.InputHitTest(point) != Overlay)
        {
            cursorUntil = now + 2700;
            HidePointer(false);
        }
        else HidePointer(now >= cursorUntil);
    }
}
