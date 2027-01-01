namespace SideRow.Desktop.Tests;

public class RoomSiteTests
{
    [Theory]
    [InlineData("ApplyRemoteRoomUrl(", 3, "MainWindow.RoomSites.cs", "MainWindow.UrlPlayback.cs")]
    [InlineData("HandleUrlLoadFrame(", 2, "MainWindow.RoomSites.cs", "MainWindow.UrlPlayback.cs")]
    [InlineData("OpenUrlFromSourceAsync(", 4, "MainWindow.Season.cs", "MainWindow.UrlPlayback.cs")]
    public void An_address_from_someone_else_has_no_way_around_the_question(string calls, int count, params string[] files) => ConfirmationTests.OnlyCalledFrom(calls, count, files);

    [Theory]
    [InlineData("https://Example.com/a.mp4?x=1#t", "example.com", "example.com", null, "https://example.com/a.mp4?x=1#t")]
    [InlineData("https://example.com./a.mp4", "example.com", "example.com", null, "https://example.com/a.mp4")]
    [InlineData("http://example.com:8080/a", "example.com:8080", "example.com:8080", null, "http://example.com:8080/a")]
    [InlineData("https://b\u00FCcher.example/", "xn--bcher-kva.example", "b\u00FCcher.example", "xn--bcher-kva.example", "https://xn--bcher-kva.example/")]
    [InlineData("https://xn--bcher-kva.example/", "xn--bcher-kva.example", "b\u00FCcher.example", "xn--bcher-kva.example", "https://xn--bcher-kva.example/")]
    [InlineData("https://192.0.2.1/a.mp4", "192.0.2.1", "192.0.2.1", null, "https://192.0.2.1/a.mp4")]
    [InlineData("https://[2001:db8::1]/a.mp4", "[2001:db8::1]", "[2001:db8::1]", null, "https://[2001:db8::1]/a.mp4")]
    [InlineData("https://youtu.be/abc", "youtube.com", "youtu.be", null, "https://youtu.be/abc")]
    [InlineData("https://www.youtube.com/watch?v=abc", "youtube.com", "www.youtube.com", null, "https://www.youtube.com/watch?v=abc")]
    public void A_site_is_named_by_its_real_host(string url, string key, string name, string? ascii, string address) =>
        Assert.Equal(new WebSite(key, name, ascii, address), WebSite.From(url));

    [Theory]
    [InlineData("https://example.com.attacker.example/a"), InlineData("https://video.example.com/a"), InlineData("https://ex\u0430mple.com/a"), InlineData("https://example.com:444/a")]
    public void A_lookalike_is_another_site(string url) => Assert.NotEqual("example.com", WebSite.From(url)!.Key);

    [Theory]
    [InlineData(""), InlineData("file:///c:/a.mp4"), InlineData("javascript:alert(1)"), InlineData("https://name:word@example.com/")]
    public void Other_addresses_have_no_site(string url) => Assert.Null(WebSite.From(url));

    [Fact]
    public void An_answer_counts_for_one_site_until_the_room_ends()
    {
        var sites = new RoomSites();
        var a = WebSite.From("https://example.com/1.mp4")!;
        var same = WebSite.From("https://example.com/2.mp4")!;
        var b = WebSite.From("https://example.org/1.mp4")!;
        Assert.False(sites.Allowed(a) || sites.Declined(a));
        sites.Remember(a, true);
        sites.Remember(b, false);
        Assert.True(sites.Allowed(same) && sites.Declined(b) && !sites.Allowed(b) && !sites.Declined(a));
        sites.Forget();
        Assert.False(sites.Allowed(a) || sites.Declined(b));
    }

    private static readonly string Film = new('A', 64), Next = new('B', 64);

    [Fact]
    public void A_no_is_about_one_video()
    {
        Assert.Equal(Film, StayOut.Hash(StayOut.Action(Film)));
        Assert.NotEqual(Next, StayOut.Hash(StayOut.Action(Film)));
        Assert.Equal("", StayOut.Action(""));
        foreach (var other in new[] { null, "", "play", "declined:", "declined:short", "declined:" + Film + "A", "DECLINED:" + Film })
            Assert.Equal("", StayOut.Hash(other));
    }

    [Theory]
    // One letter per guest: m has the video, a doesn't have it yet, l came later and doesn't have it yet, n said no.
    [InlineData("mm", true), InlineData("ma", false), InlineData("ml", true), InlineData("l", false)]
    [InlineData("mmn", true), InlineData("man", false), InlineData("mln", true), InlineData("nl", false)]
    [InlineData("n", true), InlineData("nn", true), InlineData("na", false), InlineData("", false)]
    public void The_room_waits_for_everyone_but_those_who_said_no(string guests, bool plays) =>
        Assert.Equal(plays, StayOut.CanPlay([.. guests.Select(g => (g != 'l', g == 'm', g == 'n'))]));
}
