using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Media;

namespace SideRow.Desktop.Localization;

public sealed class Loc : INotifyPropertyChanged
{
    public const string SystemCode = "system";
    public const string FallbackCode = "en";

    private const string ResourcePrefix = "SideRow.Desktop.Localization.locales.";

    private static readonly Regex PlaceholderRegex = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);

    public static readonly string[] SupportedCodes =
    [
        "en", "zh-Hans", "hi", "es", "ar",
        "fr", "bn", "pt", "id", "ur",
        "ru", "de", "ja", "mr", "vi",
        "te", "sw", "tr", "fil", "ko"
    ];

    private static readonly HashSet<string> SupportedSet = new(SupportedCodes, StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (LocaleInfo Meta, Dictionary<string, string> Strings)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _english = new(StringComparer.Ordinal);
    private Dictionary<string, string> _active = new(StringComparer.Ordinal);
    private LocaleInfo _activeMeta = new("en", "English", "English", false);
    private string _configuredCode = SystemCode;

    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? LanguageChanged;

    public string ConfiguredCode => _configuredCode;
    public string CurrentLanguage => _activeMeta.Code;
    public LocaleInfo CurrentLocale => _activeMeta;
    public bool IsRightToLeft => _activeMeta.IsRtl;
    public FlowDirection FlowDirection => _activeMeta.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public IReadOnlyList<LocaleInfo> AvailableLocales { get; }

    private Loc()
    {
        var list = new List<LocaleInfo>(SupportedCodes.Length);
        foreach (var code in SupportedCodes)
        {
            var (meta, strings) = LoadCatalog(code);
            _cache[code] = (meta, strings);
            list.Add(meta);
        }
        AvailableLocales = list;
        if (_cache.TryGetValue(FallbackCode, out var en))
        {
            _english = en.Strings;
            _active = en.Strings;
            _activeMeta = en.Meta;
        }
    }

    public string this[string key]
    {
        get
        {
            if (string.IsNullOrEmpty(key)) return "";
            // Such as "Show in Finder" for "Show in folder".
            if (OperatingSystem.IsMacOS() && _active.TryGetValue(key + ".mac", out var mac)) return Mark(mac);
            if (_active.TryGetValue(key, out var val)) return Mark(val);
            if (_english.TryGetValue(key, out var fallback)) return fallback;
            return key;
        }
    }

    public string Format(string key, params (string Name, object? Value)[] args)
    {
        var template = this[key];
        if (args.Length == 0 || template.IndexOf('{') < 0) return template;

        var map = new Dictionary<string, string>(args.Length, StringComparer.Ordinal);
        foreach (var (name, value) in args)
            map[name] = value?.ToString() ?? "";

        var text = PlaceholderRegex.Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            return map.TryGetValue(name, out var replacement) ? replacement : m.Value;
        });
        return Mark(text);
    }

    /// <summary>Prepares text that is put together outside <see cref="Format"/>, such as "Audio · +50 ms".</summary>
    public string Mark(string text) => IsRightToLeft ? Bidi.Mark(text) : text;

    public static string ResolveSystemLanguage(CultureInfo? culture = null)
    {
        var c = culture ?? CultureInfo.CurrentUICulture;
        while (!string.IsNullOrEmpty(c.Name))
        {
            var name = c.Name;
            if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                if (name.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("zh-MO", StringComparison.OrdinalIgnoreCase))
                    return "zh-Hans";
                return "zh-Hans";
            }
            if (name.StartsWith("pt", StringComparison.OrdinalIgnoreCase))
                return "pt";
            if (name.Equals("tl", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("tl-", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("fil", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("fil-", StringComparison.OrdinalIgnoreCase))
                return "fil";
            if (SupportedSet.Contains(name))
                return SupportedCodes.First(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));

            var two = c.TwoLetterISOLanguageName;
            if (!string.IsNullOrEmpty(two) && SupportedSet.Contains(two))
                return SupportedCodes.First(s => s.Equals(two, StringComparison.OrdinalIgnoreCase));

            var parent = c.Parent;
            if (parent == null || parent.Equals(c)) break;
            c = parent;
        }
        return FallbackCode;
    }

    public static string NormalizeConfiguredCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Equals(SystemCode, StringComparison.OrdinalIgnoreCase))
            return SystemCode;
        var match = SupportedCodes.FirstOrDefault(s => s.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? SystemCode;
    }

    public void SetLanguage(string? configuredCode, CultureInfo? systemCulture = null)
    {
        var normalized = NormalizeConfiguredCode(configuredCode);
        var resolved = normalized == SystemCode ? ResolveSystemLanguage(systemCulture) : normalized;
        if (!_cache.TryGetValue(resolved, out var entry))
            entry = _cache[FallbackCode];

        var changed = !string.Equals(_configuredCode, normalized, StringComparison.Ordinal) ||
                      !string.Equals(_activeMeta.Code, entry.Meta.Code, StringComparison.Ordinal);

        _configuredCode = normalized;
        _activeMeta = entry.Meta;
        _active = entry.Strings;

        if (!changed) return;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLocale)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRightToLeft)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FlowDirection)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static IReadOnlyDictionary<string, (LocaleInfo Meta, IReadOnlyDictionary<string, string> Strings)> LoadAllEmbeddedCatalogs()
    {
        var result = new Dictionary<string, (LocaleInfo, IReadOnlyDictionary<string, string>)>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in SupportedCodes)
        {
            var (meta, strings) = LoadCatalog(code);
            result[code] = (meta, strings);
        }
        return result;
    }

    private static (LocaleInfo Meta, Dictionary<string, string> Strings) LoadCatalog(string code)
    {
        var assembly = typeof(Loc).Assembly;
        var resourceName = ResourcePrefix + code + ".json";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Missing embedded localization resource: {resourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var json = reader.ReadToEnd();
        return ParseCatalog(code, json);
    }

    internal static (LocaleInfo Meta, Dictionary<string, string> Strings) ParseCatalog(string fallbackCode, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Localization catalog '{fallbackCode}' root must be a JSON object.");

        if (!root.TryGetProperty("meta", out var metaEl) || metaEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Localization catalog '{fallbackCode}' missing 'meta' object.");

        var code = metaEl.GetProperty("code").GetString() ?? fallbackCode;
        var nativeName = metaEl.GetProperty("nativeName").GetString() ?? code;
        var englishName = metaEl.GetProperty("englishName").GetString() ?? code;
        var isRtl = metaEl.TryGetProperty("isRtl", out var rtlEl) && rtlEl.GetBoolean();
        var meta = new LocaleInfo(code, nativeName, englishName, isRtl);

        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("strings", out var stringsEl) && stringsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in stringsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    strings[prop.Name] = prop.Value.GetString() ?? "";
            }
        }
        return (meta, strings);
    }
}
