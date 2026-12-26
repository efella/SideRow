using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Media;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop.Tests;

public partial class LocalizationTests
{
    [GeneratedRegex(@"\{[^{}]*\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"[\uD83C-\uD83E][\uDC00-\uDFFF]")] private static partial Regex Never();

    private static readonly IReadOnlyDictionary<string, (LocaleInfo Meta, IReadOnlyDictionary<string, string> Strings)> Catalogs =
        Loc.LoadAllEmbeddedCatalogs();
    private static readonly IReadOnlyDictionary<string, string> English = Catalogs["en"].Strings;

    public static TheoryData<string> Codes => [.. Loc.SupportedCodes];

    [Fact]
    public void There_are_twenty_languages() => Assert.Equal(Loc.SupportedCodes.Order(), Catalogs.Keys.Order());

    [Theory, MemberData(nameof(Codes))]
    public void Every_language_has_exactly_the_english_keys(string code)
    {
        var strings = Catalogs[code].Strings;
        Assert.Empty(English.Keys.Except(strings.Keys));
        Assert.Empty(strings.Keys.Except(English.Keys));
    }

    [Theory, MemberData(nameof(Codes))]
    public void No_key_appears_twice(string code)
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream($"SideRow.Desktop.Localization.locales.{code}.json")!;
        using var json = JsonDocument.Parse(stream);
        var keys = json.RootElement.GetProperty("strings").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Empty(keys.GroupBy(key => key).Where(group => group.Count() > 1).Select(group => group.Key));
    }

    [Theory, MemberData(nameof(Codes))]
    public void Placeholders_match_english_one_for_one(string code)
    {
        var wrong = English.Where(pair => !Placeholders(pair.Value).SequenceEqual(Placeholders(Catalogs[code].Strings[pair.Key])))
            .Select(pair => $"{pair.Key}: {Catalogs[code].Strings[pair.Key]}");
        Assert.Empty(wrong);

        static IEnumerable<string> Placeholders(string text) => Placeholder().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal);
    }

    [Theory, MemberData(nameof(Codes))]
    public void Every_string_has_text(string code) =>
        Assert.Empty(Catalogs[code].Strings.Where(pair => string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Contains("TODO")).Select(p => p.Key));

    [Theory, MemberData(nameof(Codes))]
    public void Technical_names_survive_translation(string code)
    {
        // Some languages leave out "to run SideRow" there, which is fine.
        var checkedStrings = English.Where(p => p.Key != "errors.linuxLibVlcMissing").ToArray();
        foreach (var name in new[] { "SideRow", "SR1-" })
            Assert.Empty(checkedStrings.Where(p => p.Value.Contains(name) && !Catalogs[code].Strings[p.Key].Contains(name)).Select(p => p.Key));
    }

    [Theory]
    [InlineData("ar"), InlineData("ur")]
    public void Right_to_left_languages_flow_right_to_left(string code)
    {
        Assert.True(Catalogs[code].Meta.IsRtl);
        Assert.Equal(2, Catalogs.Values.Count(c => c.Meta.IsRtl));
        Loc.Instance.SetLanguage(code);
        Assert.Equal(FlowDirection.RightToLeft, Loc.Instance.FlowDirection);
    }

    /// <summary>The strings added for 1.1, which must not have been left in English.</summary>
    [Theory, MemberData(nameof(Codes))]
    public void New_room_strings_are_translated(string code)
    {
        if (code == "en") return;
        string[] sentences = ["room.serviceStopped", "room.engineMissing", "room.guestLostConnection", "room.reconnectingTip",
            "room.pathDirectTip", "room.pathRelayTip", "room.pathMixed", "room.pathMixedTip", "room.resumeForEveryone",
            "room.startFromBeginning", "help.roomsAndCodes", "help.roomsAndCodesTip", "help.directVsRelay",
            "help.directVsRelayTip", "help.openFailed"];
        Assert.DoesNotContain(sentences, key => Catalogs[code].Strings[key] == English[key]);
    }

    [Theory, MemberData(nameof(Codes))]
    public void Labels_and_buttons_stay_short_and_plain(string code)
    {
        var strings = Catalogs[code].Strings;
        foreach (var key in new[] { "room.pathDirect", "room.pathRelay", "room.reconnecting" })
            Assert.InRange(strings[key].Length, 1, 26);
        Assert.InRange(strings["room.resumeForEveryone"].Length, 1, 46);
        Assert.Empty(strings.Where(p => p.Key.StartsWith("help.") || p.Key.StartsWith("room.path"))
            .Where(p => p.Value.Contains('!') || p.Value.Contains('—') || Never().IsMatch(p.Value)).Select(p => p.Key));
    }
}
