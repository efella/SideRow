namespace SideRow.Desktop;

internal enum DiscordPresenceMode
{
    Off = 0,
    ActivityOnly = 1,
    Full = 2
}

internal sealed record SubtitleStyle
{
    public string Font { get; init; } = "";
    public int RelativeSize { get; init; } = 16;
    public int Percent { get; init; } = 100;
    public int Color { get; init; } = 0xFFFFFF;
    public int Outline { get; init; } = 2;
    public bool Bold { get; init; }
    public int BackgroundOpacity { get; init; }
    public int Margin { get; init; }
}

internal sealed record AppPreferences
{
    public int Version { get; init; } = 1;
    public SubtitleStyle Style { get; init; } = new();
    public string[] Audio { get; init; } = [];
    public string[] Subtitles { get; init; } = [];
    public int Encoding { get; init; }
    public bool Night { get; init; }
    public bool DialogueBoostEnabled { get; init; }
    public string EqualizerPreset { get; init; } = "Off";
    public float[] CustomEqualizerBands { get; init; } = [];
    public bool AutoCropBlackBars { get; init; }
    public bool CheckForUpdatesOnStartup { get; init; } = true;
    public DateTimeOffset LastUpdateCheckUtc { get; init; }
    public string DismissedUpdateVersion { get; init; } = "";
    public bool Remember { get; init; } = true;
    public bool EmbedBeforeSend { get; init; }
    public bool ReplaceMerged { get; init; }
    public int ContainerRule { get; init; }
    public int SubtitleCleanup { get; init; }
    public bool IncludeSubs { get; init; } = true;
    public bool PreferredOnly { get; init; }
    public bool Early { get; init; }
    public string DisplayName { get; init; } = string.IsNullOrWhiteSpace(Environment.UserName) ? "Viewer" : Environment.UserName;
    public string UiLanguage { get; init; } = "system";
    public int Capacity { get; init; } = 8;
    public int UploadStreams { get; init; } = 3;
    public bool HostOnly { get; init; }
    public bool DefaultKnockToJoin { get; init; }
    public bool DefaultTimelineOnly { get; init; }
    public bool ShowRoomChatOverlay { get; init; } = true;
    public bool ShowFloatingReactions { get; init; } = true;
    public bool PrefetchNextQueueItem { get; init; }
    public bool AutoAllowRelayTransfers { get; init; }
    public DiscordPresenceMode DiscordPresence { get; init; } = DiscordPresenceMode.ActivityOnly;
    public bool DiscordAllowInvites { get; init; } = true;
    public bool UpNext { get; init; } = true;
    public bool AutoFollow { get; init; }
    public decimal Limit { get; init; }
    public int UploadLimitMbps { get; init; }
    public int Threshold { get; init; } = 25;
    public int LongSeconds { get; init; } = 90;
    public int ShortSeconds { get; init; } = 45;
    public string Folder { get; init; } = "";
    public string[] LibraryFolders { get; init; } = [];
    public string[] DownloadRoots { get; init; } = [];
    public string? ToolFolder { get; init; }
    public string Relay { get; init; } = "";
    public int HostUdpPort { get; init; }
    public bool EnablePortMapping { get; init; }
    public int Volume { get; init; } = 100;
    public bool Muted { get; init; }
    public bool SubtitlesEnabled { get; init; } = true;
    public string LastAudioLanguage { get; init; } = "";
    public string LastSubtitleLanguage { get; init; } = "";
    public string DualSubPosition { get; init; } = "Top";
    public int DualSubFontScale { get; init; } = 100;
    public int DualSubOpacity { get; init; } = 180;
    public string OpenSubtitlesApiKey { get; init; } = "";
    public string OpenSubtitlesUsername { get; init; } = "";
    public string OpenSubtitlesPassword { get; init; } = "";
    public string OpenSubtitlesLanguages { get; init; } = "";
    public bool OpenSubtitlesIncludeAi { get; init; } = true;
    public int LinkMaxHeight { get; init; } = YtDlpManager.DefaultMaxHeight;
    public string LibrarySort { get; init; } = "";
    public bool AutoTimeDownloads { get; init; }
    public string SubtitleTranslationProvider { get; init; } = "None";
    public string DeepLApiKey { get; init; } = "";
    public string OpenAiBaseUrl { get; init; } = "http://localhost:11434/v1";
    public string OpenAiApiKey { get; init; } = "";
    public string OpenAiModel { get; init; } = "llama3.1";
    public double WindowWidth { get; init; }
    public double WindowHeight { get; init; }
    public int? WindowX { get; init; }
    public int? WindowY { get; init; }
    public bool WindowMaximized { get; init; }
}
