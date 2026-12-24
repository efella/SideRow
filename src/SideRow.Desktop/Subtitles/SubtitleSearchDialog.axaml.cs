using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

public partial class SubtitleSearchDialog : Window
{
    private readonly AppPreferences _prefs;
    private readonly string? _movieHash;
    private readonly int? _season;
    private readonly int? _episode;
    private readonly string _downloadRoot;
    private readonly Func<bool> _canShareToRoom;
    private readonly Action<string, string> _onApply;
    private readonly Action _onOpenPreferences;
    private readonly Action<string> _onTranslate;
    private readonly OpenSubtitlesClient _client = new();
    private CancellationTokenSource? _activeCts;
    private bool _busy;

    public SubtitleSearchDialog() : this(new(), null, "", null, null, "", () => false, (_, _) => { }, () => { }, _ => { })
    {
    }

    internal SubtitleSearchDialog(
        AppPreferences prefs,
        string? movieHash,
        string initialQuery,
        int? season,
        int? episode,
        string downloadRoot,
        Func<bool> canShareToRoom,
        Action<string, string> onApply,
        Action onOpenPreferences,
        Action<string> onTranslate)
    {
        InitializeComponent();
        FlowDirection = Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);

        _prefs = prefs;
        _movieHash = movieHash;
        _season = season;
        _episode = episode;
        _downloadRoot = downloadRoot;
        _canShareToRoom = canShareToRoom;
        _onApply = onApply;
        _onOpenPreferences = onOpenPreferences;
        _onTranslate = onTranslate;

        QueryBox.Text = initialQuery ?? "";
        LanguagesBox.Text = string.Join(", ", OpenSubtitlesClient.ResolvePreferredLanguages(prefs.OpenSubtitlesLanguages, prefs.UiLanguage));
        if (!string.IsNullOrWhiteSpace(movieHash))
        {
            HashLabel.Text = Loc.Instance.Format("openSub.hashLabel", ("hash", movieHash));
            HashLabel.IsVisible = true;
        }

        var missingKey = string.IsNullOrWhiteSpace(prefs.OpenSubtitlesApiKey);
        SetupCard.IsVisible = missingKey;
        SearchButton.IsEnabled = !missingKey;
        if (missingKey)
            EmptyStateText.Text = "";
        else
            EmptyStateText.Text = Loc.Instance["openSub.readyHint"];
        EmptyStateText.IsVisible = !missingKey;

