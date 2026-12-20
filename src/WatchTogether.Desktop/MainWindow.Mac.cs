using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<MenuItem, NativeMenu> trackMenus = [];
    private Cursor? hiddenCursor;

    // LibVLCSharp owns the overlay window. Follow its visual root instead of
    // caching the private _floatingContent field across media changes.
    private Window? OverlayWindow => TopLevel.GetTopLevel(Overlay) as Window;
    private bool PlayerActive => (IsActive || OverlayWindow?.IsActive == true) &&
        IsEffectivelyEnabled && WindowState != WindowState.Minimized &&
        !OwnedWindows.Any(w => w.IsVisible && w != OverlayWindow);

    private Point? lastMacPointer;
    private long orderOverlayAt;

    private void MacPointerMoved()
    {
        controlsUntil = TimelineSync.Now + 3000;
        Overlay.Cursor = null;
        if (WindowState == WindowState.FullScreen && !Inspector.IsVisible && !browser.IsVisible)
            FloatingBar.IsVisible = true;
    }

    private void SyncMacOverlay()
    {
        if (!loaded || !Video.IsEffectivelyVisible || WindowState == WindowState.Minimized ||
            OverlayWindow is not { IsVisible: true } surface) return;
        var now = TimelineSync.Now;
        var reorder = orderOverlayAt != 0 && now >= orderOverlayAt && PlayerActive;
        var point = CocoaOverlay.Sync(this, surface, player.NsObject, reorder);
        if (point == null) return;
        if (reorder) orderOverlayAt = 0;
        // NSView can consume movement without an Avalonia PointerMoved event.
        if (PlayerActive && point != lastMacPointer && new Rect(Overlay.Bounds.Size).Contains(point.Value))
            MacPointerMoved();
        lastMacPointer = point;
    }

    private void UpdateMacCursor()
    {
        var hide = loaded && PlayerActive && Overlay.IsPointerOver && !FloatingBar.IsPointerOver &&
            !browser.IsVisible && !drawerOpen && !trackPopup && activeDrag == null &&
            player.IsPlaying && TimelineSync.Now >= controlsUntil;
        Overlay.Cursor = hide ? hiddenCursor : null;
    }

    private void SetupMacWindow()
    {
        SystemDecorations = SystemDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.PreferSystemChrome;
        ExtendClientAreaTitleBarHeightHint = Header.Height;
        Header.Padding = new Thickness(76, 0, 8, 0);
        MainMenu.IsVisible = MinWindow.IsVisible = MaxWindow.IsVisible = CloseWindow.IsVisible = false;
        foreach (var button in new[] { Gear, WelcomeButton, LibraryButton })
            if (ToolTip.GetTip(button) is string tip) ToolTip.SetTip(button, DesktopKeys.Label(tip));
        AlignmentHint.Text = DesktopKeys.Label(AlignmentHint.Text ?? "");

        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            var old = e.GetOldValue<WindowState>();
            orderOverlayAt = TimelineSync.Now + 900;
            lastMacPointer = null;
            if (WindowState == WindowState.FullScreen)
            {
                previous = old == WindowState.Maximized ? old : WindowState.Normal;
                ApplyFullscreen(true);
            }
            else if (old == WindowState.FullScreen) ApplyFullscreen(false);
            if (WindowState == WindowState.Minimized)
            {
                Overlay.Cursor = null;
                OverlayWindow?.Hide();
            }
            else if (old == WindowState.Minimized && Video.IsVisible && OverlayWindow is { IsVisible: false } surface)
                surface.Show(this);
        };
        Activated += (_, _) => RestoreFocus();
        Overlay.AttachedToVisualTree += (_, _) =>
        {
            if (OverlayWindow is not { } surface || surface == this) return;
            CocoaOverlay.Prepare(surface);
            surface.ShowActivated = false;
            surface.Activated -= OverlayActivated;
            surface.Activated += OverlayActivated;
            surface.Deactivated -= OverlayDeactivated;
            surface.Deactivated += OverlayDeactivated;
            if (surface.IsActive) RestoreFocus();
        };
        Overlay.AddHandler(PointerMovedEvent, (_, _) => MacPointerMoved(), RoutingStrategies.Tunnel, true);
        Video.SizeChanged += (_, _) => orderOverlayAt = TimelineSync.Now + 900;
        Overlay.PointerExited += (_, _) => Overlay.Cursor = null;
        hiddenCursor = new Cursor(StandardCursorType.None);
        Closed += (_, _) => hiddenCursor.Dispose();

        // Cocoa has already exported this menu. Preserve Services and Hide and
        // edit the live collection instead of replacing the attached property.
        var app = Application.Current!;
        var applicationMenu = NativeMenu.GetMenu(app) ?? new NativeMenu();
        if (applicationMenu.Items.FirstOrDefault() is NativeMenuItem { Header: "About Avalonia" })
            applicationMenu.Items.RemoveAt(0);
        applicationMenu.Items.Insert(0, MacItem(PreferencesMenu, "Settings…"));
        var quit = applicationMenu.Items.OfType<NativeMenuItem>().FirstOrDefault(i =>
            i.Gesture is { Key: Key.Q, KeyModifiers: KeyModifiers.Meta });
        if (quit != null) quit.Header = "Quit Watch Together";
        NativeMenu.SetMenu(app, applicationMenu);
        var menu = new NativeMenu();
        CopyMenu(MainMenu, menu);
        NativeMenu.SetMenu(this, menu);
    }

    private void OverlayActivated(object? sender, EventArgs e) => RestoreFocus();
    private void OverlayDeactivated(object? sender, EventArgs e) => spaceDown = false;

    private void CopyMenu(ItemsControl source, NativeMenu menu)
    {
        foreach (var child in source.Items)
        {
            if (child == PreferencesMenu || child == QuitMenu) continue;
            if (child is Separator) menu.Add(new NativeMenuItemSeparator());
            if (child is MenuItem item) menu.Add(MacItem(item));
        }
        if (menu.Items.LastOrDefault() is NativeMenuItemSeparator) menu.Items.RemoveAt(menu.Items.Count - 1);
    }

    private NativeMenuItem MacItem(MenuItem source, string? title = null)
    {
        var native = new NativeMenuItem();
        var key = source.InputGesture;
        // Unmodified keys must reach text fields and the player tunnel first.
        var hint = "";
        if (source == FullMenu) native.Gesture = new KeyGesture(Key.F, DesktopKeys.MacFullscreen);
        else if (key != null && key.KeyModifiers.HasFlag(KeyModifiers.Control))
            native.Gesture = new KeyGesture(key.Key, (key.KeyModifiers & ~KeyModifiers.Control) |
                (source == TrackEditorMenu || source == CompactMenu ? DesktopKeys.Interface : DesktopKeys.Primary));
        else if (key != null) hint = "    " + DesktopKeys.Label(key.ToString());

        void Sync()
        {
            var label = source.Header?.ToString() ?? "";
            native.Header = title ?? (source.Tag is Track ? label : label.Replace("_", "")) + hint;
            native.IsEnabled = source.IsEnabled;
            native.IsChecked = source.IsChecked;
            native.ToggleType = (NativeMenuItemToggleType)source.ToggleType;
        }
        Sync();
        source.PropertyChanged += (_, e) =>
        {
            if (e.Property == MenuItem.HeaderProperty || e.Property == IsEnabledProperty ||
                e.Property == MenuItem.IsCheckedProperty) Sync();
        };
        if (source.ItemCount > 0 || source == AudioTracks || source == SubTracks)
        {
            native.Menu = new NativeMenu();
            CopyMenu(source, native.Menu);
            if (source == AudioTracks || source == SubTracks)
                trackMenus[source] = native.Menu;
        }
        else native.Click += (_, _) =>
        {
            if (!closed && IsEffectivelyEnabled && source.IsEffectivelyEnabled)
            {
                if (source.ToggleType == MenuItemToggleType.Radio) source.IsChecked = true;
                source.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
        };
        return native;
    }
}
