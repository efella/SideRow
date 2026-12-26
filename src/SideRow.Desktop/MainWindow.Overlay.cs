using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace SideRow.Desktop;

public partial class MainWindow
{
    OverlayMotion feedbackMotion=null!, noticeMotion=null!, statusMotion=null!;
    string banner="";
    void Banner(string text)
    {
        if(banner==text) return;
        banner=text;
        if(text=="") statusMotion.Hide();
        else {StatusText.Text=text;statusMotion.Show();}
        UpdateControlsVisibility();
    }
    readonly HashSet<Avalonia.Input.Key> heldKeys = [];
    bool trackPopup;
    bool PopupOpen => MainMenu.IsOpen || trackPopup || chatInputOpen || Scope.IsDropDownOpen ||
        FirstEpisode.IsDropDownOpen || LastEpisode.IsDropDownOpen;

    static bool PlaybackBlocked(object? source, object? focus, bool popup) =>
        popup || WindowsFocus.Editing(source) || WindowsFocus.Editing(focus);
    void RestoreFocus()=>Avalonia.Threading.Dispatcher.UIThread.Post(()=>
    {
        if (closed || !loaded || browser.IsVisible || chatInputOpen) return;
        if (OperatingSystem.IsMacOS())
        {
            if (!PlayerActive || trackPopup || WindowsFocus.Editing(FocusManager?.GetFocusedElement())) return;
            // An owned transparent window can become Cocoa's key window even
            // when it has no focusable child. Only reclaim it from that window.
            if (!IsActive && OverlayWindow?.IsActive == true) Activate();
            if (IsActive) PlayerFocus.Focus();
            return;
        }
        WindowsFocus.Restore(this,OverlayWindow,PlayerFocus,player.Hwnd,MainMenu.IsOpen || trackPopup);
    });
    void ReleaseKey(object? sender,Avalonia.Input.KeyEventArgs e)
    {
        heldKeys.Remove(e.Key);
    }
    private bool wasPlaying;

    private void SetupOverlay()
    {
        // VideoView hosts this content in a separate native surface above VLC.
        // Some VideoView descendants route through the logical content root
        // without reaching the floating Window. Handled events short-circuit.
        DragDrop.SetAllowDrop(Overlay, true);
        Overlay.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        Overlay.AddHandler(DragDrop.DropEvent, OnDrop);
        Overlay.AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        Overlay.AddHandler(KeyUpEvent, ReleaseKey, RoutingStrategies.Tunnel, true);
        Overlay.AttachedToVisualTree += (_, _) => BindSurface(OverlayWindow);
        Overlay.DetachedFromVisualTree += (_, _) => BindSurface(null);
        BindSurface(OverlayWindow);
        feedbackMotion=new(Feedback);
        noticeMotion=new(OsdBox);
        statusMotion=new(StatusText);
        AddHandler(KeyUpEvent,ReleaseKey,RoutingStrategies.Tunnel,true);
        Deactivated += LeaveSurface;
        Overlay.PointerPressed+=(_,e)=>{if(e.Source==Overlay) { if(chatInputOpen) CloseChatInput(); else RestoreFocus(); }};
        Closed+=(_,_)=>{feedbackMotion.Reset();noticeMotion.Reset();statusMotion.Reset();};
    }

    private Window? boundSurface;

    private void LeaveSurface(object? sender, EventArgs e)
    {
        heldKeys.Clear();
        WakePointer();
    }

    private void BindSurface(Window? surface)
    {
        if (boundSurface == surface) return;
        if (boundSurface != null)
        {
            boundSurface.RemoveHandler(DragDrop.DragOverEvent, OnDragOver);
            boundSurface.RemoveHandler(DragDrop.DropEvent, OnDrop);
            boundSurface.RemoveHandler(KeyDownEvent, OnShortcut);
            boundSurface.RemoveHandler(KeyUpEvent, ReleaseKey);
            boundSurface.Deactivated -= LeaveSurface;
            LeaveSurface(null, EventArgs.Empty);
        }
        boundSurface = surface == this ? null : surface;
        if (boundSurface == null) return;
        DragDrop.SetAllowDrop(boundSurface, true);
        boundSurface.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        boundSurface.AddHandler(DragDrop.DropEvent, OnDrop);
        boundSurface.AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        boundSurface.AddHandler(KeyUpEvent, ReleaseKey, RoutingStrategies.Tunnel, true);
        boundSurface.Deactivated += LeaveSurface;
    }

    private void ShowAction(string action, string origin="", long position=0, bool playing=false,string actor="")
    {
        if (!loaded || closed) return;
        bool remote=actor!=""?actor!=selfId:origin!="" && origin!=Role;
        var who=members.FirstOrDefault(m=>m.PeerId==actor)?.Name??"Guest";
        var (icon,text)=action switch
        {
            "pause" => ("PauseIcon",remote ? $"{who} paused" : "You paused"),
            "play" => ("PlayIcon",remote ? $"{who} pressed play" : "Play"),
            "seek" => (position<player.Time ? "BackIcon" : "ForwardIcon",(remote?$"{who} sought to ":"")+Clock(position,Duration>=3600000)),
            "volume" => (position==0 ? "MutedIcon" : "VolumeIcon",$"{position}%"),
            "end" => ("StopIcon",IsSeries?"End of episode":"End of movie"),
            "hold" => ("PauseIcon","Buffering…"),
            "refill" when playing => ("PlayIcon","Resuming together"),
            "lost" => ("PauseIcon",Localization.Loc.Instance["player.connectionLost"]),
            "offline" => ("PauseIcon","Room closed · Rejoin to continue"),
            "waiting" => ("PauseIcon","Paused · Waiting for room"),
            "stall" => ("PauseIcon","Paused · Playback stalled"),
            _ => ("","")
        };
        if (icon=="") return;
        ActionIcon.Data=PlayerIcon(icon);
        ActionText.Text=text;
        ActionText.FontFamily=string.IsNullOrWhiteSpace(engineStyle.Font) ? FontFamily.Default : new FontFamily(engineStyle.Font);
        ActionText.FontSize=Math.Clamp(23d*style.Percent/100,18,36);
        ActionText.FontWeight=engineStyle.Bold ? FontWeight.Bold : FontWeight.Medium;
        ActionText.Foreground=new SolidColorBrush(Color.FromUInt32(0xff000000u | (uint)engineStyle.Color));
        feedbackMotion.Show(action is "pause" or "hold" or "lost" or "stall" ? 2500 : 1100);
    }
}
