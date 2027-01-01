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

    [Fact]
    public void Every_text_the_app_asks_for_exists()
    {
        var used = AppSource.Matches(@"\{loc:T ([\w.]+)\}").Concat(AppSource.Matches(@"\bT\(""([\w.]+)""")).Concat(AppSource.Matches(@"\bL\[""([\w.]+)""\]"));
        Assert.Empty(used.Except(English.Keys));
    }

    [Fact]
    public void Latin_words_and_units_keep_their_order_in_right_to_left_text()
    {
        const string ltr = "\u200E", rtl = "\u200F";
        Assert.Equal($"مباشر · {ltr}4 ms{rtl}", Bidi.Mark("مباشر · 4 ms"));
        Assert.Equal($"الصوت · {ltr}+50 ms{rtl}", Bidi.Mark("الصوت · +50 ms"));
        Assert.Equal($"{ltr}183.8 MiB{rtl} · {ltr}1.2 MiB/s{rtl}", Bidi.Mark("183.8 MiB · 1.2 MiB/s"));
        Assert.Equal($"استخدم VPN.{rtl}", Bidi.Mark("استخدم VPN."));
        Assert.Equal($"https://…{ltr} الخادم", Bidi.Mark("https://… الخادم"));
        Assert.Equal("3 حلقات", Bidi.Mark("3 حلقات"));
        Assert.Equal($"السطر {ltr}+1.2{rtl} ث و {ltr}−0.5{rtl} ث", Bidi.Mark("السطر +1.2 ث و −0.5 ث"));
        // Marking a text twice changes nothing, since values are often marked before the whole line is.
        Assert.Equal(Bidi.Mark("مباشر · 4 ms"), Bidi.Mark(Bidi.Mark("مباشر · 4 ms")));
    }

    [Fact]
    public void Views_have_no_text_of_their_own()
    {
        // Names, units and key labels are the same in every language.
        string[] shared = ["SideRow", "Letterboxd", "Mbps", "Ctrl+F", "Ctrl+O", "Ctrl+Shift+O", "Ctrl+U", "en, off", "http://localhost:11434/v1", "llama3.1", "0 Opening", "AUD", "SUB"];
        var own = AppSource.Matches(@"[ :.](?:Text|Content|Header|Title|Watermark|Label|Hint|ToolTip\.Tip|AutomationProperties\.Name)=""([^""{]*[A-Za-z]{3}[^""{]*)""", "*.axaml");
        Assert.Empty(own.Except(shared));
    }

    [Theory, MemberData(nameof(Codes))]
    public void Messages_from_the_room_engine_are_translated(string code)
    {
        Loc.Instance.SetLanguage(code);
        try
        {
            foreach (var (text, key) in EngineText.Keys) Assert.Equal(Loc.Instance.Mark(Catalogs[code].Strings[key]), EngineText.Translate(text));
            Assert.EndsWith(" 42%", EngineText.Translate("Preparing files… 42%"));
            Assert.Equal("Something new", EngineText.Translate("Something new"));
        }
        finally { Loc.Instance.SetLanguage("en"); }
    }

    [Fact]
    public void The_room_engine_says_nothing_the_app_cannot_translate()
    {
        var engine = Path.Combine(AppSource.Folder, "../../native/peer-core/src");
        var said = string.Concat(new[] { "bulk.rs", "room.rs", "engine.rs", "storage.rs", "disk.rs" }.Select(file => File.ReadAllText(Path.Combine(engine, file))));
        Assert.All(EngineText.Keys.Keys, text => Assert.Contains($"\"{text}\"", said));
    }

    [Fact]
    public void A_source_problem_names_the_file_on_both_sides()
    {
        foreach (var reason in new[] { "missing", "disconnected", "changed", "unreadable" })
        {
            var (sender, receiver) = (EngineText.SourceProblem(reason, "Film.mkv", true), EngineText.SourceProblem(reason, "Film.mkv", false));
            Assert.NotEqual(sender, receiver);
            Assert.All([sender, receiver], text => Assert.Contains("Film.mkv", text));
        }
        // A newer engine may know more reasons, and a message can lack the name.
        Assert.Equal("", EngineText.SourceProblem("melted", "Film.mkv", true));
        Assert.Equal("", EngineText.SourceProblem("missing", "", false));
        Assert.Equal("", EngineText.SourceProblem(null, null, false));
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
        foreach (var name in new[] { "SideRow", "SR1-" })
            Assert.Empty(English.Where(p => p.Value.Contains(name) && !Catalogs[code].Strings[p.Key].Contains(name)).Select(p => p.Key));
    }

    [Theory]
    [InlineData("ar"), InlineData("ur")]
    public void Right_to_left_languages_flow_right_to_left(string code)
    {
        Assert.True(Catalogs[code].Meta.IsRtl);
        Assert.Equal(2, Catalogs.Values.Count(c => c.Meta.IsRtl));
        Loc.Instance.SetLanguage(code);
        Assert.Equal(FlowDirection.RightToLeft, Loc.Instance.FlowDirection);
        Loc.Instance.SetLanguage("en");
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
