using Avalonia.Controls;
using Avalonia.Threading;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class SubtitleTranslateDialog : Window
{
    private sealed record LangChoice(string Label, string Code)
    {
        public override string ToString() => Label;
    }

    private readonly string _sourcePath;
    private readonly AppPreferences _prefs;
    private readonly string _outputDirectory;
    private readonly Func<bool> _canShareToRoom;
    private readonly Action<string, string> _onApply;
    private readonly Action _onOpenPreferences;
    private CancellationTokenSource? _activeCts;
    private string? _outputPath;
    private bool _busy;

    public SubtitleTranslateDialog() : this("", new(), "", () => false, (_, _) => { }, () => { })
    {
    }

    internal SubtitleTranslateDialog(
        string sourcePath,
        AppPreferences prefs,
        string outputDirectory,
        Func<bool> canShareToRoom,
        Action<string, string> onApply,
        Action onOpenPreferences)
    {
        InitializeComponent();
        FlowDirection = Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);

        _sourcePath = sourcePath;
        _prefs = prefs;
        _outputDirectory = outputDirectory;
        _canShareToRoom = canShareToRoom;
        _onApply = onApply;
        _onOpenPreferences = onOpenPreferences;

        var L = Loc.Instance;
        SourceFileText.Text = Path.GetFileName(sourcePath);

        var choices = Loc.Instance.AvailableLocales
            .Select(loc => new LangChoice(loc.DisplayLabel, loc.Code))
            .ToArray();
        TargetLangCombo.ItemsSource = choices;
        var defaultLang = Loc.Instance.CurrentLanguage;
        TargetLangCombo.SelectedItem = choices.FirstOrDefault(c => c.Code == defaultLang) ?? choices[0];

        var cfg = SubtitleTranslationConfig.FromPreferences(prefs);
        var configured = cfg.Provider != TranslationProvider.None &&
            (cfg.Provider != TranslationProvider.DeepL || !string.IsNullOrWhiteSpace(cfg.DeepLApiKey));

        SetupNotice.IsVisible = !configured;
        StartButton.IsEnabled = configured;
        ProviderSummary.Text = cfg.Provider switch
        {
            TranslationProvider.DeepL => cfg.DeepLApiKey.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
                ? "DeepL API (Free)"
                : "DeepL API",
            TranslationProvider.OpenAiCompatible => $"{cfg.OpenAiModel} · {cfg.OpenAiBaseUrl}",
            _ => L["translate.providerNone"]
        };

        OpenPrefsButton.Click += (_, _) =>
        {
            Close();
            _onOpenPreferences();
        };
        StartButton.Click += async (_, _) => await RunTranslationAsync();
        CancelButton.Click += (_, _) =>
        {
            if (_busy)
                _activeCts?.Cancel();
            else
                Close();
        };
        Closing += (_, _) => _activeCts?.Cancel();

        ApplyPrimaryButton.Click += (_, _) => { if (_outputPath != null) _onApply(_outputPath, "primary"); Close(); };
        ApplySecondaryButton.Click += (_, _) => { if (_outputPath != null) _onApply(_outputPath, "secondary"); Close(); };
        ShareButton.Click += (_, _) => { if (_outputPath != null) _onApply(_outputPath, "share"); Close(); };
    }

    private async Task RunTranslationAsync()
    {
        if (_busy) return;
        var L = Loc.Instance;
        var target = (TargetLangCombo.SelectedItem as LangChoice)?.Code ?? "en";
        var cfg = SubtitleTranslationConfig.FromPreferences(_prefs);

        _busy = true;
        _outputPath = null;
        DonePanel.IsVisible = false;
        ErrorText.IsVisible = false;
        ProgressPanel.IsVisible = true;
        StartButton.IsEnabled = false;
        TargetLangCombo.IsEnabled = false;
        CancelButton.Content = L["app.cancel"];
        TranslateProgressBar.Value = 0;

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<SubtitleTranslationProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeCts != cts) return;
                    var pct = p.TotalBatches > 0 ? p.BatchIndex * 100d / p.TotalBatches : 0;
                    TranslateProgressBar.Value = Math.Clamp(pct, 0, 100);
                    ProgressText.Text = L.Format("translate.batchProgress", ("current", p.BatchIndex), ("total", p.TotalBatches));
                });
            });

            var result = await SubtitleTranslator.TranslateFileAsync(
                _sourcePath,
                target,
                cfg,
                _outputDirectory,
                progress,
                cts.Token,
                fallbackCodePage: _prefs.Encoding);

            _outputPath = result.OutputPath;
            DoneText.Text = result.FallbackCueCount > 0
                ? L.Format("translate.doneWithFallbacks", ("name", Path.GetFileName(result.OutputPath)), ("count", result.FallbackCueCount))
                : L.Format("translate.doneClean", ("name", Path.GetFileName(result.OutputPath)));
            ShareButton.IsVisible = _canShareToRoom();
            DonePanel.IsVisible = true;
            ProgressPanel.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = L["translate.cancelled"];
        }
        catch (SubtitleTranslationException ex)
        {
            ErrorText.Text = ex.ErrorKey != null ? L[ex.ErrorKey] : ex.Message;
            ErrorText.IsVisible = true;
            ProgressPanel.IsVisible = false;
        }
        catch (Exception)
        {
            ErrorText.Text = L["translate.errorFailed"];
            ErrorText.IsVisible = true;
            ProgressPanel.IsVisible = false;
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            StartButton.IsEnabled = true;
            TargetLangCombo.IsEnabled = true;
            CancelButton.Content = L["app.close"];
        }
    }
}
