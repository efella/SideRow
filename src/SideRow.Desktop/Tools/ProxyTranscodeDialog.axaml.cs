using Avalonia.Controls;
using Avalonia.Threading;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

internal sealed record ProxyTranscodeDialogResult(string OutputPath, bool LoadAndShare);

public partial class ProxyTranscodeDialog : Window
{
    private readonly string _ffmpegPath;
    private readonly string _inputPath;
    private readonly long _durationMs;
    private CancellationTokenSource? _activeCts;
    private string? _completedPath;
    private bool _busy;

    public ProxyTranscodeDialog() : this("", "", 0) { }

    internal ProxyTranscodeDialog(string ffmpegPath, string inputPath, long durationMs)
    {
        InitializeComponent();
        FlowDirection = Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);

        _ffmpegPath = ffmpegPath;
        _inputPath = inputPath;
        _durationMs = durationMs;

        var L = Loc.Instance;
        SourceNameText.Text = string.IsNullOrEmpty(inputPath) ? "" : Path.GetFileName(inputPath);
        PresetCombo.ItemsSource = ProxyPreset.All.Select(p => L[p.LabelKey]).ToArray();
        PresetCombo.SelectedIndex = 1; // 720p Light (3 Mbps) default
        UpdateEstimate();

        PresetCombo.SelectionChanged += (_, _) => UpdateEstimate();
        StartButton.Click += async (_, _) => await RunTranscodeAsync();
        CancelButton.Click += (_, _) =>
        {
            if (_busy)
                _activeCts?.Cancel();
            else
                Close(null);
        };
        LoadAndShareButton.Click += (_, _) =>
        {
            if (_completedPath != null)
                Close(new ProxyTranscodeDialogResult(_completedPath, LoadAndShare: true));
        };
        Closing += (_, _) => _activeCts?.Cancel();
    }

    private ProxyPreset SelectedPreset =>
        ProxyPreset.All[Math.Clamp(PresetCombo.SelectedIndex, 0, ProxyPreset.All.Length - 1)];

    private void UpdateEstimate()
    {
        var est = ProxyTranscoder.EstimateOutputBytes(_durationMs, SelectedPreset);
        EstimatedSizeText.Text = est > 0 ? FormatBytes(est) : "—";
    }

    private async Task RunTranscodeAsync()
    {
        if (_busy || string.IsNullOrEmpty(_inputPath)) return;
        var L = Loc.Instance;
        var preset = SelectedPreset;

        _busy = true;
        _completedPath = null;
        DonePanel.IsVisible = false;
        ErrorText.IsVisible = false;
        ProgressPanel.IsVisible = true;
        StartButton.IsEnabled = false;
        PresetCombo.IsEnabled = false;
        CancelButton.Content = L["app.cancel"];
        EncodeProgressBar.Value = 0;
        ProgressText.Text = L["proxy.probingEncoder"];

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<ProxyTranscodeProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeCts != cts) return;
                    EncodeProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
                    var speedPart = string.IsNullOrWhiteSpace(p.SpeedText) ? "" : $" · {p.SpeedText}";
                    var sizePart = p.EstimatedTotalBytes > 0
                        ? $" · {FormatBytes(p.CurrentBytes)} / ~{FormatBytes(p.EstimatedTotalBytes)}"
                        : (p.CurrentBytes > 0 ? $" · {FormatBytes(p.CurrentBytes)}" : "");
                    var encPart = p.UsedSoftwareFallback ? $"{p.Encoder} (fallback)" : p.Encoder;
                    ProgressText.Text = $"{p.Percent:0.0}%{speedPart}{sizePart} · {encPart}";
                });
            });

            var result = await ProxyTranscoder.TranscodeAsync(
                _ffmpegPath,
                _inputPath,
                _durationMs,
                preset,
                progress,
                cts.Token);

            _completedPath = result.OutputPath;
            DoneText.Text = L.Format("proxy.doneSummary", ("size", FormatBytes(result.OutputBytes)), ("encoder", result.Encoder));
            DonePanel.IsVisible = true;
            ProgressPanel.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = L["proxy.cancelled"];
        }
        catch (Exception ex)
        {
            ErrorText.Text = Desktop.ErrorText.Describe(ex);
            ErrorText.IsVisible = true;
            ProgressPanel.IsVisible = false;
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            StartButton.IsEnabled = true;
            PresetCombo.IsEnabled = true;
            CancelButton.Content = L["app.close"];
        }
    }

    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.00} GiB",
        >= 1048576 => $"{bytes / 1048576d:0.0} MiB",
        >= 1024 => $"{bytes / 1024d:0.0} KiB",
        _ => $"{Math.Max(0, bytes)} B"
    };
}
