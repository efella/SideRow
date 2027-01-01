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
        NotifyDiscordPresence(force: true);
    }

    private void ApplyFlowDirection()
    {
        var dir = Loc.Instance.FlowDirection;
        LibraryFilterPanel.FlowDirection = dir;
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
        SyncOffset.FlowDirection = FlowDirection.LeftToRight;
        SecondarySubOffset.FlowDirection = FlowDirection.LeftToRight;
        DualSubScaleSlider.FlowDirection = FlowDirection.LeftToRight;
        DualSubOpacitySlider.FlowDirection = FlowDirection.LeftToRight;
        // Play, rewind and forward point along the timeline, which runs left to right in every language.
        foreach (var player in new Control[] { Bar, Hud, MiniBar }) player.FlowDirection = FlowDirection.LeftToRight;
        Filters.EqBands.FlowDirection = FlowDirection.LeftToRight;
    }

    private void RefreshLocalizedUi()
    {
        var L = Loc.Instance;
        TopMenu.Header = Topmost ? L["menu.disableAlwaysOnTop"] : L["menu.alwaysOnTop"];
        MiniPlayerMenu.Header = miniPlayer ? L["menu.exitMiniPlayer"] : L["menu.miniPlayer"];
        MuteMenu.Header = Volume.Value == 0 ? L["menu.unmute"] : L["menu.mute"];
        Filters.Localize();
        LocalizeEqualizer();
        LocalizeMenus();
        scopes = null;
        UpdateSeriesUi();
        FillLibraryFilters();
        if (LibraryView.IsVisible || SeriesDetailView.IsVisible) RefreshLibrary();
        RefreshFraming();
        PopulateReactionButtons();
        ShowTransfer(transfer);
        PopulateQuickPings(OverlayQuickPings, closeOverlay: true);
        PopulateQuickPings(InspectorQuickPings, closeOverlay: false);
        RefreshUpdateBanner();
        UpdateReadyCheckUi();
        RefreshDiscordBanner();
        ShowConfirmation(false);
        RefreshWaitingSite();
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
            LabelMacShortcuts();
    }
}
