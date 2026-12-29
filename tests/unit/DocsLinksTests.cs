using System.Text;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop.Tests;

public class DocsLinksTests
{
    private static readonly IReadOnlyDictionary<string, string> English = Loc.LoadAllEmbeddedCatalogs()["en"].Strings;

    [Theory]
    [InlineData(DocsLinks.RoomsAndCodes, "https://siderow.efella.dev/docs#rooms-and-codes")]
    [InlineData(DocsLinks.DirectVsRelay, "https://siderow.efella.dev/docs#direct-vs-relay")]
    [InlineData(DocsLinks.SendingFiles, "https://siderow.efella.dev/docs#sending-files")]
    [InlineData(DocsLinks.LighterCopies, "https://siderow.efella.dev/docs#lighter-copies")]
    [InlineData(DocsLinks.OpenSubtitles, "https://siderow.efella.dev/docs#opensubtitles-setup")]
    [InlineData(DocsLinks.SubtitleTranslation, "https://siderow.efella.dev/docs#subtitle-translation")]
    [InlineData(DocsLinks.QuickFingerprint, "https://siderow.efella.dev/docs#quick-fingerprint")]
    [InlineData(DocsLinks.TrackEditor, "https://siderow.efella.dev/docs#track-and-mux-editor")]
    [InlineData("subtitle-auto-timing", "https://siderow.efella.dev/docs#subtitle-auto-timing")]
    [InlineData("imdb-ratings", "https://siderow.efella.dev/docs#imdb-ratings")]
    [InlineData("letterboxd-import", "https://siderow.efella.dev/docs#letterboxd-import")]
    [InlineData("watch-from-a-link", "https://siderow.efella.dev/docs#watch-from-a-link")]
    public void Every_language_gets_a_working_link(string topic, string url)
    {
        foreach (var code in Loc.SupportedCodes)
            Assert.Equal(code == "en" ? url : url.Replace("#", $"?lang={code}#"), DocsLinks.Url(topic, code).AbsoluteUri);
    }

    [Fact]
    public void Every_topic_has_a_label_and_a_tooltip()
    {
        Assert.Equal(1, DocsLinks.Current.Version);
        foreach (var topic in DocsLinks.Current.Topics.Values)
        {
            Assert.Contains(topic.LabelKey, English.Keys);
            Assert.Contains(topic.TipKey, English.Keys);
        }
    }

    [Fact]
    public void Every_help_link_in_the_app_has_a_topic_and_every_topic_is_linked()
    {
        var linked = AppSource.Matches(@"HelpLink[^>]*Topic=""([^""]+)""").ToHashSet();
        Assert.Equal(DocsLinks.Current.Topics.Keys.Order(), linked.Order());
    }

    [Fact]
    public void Languages_in_the_manifest_are_ones_the_app_has()
    {
        var manifest = DocsLinks.Current;
        Assert.Empty(manifest.Locales.Keys.Except(Loc.SupportedCodes));
        foreach (var topic in manifest.Topics.Values)
            Assert.Empty(topic.Translations.Keys.Except(manifest.Locales.Keys));
    }

    [Fact]
    public void A_translated_topic_uses_its_own_page_and_slug_and_others_stay_english()
    {
        var manifest = DocsLinks.Read(new MemoryStream(Encoding.UTF8.GetBytes("""
            {
              "version": 1, "baseUrl": "https://example.test/docs", "defaultLocale": "en",
              "locales": { "en": { "path": "" }, "tr": { "path": "/tr" }, "ja": { "path": "/ja" } },
              "topics": {
                "a": { "anchor": "a", "labelKey": "l", "tipKey": "t", "title": "A",
                       "translations": { "tr": { "slug": "odalar", "title": "Odalar" }, "ja": { "slug": null, "title": "ルーム" } } }
              }
            }
            """)));
        Assert.Equal("https://example.test/docs/tr#odalar", DocsLinks.Url(manifest, "a", "tr").AbsoluteUri);
        Assert.Equal("https://example.test/docs/ja#a", DocsLinks.Url(manifest, "a", "ja").AbsoluteUri);
        Assert.Equal("https://example.test/docs?lang=de#a", DocsLinks.Url(manifest, "a", "de").AbsoluteUri);
        Assert.Equal("https://example.test/docs#a", DocsLinks.Url(manifest, "a", "en").AbsoluteUri);
    }
}
