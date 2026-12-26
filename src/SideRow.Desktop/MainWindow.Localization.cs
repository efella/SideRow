using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private void SetupLocalization()
    {
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => Loc.Instance.LanguageChanged -= OnLanguageChanged;
        ApplyFlowDirection();
        RefreshLocalizedUi();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (closed) return;
        ApplyFlowDirection();
        RefreshLocalizedUi();
    }

    private void ApplyFlowDirection()
    {
        var dir = Loc.Instance.FlowDirection;
        // The window itself is never mirrored. The video is drawn by the operating system, which does
        // not follow the mirroring: the video would cover the side panel and the overlay would open
        // beside it. The parts around the video are mirrored one by one instead.
        foreach (var part in new Control[] { Header, Banners, EmptyState, Inspector, Controls, Overlay })
            part.FlowDirection = dir;
        // Explicitly lock LTR for timelines, timecodes, volume/EQ controls, invite codes, Mbps values, and telemetry numeric column.
        InviteBox.FlowDirection = FlowDirection.LeftToRight;
        DirectCodeBox.FlowDirection = FlowDirection.LeftToRight;
        UploadCapCustom.FlowDirection = FlowDirection.LeftToRight;
        UploadCapBadge.FlowDirection = FlowDirection.LeftToRight;
        MiniTimeline.FlowDirection = FlowDirection.LeftToRight;
        MiniVolume.FlowDirection = FlowDirection.LeftToRight;
        SyncOffset.FlowDirection = FlowDirection.LeftToRight;
        SecondarySubOffset.FlowDirection = FlowDirection.LeftToRight;
        DualSubScaleSlider.FlowDirection = FlowDirection.LeftToRight;
        DualSubOpacitySlider.FlowDirection = FlowDirection.LeftToRight;
        Bar.Timeline.FlowDirection = FlowDirection.LeftToRight;
        Bar.ClockButton.FlowDirection = FlowDirection.LeftToRight;
        Bar.Volume.FlowDirection = FlowDirection.LeftToRight;
        Bar.VolumePercent.FlowDirection = FlowDirection.LeftToRight;
        Bar.RateText.FlowDirection = FlowDirection.LeftToRight;
        Hud.Timeline.FlowDirection = FlowDirection.LeftToRight;
        Hud.ClockButton.FlowDirection = FlowDirection.LeftToRight;
        Hud.Volume.FlowDirection = FlowDirection.LeftToRight;
        Hud.VolumePercent.FlowDirection = FlowDirection.LeftToRight;
        Hud.RateText.FlowDirection = FlowDirection.LeftToRight;
        Filters.EqBands.FlowDirection = FlowDirection.LeftToRight;
    }

    private void RefreshLocalizedUi()
    {
        var L = Loc.Instance;
        TopMenu.Header = Topmost ? L["menu.disableAlwaysOnTop"] : L["menu.alwaysOnTop"];
        MiniPlayerMenu.Header = miniPlayer ? L["menu.exitMiniPlayer"] : L["menu.miniPlayer"];
        MuteMenu.Header = Volume.Value == 0 ? L["menu.unmute"] : L["menu.mute"];
        PopulateQuickPings(OverlayQuickPings, closeOverlay: true);
        PopulateQuickPings(InspectorQuickPings, closeOverlay: false);
        RefreshUpdateBanner();
        UpdateReadyCheckUi();
        RefreshDiscordBanner();
        RefreshPlaylistUi();
        PopulateUploadCapCombo();
        RefreshDhtStatusText();
        RefreshSecurityControlsUi();
        if (peer == null)
        {
            PillText.Text = L["room.watchTogether"];
            RoomStatus.Text = L["room.privateRoom"];
        }
        SyncDualSubtitleControlsUi();
        OptionsLabel();
        if (TelemetryHud.IsVisible) RefreshTelemetryHud();
        if (members.Length > 0) RenderMembers();
        if (OperatingSystem.IsMacOS())
        {
            AlignmentHint.Text = DesktopKeys.Label(L["player.alignmentHint"]);
        }
    }
}
