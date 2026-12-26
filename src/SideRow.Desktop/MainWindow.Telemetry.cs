using SideRow.Desktop.Localization;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer telemetryTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private double activeCatchUpRate = 1.0;
    private string videoCodec = "";
    private string audioCodec = "";

    private void SetupTelemetry()
    {
        TelemetryMenu.Click += (_, _) => ToggleTelemetryHud();
        telemetryTimer.Tick += (_, _) => RefreshTelemetryHud();
        Closed += (_, _) => telemetryTimer.Stop();
    }

    private void ToggleTelemetryHud()
    {
        if (!loaded) return;
        TelemetryHud.IsVisible = !TelemetryHud.IsVisible;
        if (TelemetryHud.IsVisible)
        {
            RefreshTelemetryHud();
            if (!telemetryTimer.IsEnabled) telemetryTimer.Start();
        }
        else
        {
            telemetryTimer.Stop();
        }
    }

    private void HideTelemetryHud()
    {
        TelemetryHud.IsVisible = false;
        telemetryTimer.Stop();
    }

    private void RefreshTelemetryHud()
    {
        if (closed || !loaded || !TelemetryHud.IsVisible)
        {
            telemetryTimer.Stop();
            return;
        }

        var connected = InRoom;
        var transferActive = transfer.State is "moving" or "paused" or "checking";
        var transferPct = transfer.Total > 0 ? Math.Clamp(100.0 * transfer.Done / transfer.Total, 0, 100) : 0;
        var cropState = !string.IsNullOrEmpty(cropLabel) ? cropLabel : (!string.IsNullOrEmpty(crop) ? crop : "");

        var snapshot = new TelemetrySnapshot(
            Connected: connected,
            ConnectionPath: Reconnecting ? Localization.Loc.Instance["room.reconnecting"] : RouteName(route),
            PeerCount: Math.Max(1, members.Length),
            RttMs: clock.Ping,
            DriftMs: driftMs,
            CatchUpRate: activeCatchUpRate,
            ManualOffsetMs: offsetMs,
            TransferActive: transferActive,
            TransferPercent: transferPct,
            EarlyStartActive: preview != null && !previewComplete,
            EarlyBufferSeconds: bufferSeconds,
            EarlyRangeBlocked: preview?.Blocked == true,
            VideoCodec: videoCodec,
            AudioCodec: audioCodec,
            Width: videoWidth,
            Height: videoHeight,
            Fps: fps,
            AutoCropState: cropState,
            UploadLimitMbps: prefs.UploadLimitMbps);

        var rows = TelemetryHudFormatter.Format(snapshot);
        TelemetryRows.Children.Clear();
        TelemetryRows.RowDefinitions.Clear();
        for (var i = 0; i < rows.Length; i++)
        {
            TelemetryRows.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var labelText = Localization.Loc.Instance[rows[i].LabelKey];
            var label = new TextBlock
            {
                Text = labelText,
                Foreground = Brush.Parse("#B4BAC2"),
                FontSize = 11,
                Margin = new Avalonia.Thickness(0, 1, 14, 1)
            };
            var val = new TextBlock
            {
                Text = Loc.Instance.Mark(rows[i].Value),
                FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                FontSize = 11,
                Foreground = Brushes.WhiteSmoke,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Avalonia.Thickness(0, 1, 0, 1)
            };
            Grid.SetRow(label, i);
            Grid.SetColumn(label, 0);
            Grid.SetRow(val, i);
            Grid.SetColumn(val, 1);
            TelemetryRows.Children.Add(label);
            TelemetryRows.Children.Add(val);
        }
    }
}
