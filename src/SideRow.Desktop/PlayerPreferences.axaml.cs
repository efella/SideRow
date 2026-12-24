using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace SideRow.Desktop;

public partial class PlayerPreferences : Window
{
    private sealed record Choice<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private UpdateRelease? availableUpdate;
    private static readonly SubtitleStyle Defaults = new();
    private static readonly Choice<int>[] Sizes =
    [
        new("50% · Tiny", 50), new("65% · Extra Small", 65), new("75% · Small", 75), new("85% · Compact", 85),
        new("100% · Normal", 100), new("120% · Large", 120), new("140% · Larger", 140), new("165% · Huge", 165),
        new("Custom", 0),
    ];
    private static readonly Choice<int>[] Colors =
    [
        new("White", 0xFFFFFF), new("Yellow", 0xFFFF00), new("Light cyan", 0xCCFFFF),
        new("Light green", 0xCCFFCC), new("Light pink", 0xFFCCDD),
    ];
    private static readonly Choice<int>[] Outlines =
    [
        new("None", 0), new("Thin", 2), new("Medium", 4), new("Thick", 6),
    ];
    private static readonly Choice<int>[] Encodings =
    [
        new("Automatic", 0), new("Windows Turkish (1254)", 1254),
        new("Windows Western European (1252)", 1252),
    ];
    private static readonly Choice<DiscordPresenceMode>[] DiscordModes =
    [
        new("Off", DiscordPresenceMode.Off),
        new("Activity only (hide title)", DiscordPresenceMode.ActivityOnly),
        new("Full (show title and episode)", DiscordPresenceMode.Full),
    ];

    private readonly AppPreferences _current;
    private readonly Choice<string>[] _fonts;
    private readonly Func<string> _summary;
    private readonly Func<Window, bool, Task<string>> _cleanup;
    private int _percent = 100;
    private bool _saved;

    public PlayerPreferences() : this(new(), () => "", (_, _) => Task.FromResult(""), false)
    {
    }

    internal PlayerPreferences(AppPreferences current, Func<string> summary,
        Func<Window, bool, Task<string>> cleanup, bool series,
        Action<UpdateRelease>? onUpdateFound = null,
        Action<UpdateRelease>? onInstallUpdate = null)
    {
        InitializeComponent();
        FlowDirection = Localization.Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);
        if (OperatingSystem.IsMacOS() && CleanupChoice.Items[1] is ComboBoxItem trash) trash.Content = Localization.Loc.Instance["prefs.cleanupTrash"];
        _current = current;
        _summary = summary;
        _cleanup = cleanup;
        Closed += (_, _) =>
        {
            if (!_saved)
                Localization.Loc.Instance.SetLanguage(_current.UiLanguage);
        };

        var languageItems = new List<Choice<string>> { new(Localization.Loc.Instance["app.systemDefault"], Localization.Loc.SystemCode) };
        foreach (var locale in Localization.Loc.Instance.AvailableLocales)
            languageItems.Add(new(locale.DisplayLabel, locale.Code));
        UiLanguageChoice.ItemsSource = languageItems;
        var currentLang = Localization.Loc.NormalizeConfiguredCode(current.UiLanguage);
        UiLanguageChoice.SelectedItem = languageItems.FirstOrDefault(c => c.Value == currentLang) ?? languageItems[0];
        UiLanguageChoice.SelectionChanged += (_, _) =>
        {
            if (UiLanguageChoice.SelectedItem is Choice<string> picked)
            {
                Localization.Loc.Instance.SetLanguage(picked.Value);
                FlowDirection = Localization.Loc.Instance.FlowDirection;
                UpdateVersion.Text = Localization.Loc.Instance.Format("prefs.updatesHeader", ("version", UpdateChecker.CurrentVersion));
                PopulateUploadCapPresets();
                RefreshProxyCacheSummary();
                if (StorePackage.IsPackaged)
                    UpdateStatus.Text = Localization.Loc.Instance["updater.storeManaged"];
            }
        };

        var fonts = FontManager.Current.SystemFonts.Select(font => font.Name);
        if (!string.IsNullOrEmpty(current.Style.Font))
            fonts = fonts.Append(current.Style.Font);
        _fonts = fonts.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .Select(name => new Choice<string>(name, name))
            .Prepend(new Choice<string>("System default", ""))
            .ToArray();

