using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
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
    // Built again when the language changes.
    private Choice<int>[] Sizes = [], Colors = [], Outlines = [], Encodings = [];
    private Choice<DiscordPresenceMode>[] DiscordModes = [];

    private readonly AppPreferences _current;
    private readonly string[] _fontNames;
    private Choice<string>[] _fonts = [];
    private readonly Func<(string Text, bool Any)> _summary;
    private readonly Func<Window, bool, Task<string>> _cleanup;
    private int _percent = 100;
    private bool _saved;

    public PlayerPreferences() : this(new(), () => ("", false), (_, _) => Task.FromResult(""), false)
    {
    }

    internal PlayerPreferences(AppPreferences current, Func<(string Text, bool Any)> summary,
        Func<Window, bool, Task<string>> cleanup, bool series,
        Action<UpdateRelease>? onUpdateFound = null,
        Action<UpdateRelease>? onInstallUpdate = null)
    {
        InitializeComponent();
        FlowDirection = Localization.Loc.Instance.FlowDirection;
        DesktopKeys.ConfigureDialog(this);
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
                UpdateVersion.Text = $"SideRow {UpdateChecker.CurrentVersion}";
                LocalizeChoices();
                UpdateFolderPreview();
                RefreshStorageSummary();
                _ = RefreshPartials();
                RefreshProxyCacheSummary();
                if (StorePackage.IsPackaged)
                    UpdateStatus.Text = Localization.Loc.Instance["updater.storeManaged"];
            }
        };

        var fonts = FontManager.Current.SystemFonts.Select(font => font.Name);
        if (!string.IsNullOrEmpty(current.Style.Font))
            fonts = fonts.Append(current.Style.Font);
        _fontNames = fonts.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        LocalizeChoices();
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
        UpdateVersion.Text = $"SideRow {UpdateChecker.CurrentVersion}";
        if (StorePackage.IsPackaged)
        {
            CheckUpdates.IsVisible = false;
            AutomaticUpdatesRow.IsVisible = false;
            GetUpdate.IsVisible = false;
            UpdateStatus.Text = Localization.Loc.Instance["updater.storeManaged"];
        }
        else
        {
            AutomaticUpdates.IsChecked = current.CheckForUpdatesOnStartup;
            CheckUpdates.Click += async (_, _) =>
            {
                CheckUpdates.IsEnabled = GetUpdate.IsVisible = false;
                UpdateStatus.Text = T("prefs.checkingUpdates");
                try
                {
                    availableUpdate = await UpdateChecker.CheckAsync();
                    UpdateStatus.Text = availableUpdate == null
                        ? T("prefs.upToDate", ("version", UpdateChecker.CurrentVersion))
                        : T("prefs.updateAvailable", ("version", availableUpdate.Version));
                    if (availableUpdate != null)
                    {
                        onUpdateFound?.Invoke(availableUpdate);
                        var canAuto = UpdateInstaller.ResolvePlan(availableUpdate).CanAutoUpdate;
                        GetUpdate.Content = T(canAuto ? "updater.updateNow" : "updater.openRelease");
                        GetUpdate.IsVisible = true;
                    }
                    else
                    {
                        GetUpdate.IsVisible = false;
                    }
                }
                catch (Exception) { UpdateStatus.Text = T("prefs.checkFailed"); }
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
                    UpdateStatus.Text = T("updater.openReleaseFailed");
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
        RemoveWatched.Bind(ContentProperty, (Avalonia.Data.Binding)new Localization.TExtension(series ? "prefs.removeWatchedEpisodes" : "prefs.removeWatchedFiles").ProvideValue(null!));
        SetupSubtitlesTab(current);
        RefreshStorageSummary();
        RefreshProxyCacheSummary();
    }

    /// <summary>For people who came here to enter their OpenSubtitles or translation key.</summary>
    internal void SelectSubtitlesTab()
    {
        Sections.SelectedItem = SubtitlesTab;
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => OpenSubtitlesCard.BringIntoView(new Avalonia.Rect(0, 0, 1, SubtitlesTab.Bounds.Height + 2000)), Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Fills every list with names in the current language and keeps what was selected.</summary>
    private void LocalizeChoices()
    {
        static void Fill<TItem>(ComboBox box, TItem[] items)
        {
            var index = box.SelectedIndex;
            box.ItemsSource = items;
            box.SelectedIndex = index < items.Length ? index : -1;
        }
        _fonts = [new(T("app.systemDefault"), ""), .._fontNames.Select(name => new Choice<string>(name, name))];
        Sizes = [..new[] { 50, 65, 75, 85, 100, 120, 140, 165 }.Select(value => new Choice<int>($"{value}%", value)), new(T("prefs.sizeCustom"), 0)];
        Colors = [new(T("prefs.colorWhite"), 0xFFFFFF), new(T("prefs.colorYellow"), 0xFFFF00), new(T("prefs.colorCyan"), 0xCCFFFF), new(T("prefs.colorGreen"), 0xCCFFCC), new(T("prefs.colorPink"), 0xFFCCDD)];
        Outlines = [new(T("prefs.outlineNone"), 0), new(T("prefs.outlineThin"), 2), new(T("prefs.outlineMedium"), 4), new(T("prefs.outlineThick"), 6)];
        Encodings = [new(T("prefs.encodingAuto"), 0), new(T("prefs.encodingTurkish"), 1254), new(T("prefs.encodingWestern"), 1252)];
        DiscordModes = [new(T("prefs.discordOff"), DiscordPresenceMode.Off), new(T("prefs.discordActivityOnly"), DiscordPresenceMode.ActivityOnly), new(T("prefs.discordFull"), DiscordPresenceMode.Full)];
        Fill(FontChoice, _fonts);
        Fill(SizeChoice, Sizes);
        Fill(ColorChoice, Colors);
        Fill(OutlineChoice, Outlines);
        Fill(EncodingChoice, Encodings);
        Fill(DiscordPresenceChoice, DiscordModes);
        Fill(ContainerChoice, [T("prefs.containerKeep"), T("prefs.containerMkv"), T("prefs.containerMp4")]);
        Fill(CleanupChoice, [T("prefs.cleanupKeep"), T(OperatingSystem.IsMacOS() ? "prefs.cleanupTrash" : "prefs.cleanupRecycle"), T("prefs.cleanupOriginalFolder")]);
        Fill(DualSubPosPrefChoice, [T("dualSub.positionTop"), T("dualSub.positionAbovePrimary")]);
        Fill(TranslateProviderChoice, [T("translate.providerNone"), "DeepL API", T("translate.providerOpenAi")]);
        Fill(UploadCapPresetChoice, [T("transfer.capUnlimited"), T("transfer.capVoiceSafe"), T("transfer.capMedium"), T("transfer.capLow"), T("transfer.capCustom")]);
        if (UiLanguageChoice.ItemsSource is List<Choice<string>> languages)
            languages[0] = new(T("app.systemDefault"), Localization.Loc.SystemCode);
    }

    private void SetupSubtitlesTab(AppPreferences current)
    {
        DualSubPosPrefChoice.SelectedIndex =
            string.Equals(current.DualSubPosition, "AbovePrimary", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        DualSubScalePrefChoice.Value = Math.Clamp(current.DualSubFontScale <= 0 ? 100 : current.DualSubFontScale, 60, 200);
        DualSubOpacityPrefChoice.Value = Math.Clamp(current.DualSubOpacity, 0, 255);

        OpenSubApiKeyChoice.Text = current.OpenSubtitlesApiKey;
        OpenSubUsernameChoice.Text = current.OpenSubtitlesUsername;
        OpenSubPasswordChoice.Text = current.OpenSubtitlesPassword;
        OpenSubLangsChoice.Text = current.OpenSubtitlesLanguages;
        OpenSubIncludeAiChoice.IsChecked = current.OpenSubtitlesIncludeAi;
        AutoTimeDownloadsChoice.IsChecked = current.AutoTimeDownloads;
        OpenSubConsumersButton.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(OpenSubtitlesClient.ConsumersUrl)
                { UseShellExecute = true });
            }
            catch { }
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
            ProxyCacheStatus.Text = T("prefs.filesRemovedCount", ("count", removed));
            RefreshProxyCacheSummary();
        };
    }

    private void RefreshProxyCacheSummary()
    {
        var stats = ProxyTranscoder.GetCacheStats();
        ProxyCacheSummary.Text = T("prefs.fileCount",
            ("count", stats.FileCount),
            ("size", ProxyTranscodeDialog.FormatBytes(stats.TotalBytes)));
        ClearProxyCacheButton.IsEnabled = stats.FileCount > 0;
    }

    internal void ConfigureLibrary(LibraryRatings ratings, bool select)
    {
        LibraryPage.Use(ratings);
        if (select) Sections.SelectedItem = LibraryTab;
    }

    internal void ConfigureTools(Task<ToolPair?> discovery,bool select)
    {
        if(select) Sections.SelectedItem=ToolsTab;
        ToolOptions.Configure(this,discovery,_current.ToolFolder);
        LinkTools.Configure(this);
        LinkTools.HighestVideo = _current.LinkMaxHeight;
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
                Title = T("prefs.pickDownloadFolder"),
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
            ErrorNotice.Text = T("prefs.pickFolderFailed");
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
            FolderPreview.Text = T("prefs.noDefaultFolder");
            return;
        }
        try
        {
            var resolved = DownloadOrganizer.ResolveManagedRoot(raw);
            FolderPreview.Text = T("prefs.managedFolder", ("path", resolved));
        }
        catch (Exception)
        {
            FolderPreview.Text = T("prefs.managedSubfolder");
        }
    }

    private void RefreshStorageSummary()
    {
        try
        {
            (StorageSummary.Text, CleanupActions.IsVisible) = _summary();
        }
        catch (Exception)
        {
            StorageSummary.Text = T("prefs.storageUnavailable");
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
            StorageStatus.Text = T("prefs.cleanupFailed");
        }
        finally
        {
            CleanupActions.IsEnabled = true;
        }
    }

    private string[] _downloadRoots = [];

    /// <param name="roots">The folders SideRow downloads to.</param>
    internal void ConfigurePartials(string[] roots)
    {
        _downloadRoots = roots;
        _ = RefreshPartials();
    }

    private async Task RefreshPartials(string status = "")
    {
        try
        {
            var found = await PartialDownloads.FindUnusedAsync(_downloadRoots);
            PartialRows.Children.Clear();
            foreach (var item in found.OrderBy(i => i.Modified)) PartialRows.Children.Add(PartialRow(item));
            PartialStatus.Text = status != "" ? status : found.Length == 0 ? T("prefs.partialsNone") : "";
        }
        catch (Exception ex)
        {
            AppLog.Write("Downloads", $"Could not list partial downloads. {ex.Message}");
            PartialStatus.Text = T("prefs.storageUnavailable");
        }
    }

    private Control PartialRow(PartialDownloads.Item item)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds(item.Modified).LocalDateTime.ToString("d", System.Globalization.CultureInfo.CurrentCulture);
        var text = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = Path.GetFileName(item.Folder), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Classes = { "hint" }, Text = T("prefs.partialDetails", ("size", ReceivedStorage.FormatSize(item.Size)), ("date", date)) },
                new TextBlock { Classes = { "hint" }, Text = item.Folder, FlowDirection = FlowDirection.LeftToRight, TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.LeadingCharacterEllipsis, [ToolTip.TipProperty] = item.Folder }
            }
        };
        var delete = new Button { Content = T("transfer.deletePartial"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        delete.Click += async (_, _) =>
        {
            if (!await ConfirmWindow.AskAsync(this, new(T("transfer.deletePartialQuestion"), T("transfer.deletePartialBody"),
                T("transfer.deletePartial"), Code: Path.GetFileName(item.Folder)))) return;
            PartialRows.IsEnabled = false;
            await RefreshPartials(await PartialDownloads.DeleteAsync(item.Files));
            PartialRows.IsEnabled = true;
        };
        Grid.SetColumn(delete, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12, Children = { text, delete } };
    }

    private void Reset(object? sender, RoutedEventArgs e) => LoadStyle(Defaults);

    private void Cancel(object? sender, RoutedEventArgs e) => Close(null);

    private void ShowError(Control field, string message)
    {
        Sections.SelectedItem = field.FindLogicalAncestorOfType<TabItem>();
        UpdateLayout();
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
            ShowError(AudioChoice, T("prefs.errorAudioLanguages"));
            return;
        }

        if (subtitles.Contains("und"))
        {
            ShowError(SubtitleChoice, T("prefs.errorSubtitleLanguages"));
            return;
        }

        var folder = FolderChoice.Text?.Trim() ?? "";
        if (folder.Length > 0 && (!Path.IsPathFullyQualified(folder) || folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
        {
            ShowError(FolderChoice, T("prefs.errorFolder"));
            return;
        }

        var hostPort = (int)Math.Round(HostPortChoice.Value ?? 0);
        if (!NetworkConfig.IsValidHostPort(hostPort))
        {
            ShowError(HostPortChoice, T("prefs.errorPort"));
            return;
        }

        if (!NetworkConfig.TryNormalizeRelayUrl(RelayChoice.Text, out var relay, out _))
        {
            ShowError(RelayChoice, T("prefs.errorRelay"));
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
            DisplayName=DisplayNames.Clean(NameChoice.Text),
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
            LinkMaxHeight = LinkTools.HighestVideo,
            AutoTimeDownloads = AutoTimeDownloadsChoice.IsChecked == true,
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
