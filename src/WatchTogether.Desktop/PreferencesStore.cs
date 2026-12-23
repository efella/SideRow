using System.Text;
using System.Text.Json;

namespace WatchTogether.Desktop;

internal readonly record struct ScreenRect(int X, int Y, int Width, int Height, double Scaling = 1.0);
internal readonly record struct WindowPlacement(double Width, double Height, int? X, int? Y, bool Maximized);

internal sealed record PreferencesLoadResult(
    AppPreferences Preferences,
    bool UnsupportedFutureVersion,
    bool RecoveredFromCorruption,
    bool Migrated);

internal static class PreferencesStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    internal sealed record LegacyLanguages(string[]? Audio, string[]? Subtitles, int Encoding);

    public static AppPreferences Sanitize(AppPreferences value, string? fallbackDisplayName = null)
    {
        var defaults = new AppPreferences();
        var displayFallback = string.IsNullOrWhiteSpace(fallbackDisplayName) ? defaults.DisplayName : fallbackDisplayName;
        var style = value.Style ?? new SubtitleStyle();
        var width = double.IsFinite(value.WindowWidth) && value.WindowWidth > 0 ? value.WindowWidth : 0;
        var height = double.IsFinite(value.WindowHeight) && value.WindowHeight > 0 ? value.WindowHeight : 0;

        return value with
        {
            Version = 1,
            Style = style with
            {
                Font = style.Font ?? "",
                RelativeSize = style.RelativeSize > 0 ? Math.Clamp(style.RelativeSize, 4, 64) : 16,
                Percent = Math.Clamp(style.Percent, 50, 200),
                Outline = Math.Clamp(style.Outline, 0, 12),
                BackgroundOpacity = Math.Clamp(style.BackgroundOpacity, 0, 255),
                Margin = Math.Clamp(style.Margin, 0, 200),
            },
            Audio = value.Audio ?? [],
            Subtitles = value.Subtitles ?? [],
            Folder = value.Folder ?? "",
            LibraryFolders = value.LibraryFolders ?? [],
            DownloadRoots = value.DownloadRoots ?? [],
            Relay = value.Relay ?? "",
            DisplayName = string.IsNullOrWhiteSpace(value.DisplayName) ? displayFallback : value.DisplayName.Trim(),
            DismissedUpdateVersion = value.DismissedUpdateVersion ?? "",
            Capacity = Math.Clamp(value.Capacity, 2, 16),
            UploadStreams = Math.Clamp(value.UploadStreams, 1, 15),
            Limit = Math.Clamp(value.Limit, 0, 1024),
            Threshold = Math.Clamp(value.Threshold, 1, 100),
            LongSeconds = Math.Clamp(value.LongSeconds, 0, 3600),
            ShortSeconds = Math.Clamp(value.ShortSeconds, 0, 3600),
            HostUdpPort = NetworkConfig.IsValidHostPort(value.HostUdpPort) ? value.HostUdpPort : 0,
            DiscordPresence = Enum.IsDefined(value.DiscordPresence) ? value.DiscordPresence : DiscordPresenceMode.ActivityOnly,
            EqualizerPreset = string.IsNullOrWhiteSpace(value.EqualizerPreset) ? "Off" : value.EqualizerPreset.Trim(),
            CustomEqualizerBands = SanitizeEqBands(value.CustomEqualizerBands),
            Volume = Math.Clamp(value.Volume, 0, 200),
            LastAudioLanguage = value.LastAudioLanguage?.Trim() ?? "",
            LastSubtitleLanguage = value.LastSubtitleLanguage?.Trim() ?? "",
            WindowWidth = width,
            WindowHeight = height,
        };
    }

    private static float[] SanitizeEqBands(float[]? bands)
    {
        if (bands == null || bands.Length == 0) return [];
        var result = new float[10];
        var count = Math.Min(bands.Length, 10);
        for (var i = 0; i < count; i++)
        {
            var value = bands[i];
            result[i] = float.IsFinite(value) ? Math.Clamp(value, -20f, 20f) : 0f;
        }
        return result;
    }

    public static PreferencesLoadResult Load(
        string settingsPath,
        string? legacyLocalSettingsPath = null,
        string? legacySubtitlesPath = null,
        string? legacyLanguagesPath = null)
    {
        var defaults = new AppPreferences();

        if (File.Exists(settingsPath))
            return LoadFile(settingsPath, defaults, migrated: false);

        if (!string.IsNullOrEmpty(legacyLocalSettingsPath) &&
            !PathsEqual(legacyLocalSettingsPath, settingsPath) &&
            File.Exists(legacyLocalSettingsPath))
        {
            var migrated = LoadFile(legacyLocalSettingsPath, defaults, migrated: true);
            return migrated;
        }

        var prefs = defaults;
        var foundLegacy = false;
        try
        {
            if (!string.IsNullOrEmpty(legacySubtitlesPath) && File.Exists(legacySubtitlesPath) &&
                JsonSerializer.Deserialize<SubtitleStyle>(File.ReadAllText(legacySubtitlesPath)) is { } oldStyle)
            {
                prefs = prefs with
                {
                    Style = oldStyle with
                    {
                        Percent = Math.Clamp((int)Math.Round(320d / Math.Max(1, oldStyle.RelativeSize)) * 5, 50, 200),
                        RelativeSize = 16
                    }
                };
                foundLegacy = true;
            }
            if (!string.IsNullOrEmpty(legacyLanguagesPath) && File.Exists(legacyLanguagesPath) &&
                JsonSerializer.Deserialize<LegacyLanguages>(File.ReadAllText(legacyLanguagesPath)) is { Audio: not null, Subtitles: not null } prior)
            {
                prefs = prefs with
                {
                    Audio = prior.Audio,
                    Subtitles = prior.Subtitles,
                    Encoding = prior.Encoding
                };
                foundLegacy = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new PreferencesLoadResult(defaults, UnsupportedFutureVersion: false, RecoveredFromCorruption: true, Migrated: false);
        }

        return new PreferencesLoadResult(Sanitize(prefs), UnsupportedFutureVersion: false, RecoveredFromCorruption: false, Migrated: foundLegacy);
    }

    private static PreferencesLoadResult LoadFile(string path, AppPreferences defaults, bool migrated)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                BackupCorrupt(path);
                return new PreferencesLoadResult(defaults, UnsupportedFutureVersion: false, RecoveredFromCorruption: true, Migrated: false);
            }

            if (document.RootElement.TryGetProperty(nameof(AppPreferences.Version), out var verEl) &&
                verEl.ValueKind == JsonValueKind.Number && verEl.TryGetInt32(out var version) && version > 1)
            {
                return new PreferencesLoadResult(defaults, UnsupportedFutureVersion: true, RecoveredFromCorruption: false, Migrated: false);
            }

            var value = document.Deserialize<AppPreferences>();
            if (value == null || value.Version != 1)
            {
                BackupCorrupt(path);
                return new PreferencesLoadResult(defaults, UnsupportedFutureVersion: false, RecoveredFromCorruption: true, Migrated: false);
            }

            if (!document.RootElement.TryGetProperty(nameof(AppPreferences.AutoAllowRelayTransfers), out _) &&
                document.RootElement.TryGetProperty("AskRelay", out var legacy) &&
                legacy.ValueKind == JsonValueKind.False)
            {
                value = value with { AutoAllowRelayTransfers = true };
            }

            return new PreferencesLoadResult(Sanitize(value, defaults.DisplayName), UnsupportedFutureVersion: false, RecoveredFromCorruption: false, Migrated: migrated);
        }
        catch (Exception ex) when (ex is JsonException)
        {
            BackupCorrupt(path);
            return new PreferencesLoadResult(defaults, UnsupportedFutureVersion: false, RecoveredFromCorruption: true, Migrated: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PreferencesLoadResult(defaults, UnsupportedFutureVersion: false, RecoveredFromCorruption: true, Migrated: false);
        }
    }

    private static void BackupCorrupt(string path)
    {
        try
        {
            File.Copy(path, path + ".corrupt", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void SaveAtomic(string settingsPath, AppPreferences prefs)
    {
        var dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = $"{settingsPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            var sanitized = Sanitize(prefs);
            File.WriteAllText(temp, JsonSerializer.Serialize(sanitized, WriteOptions), new UTF8Encoding(false));
            File.Move(temp, settingsPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (IOException) { }
        }
    }

    public static WindowPlacement ClampWindow(
        AppPreferences prefs,
        IReadOnlyList<ScreenRect> screens,
        double defaultWidth = 1180,
        double defaultHeight = 706,
        double minWidth = 780,
        double minHeight = 410)
    {
        var desiredW = double.IsFinite(prefs.WindowWidth) && prefs.WindowWidth > 0 ? prefs.WindowWidth : defaultWidth;
        var desiredH = double.IsFinite(prefs.WindowHeight) && prefs.WindowHeight > 0 ? prefs.WindowHeight : defaultHeight;
        if (screens.Count == 0)
            return new WindowPlacement(Math.Max(minWidth, desiredW), Math.Max(minHeight, desiredH), null, null, prefs.WindowMaximized);

        ScreenRect target = screens[0];
        if (prefs.WindowX is int sx && prefs.WindowY is int sy)
        {
            var containing = screens.FirstOrDefault(s =>
                sx >= s.X && sx < s.X + s.Width && sy >= s.Y && sy < s.Y + s.Height);
            if (containing.Width > 0 && containing.Height > 0)
            {
                target = containing;
            }
            else
            {
                var bestArea = 0L;
                foreach (var screen in screens)
                {
                    var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
                    var physW = (int)Math.Round(desiredW * scale);
                    var physH = (int)Math.Round(desiredH * scale);
                    var overlapW = Math.Max(0, Math.Min(sx + physW, screen.X + screen.Width) - Math.Max(sx, screen.X));
                    var overlapH = Math.Max(0, Math.Min(sy + physH, screen.Y + screen.Height) - Math.Max(sy, screen.Y));
                    var area = (long)overlapW * overlapH;
                    if (area > bestArea)
                    {
                        bestArea = area;
                        target = screen;
                    }
                }
            }
        }

        var scaling = target.Scaling > 0 && double.IsFinite(target.Scaling) ? target.Scaling : 1.0;
        var maxW = Math.Max(100, target.Width / scaling);
        var maxH = Math.Max(100, target.Height / scaling);
        var clampedW = Math.Clamp(desiredW, Math.Min(minWidth, maxW), maxW);
        var clampedH = Math.Clamp(desiredH, Math.Min(minHeight, maxH), maxH);

        int? clampedX = null;
        int? clampedY = null;
        if (prefs.WindowX is int savedX && prefs.WindowY is int savedY)
        {
            var physW = (int)Math.Round(clampedW * scaling);
            var physH = (int)Math.Round(clampedH * scaling);
            clampedX = Math.Clamp(savedX, target.X, target.X + Math.Max(0, target.Width - physW));
            clampedY = Math.Clamp(savedY, target.Y, target.Y + Math.Max(0, target.Height - physH));
        }

        return new WindowPlacement(clampedW, clampedH, clampedX, clampedY, prefs.WindowMaximized);
    }

    private static bool PathsEqual(string a, string b)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return comparer.Equals(Path.GetFullPath(a), Path.GetFullPath(b));
    }
}

internal sealed class PlaybackAudioSync
{
    private int _desiredVolume = 100;
    private bool _desiredMuted;
    private int _reapplyTicks;
    private int _stableTicks;

    public int DesiredVolume => _desiredVolume;
    public bool DesiredMuted => _desiredMuted;
    public bool IsArmed => _reapplyTicks > 0;

    public void SetDesired(int volume, bool muted)
    {
        _desiredVolume = Math.Clamp(volume, 0, 200);
        _desiredMuted = muted;
    }

    public void ArmReapply(int ticks = 15)
    {
        _reapplyTicks = Math.Max(_reapplyTicks, ticks);
        _stableTicks = 0;
    }

    public bool ShouldApplyOnTick(bool isPlaying, int reportedVolume, bool reportedMuted, out int applyVolume, out bool applyMuted)
    {
        applyMuted = _desiredMuted || _desiredVolume == 0;
        applyVolume = applyMuted ? 0 : _desiredVolume;
        if (!isPlaying || _reapplyTicks <= 0)
            return false;

        _reapplyTicks--;
        var needsMute = reportedMuted != applyMuted;
        var needsVolume = !applyMuted && reportedVolume >= 0 && reportedVolume != applyVolume;
        if (needsMute || needsVolume)
        {
            _stableTicks = 0;
            return true;
        }

        _stableTicks++;
        if (_stableTicks >= 2)
            _reapplyTicks = 0;
        return false;
    }
}