        SearchButton.Click += async (_, _) => await RunSearchAsync();
        OpenConsumersLinkButton.Click += (_, _) => OpenExternalUrl(OpenSubtitlesClient.ConsumersUrl);
        OpenPrefsButton.Click += (_, _) =>
        {
            Close();
            _onOpenPreferences();
        };
        CloseButton.Click += (_, _) => Close();
        Closing += (_, _) =>
        {
            _activeCts?.Cancel();
            _client.Dispose();
        };
    }

    private OpenSubtitlesConfig BuildConfig() => new(
        ApiKey: _prefs.OpenSubtitlesApiKey,
        Username: _prefs.OpenSubtitlesUsername,
        Password: _prefs.OpenSubtitlesPassword,
        Languages: LanguagesBox.Text ?? "",
        IncludeAi: _prefs.OpenSubtitlesIncludeAi);

    private async Task RunSearchAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_prefs.OpenSubtitlesApiKey)) return;
        var L = Loc.Instance;
        _busy = true;
        BusyBar.IsVisible = true;
        SearchButton.IsEnabled = false;
        FallbackNotice.IsVisible = false;
        StatusText.Text = L["openSub.searching"];
        ResultsPanel.Children.Clear();
        EmptyStateText.IsVisible = false;

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var cfg = BuildConfig();
            var langs = OpenSubtitlesClient.ResolvePreferredLanguages(LanguagesBox.Text, _prefs.UiLanguage);
            var response = await _client.SearchWithFallbackAsync(cfg, _movieHash, QueryBox.Text, langs, _season, _episode, cts.Token);

            if (response.UsedFallbackCascade)
            {
                FallbackNotice.Text = L.Format("openSub.fallbackNotice", ("lang", (response.FallbackLanguage ?? langs[0]).ToUpperInvariant()));
                FallbackNotice.IsVisible = true;
            }

            if (response.Results.Count == 0)
            {
                EmptyStateText.Text = L["openSub.noResults"];
                EmptyStateText.IsVisible = true;
                StatusText.Text = L["openSub.noResults"];
                return;
            }

            StatusText.Text = L.Format("openSub.resultCount", ("count", response.Results.Count));
            foreach (var item in response.Results)
                ResultsPanel.Children.Add(BuildResultRow(item));
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "";
        }
        catch (OpenSubtitlesException ex)
        {
            StatusText.Text = ex.ErrorKey != null ? L[ex.ErrorKey] : ex.Message;
            EmptyStateText.Text = StatusText.Text;
            EmptyStateText.IsVisible = true;
        }
        catch (Exception)
        {
            StatusText.Text = L["openSub.errorRequestFailed"];
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            BusyBar.IsVisible = false;
            SearchButton.IsEnabled = !string.IsNullOrWhiteSpace(_prefs.OpenSubtitlesApiKey);
        }
    }

    private Control BuildResultRow(OpenSubtitlesResult item)
    {
        var L = Loc.Instance;
        var card = new Border
        {
            Background = Brush.Parse("#252529"),
            BorderBrush = Brush.Parse(item.MoviehashMatch ? "#66E59A38" : "#34343B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12, 9)
        };

        var root = new StackPanel { Spacing = 6 };
        var top = new WrapPanel { Orientation = Orientation.Horizontal };

        top.Children.Add(Badge(item.Language.ToUpperInvariant(), "#2E3A4A", "#DCEAFF"));
        if (item.MoviehashMatch)
            top.Children.Add(Badge(L["openSub.badgeExact"], "#24382A", "#9EE6B2"));
        else if (item.FromDifferentReleaseFallback || !string.IsNullOrWhiteSpace(_movieHash))
            top.Children.Add(Badge(L["openSub.badgeDiffRelease"], "#3A2E1E", "#F0C88A"));
        if (item.AiTranslated)
            top.Children.Add(Badge("AI", "#35283C", "#E4BDF7"));
        if (item.MachineTranslated)
            top.Children.Add(Badge("MT", "#3B2828", "#F7BDBD"));
        if (item.HearingImpaired)
            top.Children.Add(Badge("HI", "#2D2D33", "#D0D4DC"));

        top.Children.Add(new TextBlock
        {
            Text = L.Format("openSub.downloadsCount", ("count", item.DownloadCount)),
            FontSize = 11,
            Foreground = Brush.Parse("#A4AAB4"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        });
        root.Children.Add(top);

        var title = string.IsNullOrWhiteSpace(item.Release) ? item.FileName : item.Release;
        root.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        var primaryBtn = ActionButton(L["openSub.loadPrimary"], primary: item.MoviehashMatch);
        var secondaryBtn = ActionButton(L["openSub.loadSecondary"], primary: false);
        var translateBtn = ActionButton(L["openSub.translateAction"], primary: false);
        primaryBtn.Click += async (_, _) => await DownloadAndApplyAsync(item, "primary");
        secondaryBtn.Click += async (_, _) => await DownloadAndApplyAsync(item, "secondary");
        translateBtn.Click += async (_, _) => await DownloadAndApplyAsync(item, "translate");
        actions.Children.Add(primaryBtn);
        actions.Children.Add(secondaryBtn);
        actions.Children.Add(translateBtn);

        if (_canShareToRoom())
        {
            var shareBtn = ActionButton(L["openSub.shareRoom"], primary: false);
            shareBtn.Click += async (_, _) => await DownloadAndApplyAsync(item, "share");
            actions.Children.Add(shareBtn);
        }

        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private static Border Badge(string text, string bg, string fg) => new()
    {
        Background = Brush.Parse(bg),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(6, 2),
        Margin = new Thickness(0, 0, 5, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse(fg)
        }
    };

    private static Button ActionButton(string label, bool primary)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(9, 4),
            FontSize = 11,
            Margin = new Thickness(0, 0, 6, 2)
        };
        if (primary) btn.Classes.Add("primary");
        return btn;
    }

    private async Task DownloadAndApplyAsync(OpenSubtitlesResult item, string mode)
    {
        if (_busy) return;
        var L = Loc.Instance;
        _busy = true;
        BusyBar.IsVisible = true;
        StatusText.Text = L["openSub.downloading"];

        using var cts = _activeCts = new CancellationTokenSource();
        try
        {
            var dl = await _client.DownloadSubtitleAsync(BuildConfig(), item, _downloadRoot, cts.Token);
            QuotaText.Text = L.Format("openSub.quotaRemaining", ("remaining", dl.RemainingDownloads));
            QuotaText.IsVisible = true;
            StatusText.Text = L.Format("openSub.downloadedFile", ("name", Path.GetFileName(dl.LocalPath)));

            if (mode == "translate")
                _onTranslate(dl.LocalPath);
            else
                _onApply(dl.LocalPath, mode);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "";
        }
        catch (OpenSubtitlesException ex)
        {
            StatusText.Text = ex.ErrorKey != null ? L[ex.ErrorKey] : ex.Message;
        }
        catch (Exception)
        {
            StatusText.Text = L["openSub.errorDownloadFailed"];
        }
        finally
        {
            _activeCts = null;
            _busy = false;
            BusyBar.IsVisible = false;
        }
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }
}