        FontChoice.ItemsSource = _fonts;
        SizeChoice.ItemsSource = Sizes;
        ColorChoice.ItemsSource = Colors;
        OutlineChoice.ItemsSource = Outlines;
        EncodingChoice.ItemsSource = Encodings;
        SizeChoice.SelectionChanged += (_, _) =>
        {
            if (SizeChoice.SelectedItem is Choice<int> { Value: > 0 } selected)
                SetSize(selected.Value);
        };
        SizeReadout.Scrub += steps => SetSize(_percent + steps * 5);
        SizeReadout.ResetRequested += () => SetSize(Defaults.Percent);
        SizeReadout.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right)
            {
                SetSize(_percent + (e.Key == Key.Left ? -5 : 5));
                e.Handled = true;
            }
        };

        LoadStyle(current.Style);
        AudioChoice.Text = string.Join(", ", current.Audio);
        SubtitleChoice.Text = string.Join(", ", current.Subtitles);
        EncodingChoice.SelectedItem = FindChoice(Encodings, current.Encoding, 0);
        NightChoice.IsChecked = current.Night;
        AutoCropChoice.IsChecked = current.AutoCropBlackBars;
        RememberChoice.IsChecked = current.Remember;
        UpdateVersion.Text = Localization.Loc.Instance.Format("prefs.updatesHeader", ("version", UpdateChecker.CurrentVersion));
        if (StorePackage.IsPackaged)
        {
            CheckUpdates.IsVisible = false;
            AutomaticUpdates.IsVisible = false;
            GetUpdate.IsVisible = false;
            UpdateStatus.Text = Localization.Loc.Instance["updater.storeManaged"];
        }
        else
        {
            AutomaticUpdates.IsChecked = current.CheckForUpdatesOnStartup;
            CheckUpdates.Click += async (_, _) =>
            {
                CheckUpdates.IsEnabled = GetUpdate.IsVisible = false;
                UpdateStatus.Text = "Checking…";
                try
                {
                    availableUpdate = await UpdateChecker.CheckAsync();
                    UpdateStatus.Text = availableUpdate == null
                        ? $"You're up to date (v{UpdateChecker.CurrentVersion})"
                        : $"Update available: v{availableUpdate.Version}";
                    if (availableUpdate != null)
                    {
                        onUpdateFound?.Invoke(availableUpdate);
                        var canAuto = UpdateInstaller.ResolvePlan(availableUpdate).CanAutoUpdate;
                        GetUpdate.Content = canAuto ? "Update now" : "Open release";
                        GetUpdate.IsVisible = true;
                    }
                    else
                    {
                        GetUpdate.IsVisible = false;
                    }
                }
                catch (Exception) { UpdateStatus.Text = "Couldn't check right now"; }
                finally { CheckUpdates.IsEnabled = true; }
            };
            GetUpdate.Click += async (_, _) =>
            {
                if (availableUpdate == null) return;
                var release = availableUpdate;
                if (UpdateInstaller.ResolvePlan(release).CanAutoUpdate && onInstallUpdate != null)
                {
                    Close(null);
                    onInstallUpdate(release);
                    return;
                }
                if (!await UpdateChecker.DownloadAsync(this, release))
                    UpdateStatus.Text = "Couldn't open the release page";
            };
        }
        EmbedChoice.IsChecked=current.EmbedBeforeSend;
        ReplaceChoice.IsChecked=current.ReplaceMerged;
        ContainerChoice.SelectedIndex=current.ContainerRule is 1 or 2?current.ContainerRule:0;
        CleanupChoice.SelectedIndex=current.SubtitleCleanup is 1 or 2?current.SubtitleCleanup:0;
        IncludeChoice.IsChecked = current.IncludeSubs;
        PreferredChoice.IsChecked = current.PreferredOnly;
        EarlyChoice.IsChecked = current.Early;
        AutoRelayChoice.IsChecked = current.AutoAllowRelayTransfers;
        PopulateUploadCapPresets();
        var capMbps = UploadCapPresets.ClampMbps(current.UploadLimitMbps);
        var capPresetIndex = UploadCapPresets.PresetIndex(capMbps);
        UploadCapPresetChoice.SelectedIndex = capPresetIndex;
        UploadCapCustomChoice.Value = capMbps > 0 ? capMbps : UploadCapPresets.VoiceSafe;
        UploadCapCustomRowChoice.IsVisible = capPresetIndex == 4;
        UploadCapPresetChoice.SelectionChanged += (_, _) =>
        {
            UploadCapCustomRowChoice.IsVisible = UploadCapPresetChoice.SelectedIndex == 4;
        };
        LimitChoice.Value = Math.Clamp(current.Limit, LimitChoice.Minimum, LimitChoice.Maximum);
        ThresholdChoice.Value = Math.Clamp(current.Threshold, 1, 100);
        FolderChoice.Text = current.Folder;
        FolderChoice.TextChanged += (_, _) => UpdateFolderPreview();
        UpdateFolderPreview();
        NameChoice.Text=current.DisplayName;
        CapacityChoice.Value=Math.Clamp(current.Capacity,2,16);
        StreamsChoice.Value=Math.Clamp(current.UploadStreams,1,15);
        ControlChoice.IsChecked=current.HostOnly;
        KnockToJoinChoice.IsChecked = current.DefaultKnockToJoin;
        TimelineOnlyChoice.IsChecked = current.DefaultTimelineOnly;
        RoomChatOverlayChoice.IsChecked = current.ShowRoomChatOverlay;
        FloatingReactionsChoice.IsChecked = current.ShowFloatingReactions;
        PrefetchNextChoice.IsChecked = current.PrefetchNextQueueItem;
        DiscordPresenceChoice.ItemsSource = DiscordModes;
        var initialDiscordMode = Enum.IsDefined(current.DiscordPresence) ? current.DiscordPresence : DiscordPresenceMode.ActivityOnly;
        DiscordPresenceChoice.SelectedItem = DiscordModes.First(c => c.Value == initialDiscordMode);
        DiscordInvitesChoice.IsChecked = current.DiscordAllowInvites;
        DiscordInvitesChoice.IsEnabled = initialDiscordMode != DiscordPresenceMode.Off;
        DiscordPresenceChoice.SelectionChanged += (_, _) =>
        {
            var mode = (DiscordPresenceChoice.SelectedItem as Choice<DiscordPresenceMode>)?.Value ?? DiscordPresenceMode.ActivityOnly;
            DiscordInvitesChoice.IsEnabled = mode != DiscordPresenceMode.Off;
        };
        HostPortChoice.Value = NetworkConfig.IsValidHostPort(current.HostUdpPort) ? current.HostUdpPort : 0;
        PortMappingChoice.IsChecked = current.EnablePortMapping;
        RelayChoice.Text = current.Relay;
        UpNextChoice.IsChecked = current.UpNext;
        FollowChoice.IsChecked = current.AutoFollow;
        LongChoice.Value = Math.Clamp(current.LongSeconds, 0, (int)LongChoice.Maximum);
        ShortChoice.Value = Math.Clamp(current.ShortSeconds, 0, (int)ShortChoice.Maximum);
        SeriesTab.IsVisible = series;
        if (series)
            RemoveWatched.Content = "Remove watched episodes…";
        SetupSubtitlesTab(current);
        RefreshStorageSummary();
        RefreshProxyCacheSummary();
    }

    internal void SelectSubtitlesTab() => Sections.SelectedItem = SubtitlesTab;

    private void SetupSubtitlesTab(AppPreferences current)
    {
        var L = Localization.Loc.Instance;
        DualSubPosPrefChoice.ItemsSource = new[]
        {
            L["dualSub.positionTop"],
            L["dualSub.positionAbovePrimary"]
        };
        DualSubPosPrefChoice.SelectedIndex =
            string.Equals(current.DualSubPosition, "AbovePrimary", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        DualSubScalePrefChoice.Value = Math.Clamp(current.DualSubFontScale <= 0 ? 100 : current.DualSubFontScale, 60, 200);
        DualSubOpacityPrefChoice.Value = Math.Clamp(current.DualSubOpacity, 0, 255);

        OpenSubApiKeyChoice.Text = current.OpenSubtitlesApiKey;
        OpenSubUsernameChoice.Text = current.OpenSubtitlesUsername;
        OpenSubPasswordChoice.Text = current.OpenSubtitlesPassword;
        OpenSubLangsChoice.Text = current.OpenSubtitlesLanguages;
        OpenSubIncludeAiChoice.IsChecked = current.OpenSubtitlesIncludeAi;
        OpenSubConsumersButton.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(OpenSubtitlesClient.ConsumersUrl)
                { UseShellExecute = true });
            }
            catch { }
        };

        TranslateProviderChoice.ItemsSource = new[]
        {
            L["translate.providerNone"],
            "DeepL API",
            L["translate.providerOpenAi"]
        };
        TranslateProviderChoice.SelectedIndex = current.SubtitleTranslationProvider?.Trim().ToLowerInvariant() switch
        {
            "deepl" => 1,
            "openai" => 2,
            _ => 0
        };
        DeepLApiKeyChoice.Text = current.DeepLApiKey;
        OpenAiBaseUrlChoice.Text = string.IsNullOrWhiteSpace(current.OpenAiBaseUrl) ? "http://localhost:11434/v1" : current.OpenAiBaseUrl;
        OpenAiApiKeyChoice.Text = current.OpenAiApiKey;
        OpenAiModelChoice.Text = string.IsNullOrWhiteSpace(current.OpenAiModel) ? "llama3.1" : current.OpenAiModel;

        void UpdateProviderPanels()
        {
            DeepLSettingsPanel.IsVisible = TranslateProviderChoice.SelectedIndex == 1;
            OpenAiSettingsPanel.IsVisible = TranslateProviderChoice.SelectedIndex == 2;
        }
        UpdateProviderPanels();
        TranslateProviderChoice.SelectionChanged += (_, _) => UpdateProviderPanels();

        ClearProxyCacheButton.Click += (_, _) =>
        {
            var removed = ProxyTranscoder.ClearCache();
            ProxyCacheStatus.Text = Localization.Loc.Instance.Format("proxy.cacheCleared", ("count", removed));
            RefreshProxyCacheSummary();
        };
    }

    private void RefreshProxyCacheSummary()
    {
        var stats = ProxyTranscoder.GetCacheStats();
        ProxyCacheSummary.Text = Localization.Loc.Instance.Format(
            "proxy.cacheSummary",
            ("count", stats.FileCount),
            ("size", ProxyTranscodeDialog.FormatBytes(stats.TotalBytes)));
        ClearProxyCacheButton.IsEnabled = stats.FileCount > 0;
    }

    internal void ConfigureTools(Task<ToolPair?> discovery,bool select)
    {
        if(select) Sections.SelectedItem=ToolsTab;
        ToolOptions.Configure(this,discovery,_current.ToolFolder);
    }

    private void PopulateUploadCapPresets()
    {
        var L = Localization.Loc.Instance;
        var prevIdx = UploadCapPresetChoice.SelectedIndex;
        UploadCapPresetChoice.ItemsSource = new[]
        {
            L["transfer.capUnlimited"],
            L["transfer.capVoiceSafe"],
            L["transfer.capMedium"],
            L["transfer.capLow"],
            L["transfer.capCustom"],
        };
        if (prevIdx >= 0 && prevIdx < 5)
            UploadCapPresetChoice.SelectedIndex = prevIdx;
    }

    private void SetSize(int value)
    {
        _percent = Math.Clamp((int)(Math.Round(value / 5d) * 5), 50, 200);
        SizeChoice.SelectedItem = Sizes.FirstOrDefault(choice => choice.Value == _percent) ?? Sizes[^1];
        SizeReadout.Text = $"{_percent}%";
    }

    private void LoadStyle(SubtitleStyle style)
    {
        FontChoice.SelectedItem = _fonts.FirstOrDefault(choice =>
            string.Equals(choice.Value, style.Font, StringComparison.OrdinalIgnoreCase)) ?? _fonts[0];
        SetSize(style.Percent);
        ColorChoice.SelectedItem = FindChoice(Colors, style.Color, Defaults.Color);
        OutlineChoice.SelectedItem = FindChoice(Outlines, style.Outline, Defaults.Outline);
        BoldChoice.IsChecked = style.Bold;
        OpacityChoice.Value = Math.Clamp(style.BackgroundOpacity, 0, 255);
        MarginChoice.Value = Math.Clamp(style.Margin, 0, 200);
    }

    private static Choice<int> FindChoice(Choice<int>[] choices, int value, int fallback) =>
        choices.FirstOrDefault(choice => choice.Value == value) ??
        choices.First(choice => choice.Value == fallback);

    private static string[] LanguageCodes(string? input) => Regex.Split(input ?? "", @"\s*(?:[,;>→]|->)\s*")
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(Sidecar.LanguageCode)
        .Distinct()
        .ToArray();

    private async void Browse(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "Choose a download folder",
                AllowMultiple = false,
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                FolderChoice.Text = path;
                ErrorNotice.Text = "";
            }
        }
        catch (Exception)
        {
            ErrorNotice.Text = "Unable to choose this folder. Try another location.";
        }
    }

    private void ClearFolder(object? sender, RoutedEventArgs e)
    {
        FolderChoice.Text = "";
        ErrorNotice.Text = "";
    }

    private void UpdateFolderPreview()
    {
        var raw = FolderChoice.Text?.Trim() ?? "";
        if (raw.Length == 0 || !Path.IsPathFullyQualified(raw))
        {
            FolderPreview.Text = "No default folder set. You will be asked where to save each transfer.";
            return;
        }
        try
        {
            var resolved = DownloadOrganizer.ResolveManagedRoot(raw);
            FolderPreview.Text = $"Managed folder: {resolved}";
        }
        catch (Exception)
        {
            FolderPreview.Text = "Downloads are organized inside a SideRow subfolder.";
        }
    }

    private void RefreshStorageSummary()
    {
        try
        {
            StorageSummary.Text = _summary();
            CleanupActions.IsVisible=PlatformFiles.Supported && !StorageSummary.Text.StartsWith("0 registered");
        }
        catch (Exception)
        {
            StorageSummary.Text = "Storage information is unavailable.";
        }
    }

    private async void CleanStorage(object? sender, RoutedEventArgs e)
    {
        CleanupActions.IsEnabled = false;
        try
        {
            StorageStatus.Text = await _cleanup(this, sender != RemoveWatched);
            RefreshStorageSummary();
        }
        catch (Exception)
        {
            StorageStatus.Text = "Unable to complete storage cleanup.";
        }
        finally
        {
            CleanupActions.IsEnabled = true;
        }
    }

    private void Reset(object? sender, RoutedEventArgs e) => LoadStyle(Defaults);

    private void Cancel(object? sender, RoutedEventArgs e) => Close(null);

    private void ShowError(int tab, Control field, string message)
    {
        Sections.SelectedIndex = tab;
        ErrorNotice.Text = message;
        field.BringIntoView();
        field.Focus();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        var audio = LanguageCodes(AudioChoice.Text);
        var subtitles = LanguageCodes(SubtitleChoice.Text);
        if (audio.Contains("und"))
        {
            ShowError(0, AudioChoice, "Enter valid audio language codes or names.");
            return;
        }

        if (subtitles.Contains("und"))
        {
            ShowError(0, SubtitleChoice, "Enter valid subtitle language codes or names.");
            return;
        }

        var folder = FolderChoice.Text?.Trim() ?? "";
        if (folder.Length > 0 && (!Path.IsPathFullyQualified(folder) || folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
        {
            ShowError(1, FolderChoice, "Enter an absolute download folder path or leave it blank.");
            return;
        }

        var hostPort = (int)Math.Round(HostPortChoice.Value ?? 0);
        var networkTabIndex = Sections.Items.IndexOf(NetworkTab);
        if (!NetworkConfig.IsValidHostPort(hostPort))
        {
            ShowError(networkTabIndex, HostPortChoice, "Enter 0 for automatic port selection, or a UDP port from 1024 to 65535.");
            return;
        }

        if (!NetworkConfig.TryNormalizeRelayUrl(RelayChoice.Text, out var relay, out var relayError))
        {
            ShowError(networkTabIndex, RelayChoice, relayError);
            return;
        }

        var updatedDownloadRoots = _current.DownloadRoots ?? [];
        if (folder.Length > 0)
        {
            try { updatedDownloadRoots = DownloadOrganizer.MergeRoot(updatedDownloadRoots, DownloadOrganizer.ResolveManagedRoot(folder)); }
            catch (Exception) { }
        }
        _saved = true;
        Close(_current with
        {
            Style = new()
            {
                Font = (FontChoice.SelectedItem as Choice<string>)?.Value ?? Defaults.Font,
                RelativeSize = 16,
                Percent = _percent,
                Color = (ColorChoice.SelectedItem as Choice<int>)?.Value ?? Defaults.Color,
                Outline = (OutlineChoice.SelectedItem as Choice<int>)?.Value ?? Defaults.Outline,
                Bold = BoldChoice.IsChecked == true,
                BackgroundOpacity = (int)Math.Round(OpacityChoice.Value ?? Defaults.BackgroundOpacity),
                Margin = (int)Math.Round(MarginChoice.Value ?? Defaults.Margin),
            },
            Audio = audio,
            Subtitles = subtitles,
            Encoding = (EncodingChoice.SelectedItem as Choice<int>)?.Value ?? 0,
            Night = NightChoice.IsChecked == true,
            AutoCropBlackBars = AutoCropChoice.IsChecked == true,
            CheckForUpdatesOnStartup = StorePackage.IsPackaged ? _current.CheckForUpdatesOnStartup : AutomaticUpdates.IsChecked == true,
            Remember = RememberChoice.IsChecked == true,
            EmbedBeforeSend=EmbedChoice.IsChecked==true,
            ReplaceMerged=ReplaceChoice.IsChecked==true,
            ContainerRule=ContainerChoice.SelectedIndex,
            SubtitleCleanup=CleanupChoice.SelectedIndex,
            IncludeSubs = IncludeChoice.IsChecked == true,
            PreferredOnly = PreferredChoice.IsChecked == true,
            Early = EarlyChoice.IsChecked == true,
            AutoAllowRelayTransfers = AutoRelayChoice.IsChecked == true,
            Limit = LimitChoice.Value ?? 0,
            UploadLimitMbps = UploadCapPresets.ValueForPresetIndex(
                UploadCapPresetChoice.SelectedIndex,
                (int)Math.Round(UploadCapCustomChoice.Value ?? UploadCapPresets.VoiceSafe)),
            Threshold = (int)Math.Round(ThresholdChoice.Value ?? 25),
            Folder = folder,
            ToolFolder = ToolOptions.Folder,
            DisplayName=string.IsNullOrWhiteSpace(NameChoice.Text)?new AppPreferences().DisplayName:NameChoice.Text.Trim(),
            UiLanguage = (UiLanguageChoice.SelectedItem as Choice<string>)?.Value ?? Localization.Loc.SystemCode,
            Capacity=(int)(CapacityChoice.Value??8), UploadStreams=(int)(StreamsChoice.Value??3),
            HostOnly=ControlChoice.IsChecked==true,
            DefaultKnockToJoin = KnockToJoinChoice.IsChecked == true,
            DefaultTimelineOnly = TimelineOnlyChoice.IsChecked == true,
            ShowRoomChatOverlay = RoomChatOverlayChoice.IsChecked == true,
            ShowFloatingReactions = FloatingReactionsChoice.IsChecked == true,
            PrefetchNextQueueItem = PrefetchNextChoice.IsChecked == true,
            DiscordPresence = (DiscordPresenceChoice.SelectedItem as Choice<DiscordPresenceMode>)?.Value ?? DiscordPresenceMode.ActivityOnly,
            DiscordAllowInvites = DiscordInvitesChoice.IsChecked == true,
            Relay = relay,
            HostUdpPort = hostPort,
            EnablePortMapping = PortMappingChoice.IsChecked == true,
            DownloadRoots = updatedDownloadRoots,
            UpNext = UpNextChoice.IsChecked == true,
            AutoFollow = FollowChoice.IsChecked == true,
            LongSeconds = (int)Math.Round(LongChoice.Value ?? 90),
            ShortSeconds = (int)Math.Round(ShortChoice.Value ?? 45),
            DualSubPosition = DualSubPosPrefChoice.SelectedIndex == 1 ? "AbovePrimary" : "Top",
            DualSubFontScale = (int)Math.Round(DualSubScalePrefChoice.Value ?? 100),
            DualSubOpacity = (int)Math.Round(DualSubOpacityPrefChoice.Value ?? 180),
            OpenSubtitlesApiKey = OpenSubApiKeyChoice.Text?.Trim() ?? "",
            OpenSubtitlesUsername = OpenSubUsernameChoice.Text?.Trim() ?? "",
            OpenSubtitlesPassword = OpenSubPasswordChoice.Text ?? "",
            OpenSubtitlesLanguages = OpenSubLangsChoice.Text?.Trim() ?? "",
            OpenSubtitlesIncludeAi = OpenSubIncludeAiChoice.IsChecked == true,
            SubtitleTranslationProvider = TranslateProviderChoice.SelectedIndex switch
            {
                1 => "DeepL",
                2 => "OpenAI",
                _ => "None"
            },
            DeepLApiKey = DeepLApiKeyChoice.Text?.Trim() ?? "",
            OpenAiBaseUrl = string.IsNullOrWhiteSpace(OpenAiBaseUrlChoice.Text) ? "http://localhost:11434/v1" : OpenAiBaseUrlChoice.Text.Trim().TrimEnd('/'),
            OpenAiApiKey = OpenAiApiKeyChoice.Text?.Trim() ?? "",
            OpenAiModel = string.IsNullOrWhiteSpace(OpenAiModelChoice.Text) ? "llama3.1" : OpenAiModelChoice.Text.Trim(),
        });
    }
}
