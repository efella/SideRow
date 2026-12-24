using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Media;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop;

internal static class LocalizationChecks
{
    private static readonly Regex PlaceholderRegex = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);

    private static readonly HashSet<string> SharedShortAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "SideRow", "OK", "P2P", "A–B", "EQ", "Discord", "FFmpeg & ffprobe", "MiB/s (0 unlimited)",
        "00:00:00 / 00:00:00", "SR1-", "Gamma", "Auto", "Finder", "Microsoft Store", "Audio",
        "Video", "Direct P2P", "Relay", "MB", "GiB", "MiB", "KiB", "ms"
    };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("LocalizationChecks failed: " + message);
    }

    private static HashSet<string> ExtractPlaceholders(string value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in PlaceholderRegex.Matches(value))
            set.Add(m.Groups[1].Value);
        return set;
    }

    internal static void Run()
    {
        var catalogs = Loc.LoadAllEmbeddedCatalogs();
        Require(catalogs.Count == 20, $"expected 20 embedded locales, got {catalogs.Count}");
        foreach (var code in Loc.SupportedCodes)
            Require(catalogs.ContainsKey(code), $"missing embedded locale '{code}'");

        var en = catalogs["en"].Strings;
        Require(en.Count >= 500, $"expected comprehensive en.json (>=500 keys), got {en.Count}");
        Require(catalogs["en"].Meta.IsRtl == false, "en must be LTR");

        foreach (var code in Loc.SupportedCodes)
        {
            var (meta, strings) = catalogs[code];
            Require(meta.Code == code, $"locale '{code}' meta.code mismatch: '{meta.Code}'");
            Require(!string.IsNullOrWhiteSpace(meta.NativeName), $"locale '{code}' missing nativeName");
            Require(!string.IsNullOrWhiteSpace(meta.EnglishName), $"locale '{code}' missing englishName");
            var expectedRtl = code is "ar" or "ur";
            Require(meta.IsRtl == expectedRtl, $"locale '{code}' meta.isRtl={meta.IsRtl}, expected {expectedRtl}");

            // Exact key parity
            var missing = en.Keys.Where(k => !strings.ContainsKey(k)).ToArray();
            var extra = strings.Keys.Where(k => !en.ContainsKey(k)).ToArray();
            Require(missing.Length == 0, $"locale '{code}' missing {missing.Length} keys (e.g. {string.Join(", ", missing.Take(5))})");
            Require(extra.Length == 0, $"locale '{code}' has {extra.Length} extra keys (e.g. {string.Join(", ", extra.Take(5))})");

            var multiWordTotal = 0;
            var multiWordSame = 0;

            foreach (var (key, enVal) in en)
            {
                var val = strings[key];
                Require(!string.IsNullOrWhiteSpace(val), $"locale '{code}' key '{key}' is empty/whitespace");
                Require(!val.Contains("TODO", StringComparison.Ordinal), $"locale '{code}' key '{key}' contains TODO");

                var enPh = ExtractPlaceholders(enVal);
                var locPh = ExtractPlaceholders(val);
                Require(enPh.SetEquals(locPh),
                    $"locale '{code}' key '{key}' placeholder mismatch: expected [{string.Join(",", enPh)}], got [{string.Join(",", locPh)}]");

                if (!code.Equals("en", StringComparison.Ordinal))
                {
                    var enTrim = enVal.Trim();
                    if (enTrim.Contains(' ') && !SharedShortAllowlist.Contains(enTrim))
                    {
                        multiWordTotal++;
                        if (string.Equals(val.Trim(), enTrim, StringComparison.Ordinal))
                            multiWordSame++;
                    }
                }
            }

            if (!code.Equals("en", StringComparison.Ordinal) && multiWordTotal > 0)
            {
                var ratio = (double)multiWordSame / multiWordTotal;
                Require(ratio < 0.08,
                    $"locale '{code}' has too many untranslated multi-word strings ({multiWordSame}/{multiWordTotal} = {ratio:P1})");
            }
        }

        // System language mapping checks
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("zh-CN")) == "zh-Hans", "zh-CN -> zh-Hans");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("zh-SG")) == "zh-Hans", "zh-SG -> zh-Hans");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("pt-BR")) == "pt", "pt-BR -> pt");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("pt-PT")) == "pt", "pt-PT -> pt");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("tl-PH")) == "fil", "tl-PH -> fil");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("tr-TR")) == "tr", "tr-TR -> tr");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("ar-SA")) == "ar", "ar-SA -> ar");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("ur-PK")) == "ur", "ur-PK -> ur");
        Require(Loc.ResolveSystemLanguage(CultureInfo.GetCultureInfo("is-IS")) == "en", "unsupported -> en fallback");

        // Runtime switching checks (en -> tr -> ar -> ja -> en)
        var prevCode = Loc.Instance.ConfiguredCode;
        var propEvents = new List<string?>();
        var langChangedCount = 0;
        void OnProp(object? s, System.ComponentModel.PropertyChangedEventArgs e) => propEvents.Add(e.PropertyName);
        void OnLang(object? s, EventArgs e) => langChangedCount++;

        Loc.Instance.PropertyChanged += OnProp;
        Loc.Instance.LanguageChanged += OnLang;
        try
        {
            Loc.Instance.SetLanguage("en");
            propEvents.Clear();
            langChangedCount = 0;

            Loc.Instance.SetLanguage("tr");
            Require(Loc.Instance.CurrentLanguage == "tr" && !Loc.Instance.IsRightToLeft && Loc.Instance.FlowDirection == FlowDirection.LeftToRight, "switch to tr");
            Require(langChangedCount == 1 && propEvents.Contains("Item[]"), "tr raised notifications");
            Require(Loc.Instance["updater.storeManaged"] != en["updater.storeManaged"], "tr localized storeManaged");

            Loc.Instance.SetLanguage("ar");
            Require(Loc.Instance.CurrentLanguage == "ar" && Loc.Instance.IsRightToLeft && Loc.Instance.FlowDirection == FlowDirection.RightToLeft, "switch to ar RTL");
            Require(langChangedCount == 2, "ar raised LanguageChanged");

            Loc.Instance.SetLanguage("ja");
            Require(Loc.Instance.CurrentLanguage == "ja" && !Loc.Instance.IsRightToLeft && Loc.Instance.FlowDirection == FlowDirection.LeftToRight, "switch to ja LTR");
            Require(langChangedCount == 3, "ja raised LanguageChanged");

            // Unknown key falls back to key itself cleanly (never throws or blank)
            Require(Loc.Instance["__nonexistent__.key"] == "__nonexistent__.key", "unknown key fallback");

            // Format placeholder substitution
            var formatted = Loc.Instance.Format("updater.available", ("version", "1.2.3"));
            Require(formatted.Contains("1.2.3", StringComparison.Ordinal), "placeholder format works in ja");
        }
        finally
        {
            Loc.Instance.SetLanguage(prevCode);
            Loc.Instance.PropertyChanged -= OnProp;
            Loc.Instance.LanguageChanged -= OnLang;
        }
    }
}
