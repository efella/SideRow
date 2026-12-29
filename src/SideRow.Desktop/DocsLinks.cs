using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideRow.Desktop;

/// <summary>Help topics in docs/docs-anchors.json, the list the app shares with the docs site.</summary>
internal static class DocsLinks
{
    public const string RoomsAndCodes = "rooms-and-codes";
    public const string DirectVsRelay = "direct-vs-relay";
    public const string SendingFiles = "sending-files";
    public const string LighterCopies = "lighter-copies";
    public const string OpenSubtitles = "opensubtitles-setup";
    public const string SubtitleTranslation = "subtitle-translation";
    public const string QuickFingerprint = "quick-fingerprint";
    public const string TrackEditor = "track-and-mux-editor";

    internal sealed record Locale(string Path);
    internal sealed record Translation(string? Slug, string? Title);
    internal sealed record Topic(string Anchor, string LabelKey, string TipKey, string Title, Dictionary<string, Translation> Translations);
    internal sealed record Manifest(int Version, string BaseUrl, string DefaultLocale, Dictionary<string, Locale> Locales,
        Dictionary<string, Topic> Topics);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
    };
    private static readonly Lazy<Manifest> Embedded = new(() =>
    {
        using var stream = typeof(DocsLinks).Assembly.GetManifestResourceStream("docs-anchors.json")!;
        return Read(stream);
    });

    public static Manifest Current => Embedded.Value;

    internal static Manifest Read(Stream json) => JsonSerializer.Deserialize<Manifest>(json, Options)!;

    /// <summary>
    /// The topic in the given language if this version knows a translation. Otherwise the English page with the
    /// language in the address, so the site can offer translations that were added later.
    /// </summary>
    public static Uri Url(string topic, string language) => Url(Current, topic, language);

    internal static Uri Url(Manifest manifest, string topic, string language)
    {
        var entry = manifest.Topics[topic];
        var path = manifest.Locales[manifest.DefaultLocale].Path;
        var anchor = entry.Anchor;
        var query = language == manifest.DefaultLocale ? "" : $"?lang={Uri.EscapeDataString(language)}";
        if (manifest.Locales.TryGetValue(language, out var locale) && entry.Translations.TryGetValue(language, out var translated))
        {
            path = locale.Path;
            anchor = translated.Slug ?? anchor;
            query = "";
        }
        return new($"{manifest.BaseUrl}{path}{query}#{Uri.EscapeDataString(anchor)}");
    }
}
