using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using SideRow.Desktop.Localization;

namespace SideRow.Desktop.Tests;

/// <summary>Text that the app builds in code and shows outside its own windows or takes from the system.</summary>
public class TranslatedTextTests
{
    public static TheoryData<string> Codes => [.. Loc.SupportedCodes];

    private static void In(string code, Action check)
    {
        Loc.Instance.SetLanguage(code);
        try { check(); }
        finally { Loc.Instance.SetLanguage("en"); }
    }

    private static DiscordActivityPayload Discord(DiscordPresenceMode mode, bool media, bool playing, bool buffering, bool room, string name, int? seasons = null) =>
        DiscordMediaFormatter.BuildActivity(new(mode, media, name, playing, !playing, buffering, false, 30_000, 120_000, 1, room, false,
            room ? new string('a', 64) : "", 2, 8, false, null, 0, 1_750_000_000_000, seasons.HasValue ? 9 : null, seasons.HasValue ? 10 : null, seasons, seasons.HasValue ? 5 : null))!;

    private static IEnumerable<DiscordActivityPayload> EveryStatus() =>
        from mode in new[] { DiscordPresenceMode.ActivityOnly, DiscordPresenceMode.Full }
        from media in new[] { true, false }
        from playing in new[] { true, false }
        from buffering in new[] { true, false }
        from room in new[] { true, false }
        from title in new[] { ("Dune.2021.mkv", (int?)null), ("Show.S03E09.mkv", 3), ("Show.S03E09.mkv", null) }
        select Discord(mode, media, playing, buffering, room, title.Item1, title.Item2);

    [Theory, MemberData(nameof(Codes))]
    public void Discord_status_fits_and_has_no_english_left(string code) => In(code, () =>
    {
        string[] english = ["watch", "wait", "brows", "idle", "buffering", "paused", "playing", "episode", "season", "movie"];
        foreach (var text in EveryStatus().SelectMany(p => new[] { p.Details, p.State, p.SmallText }).OfType<string>().Distinct())
        {
            Assert.InRange(text.Length, 2, 128);
            Assert.DoesNotContain("{", text);
            // Filipino and Indonesian use a few of these words too.
            if (code is not ("en" or "fil" or "id")) Assert.DoesNotContain(english, word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
    });

    [Fact]
    public void Discord_status_uses_the_language_of_the_app()
    {
        In("tr", () =>
        {
            var status = Discord(DiscordPresenceMode.ActivityOnly, true, true, false, false, "Show.S03E09.mkv", 3);
            Assert.Equal(("Dizi izliyor", "Oynatılıyor", "Oynatılıyor"), (status.Details, status.State, status.SmallText));
        });
        Assert.Equal("Paused", Discord(DiscordPresenceMode.ActivityOnly, true, false, false, false, "Show.S03E09.mkv", 3).State);
    }

    [Theory, MemberData(nameof(Codes))]
    public void The_default_discord_status_has_no_season_or_episode_number(string code) => In(code, () =>
    {
        foreach (var playing in new[] { true, false })
        foreach (var seasons in new[] { 3, (int?)null })
        {
            var status = Discord(DiscordPresenceMode.ActivityOnly, true, playing, false, true, "Show.S03E09.mkv", seasons);
            Assert.DoesNotContain(string.Concat(status.Details, status.State, status.SmallText), char.IsDigit);
            Assert.Contains("9", Discord(DiscordPresenceMode.Full, true, playing, false, true, "Show.S03E09.mkv", seasons).State);
        }
    });

    [Theory, MemberData(nameof(Codes))]
    public void Common_problems_are_described_in_the_language_of_the_app(string code) => In(code, () =>
    {
        var refused = new SocketException((int)SocketError.ConnectionRefused);
        Assert.Equal(T("errors.checkConnection"), ErrorText.Describe(new HttpRequestException("No such host is known.", refused)));
        Assert.Equal(T("errors.checkConnection"), ErrorText.Describe(new HttpIOException(HttpRequestError.ResponseEnded)));
        Assert.Equal(T("errors.checkConnection"), ErrorText.Describe(new TaskCanceledException()));
        Assert.Equal(T("errors.noAccess"), ErrorText.Describe(new UnauthorizedAccessException("Access is denied.")));
        Assert.Equal(T("errors.diskFull"), ErrorText.Describe(new IOException("Full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28)));
        Assert.Equal(T("tools.errorRun"), ErrorText.Describe(new Win32Exception(2)));
        Assert.Equal(T("tools.errorPair"), ErrorText.Describe(new ToolException("tools.errorPair")));
        Assert.Equal("Something else", ErrorText.Describe(new IOException("Something else")));
    });

    [Fact]
    public void A_bad_release_is_not_blamed_on_the_connection()
    {
        Assert.Equal(T("tools.errorRelease"), ErrorText.DescribeDownload(new HttpRequestException("", null, HttpStatusCode.NotFound)));
        Assert.Equal(T("tools.errorRelease"), ErrorText.DescribeDownload(new InvalidDataException("Unexpected release asset.")));
        Assert.Equal(T("tools.errorRelease"), ErrorText.DescribeDownload(new KeyNotFoundException()));
        Assert.Equal("The file is wrong.", ErrorText.DescribeDownload(new UpdateChecksumException("The file is wrong.")));
        Assert.Equal(T("tools.errorFormats"), ErrorText.DescribeDownload(new ToolException("tools.errorFormats")));
    }
}
