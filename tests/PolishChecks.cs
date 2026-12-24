using System.Net;

namespace SideRow.Desktop;

internal static class PolishChecks
{
    private sealed class FakeGitHub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.RequestUri?.AbsoluteUri == "https://api.github.com/repos/efella/SideRow/releases/latest", "latest release endpoint");
            Require(request.Headers.UserAgent.ToString() == "SideRow/" + UpdateChecker.CurrentVersion &&
                request.Headers.Accept.ToString() == "application/vnd.github+json", "release headers");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
    }

    internal static async Task Run()
    {
        foreach (var version in new[] { "v5.0.1", "v5.1.0", "5.10.0", "v6.0.0+build" })
            Require(UpdateChecker.IsNewer("5.0.0", version), version);
        foreach (var version in new[] { "v5.0.0-beta.1", "v5.1.0-rc.1", "v5.0.0", "4.9.9", "v5.0", "invalid" })
            Require(!UpdateChecker.IsNewer("5.0.0", version), version);

        const string root = "https://github.com/efella/SideRow/releases/";
        foreach (var url in new[] { null, "https://example.org/", root + "../issues", root.TrimEnd('/') + "-fake/tag", "file:///local" })
            Require(UpdateChecker.ReleaseUrl(url).AbsoluteUri == root + "latest", "untrusted release link");
        Require(UpdateChecker.ReleaseUrl(root + "tag/v5.0.1").AbsoluteUri == root + "tag/v5.0.1", "valid release link");
        var now = DateTimeOffset.UtcNow;
        var preferences = new AppPreferences { LastUpdateCheckUtc = now, DismissedUpdateVersion = "6.0.0" };
        Require(!UpdateChecker.Due(preferences, now.AddHours(11)) && UpdateChecker.Due(preferences, now.AddHours(12)) &&
            !UpdateChecker.Due(preferences with { CheckForUpdatesOnStartup = false }, now.AddDays(1)), "update throttle");

        const string stable = """{"draft":false,"prerelease":false,"tag_name":"v6.0.0","html_url":"https://example.org/"}""";
        using (var client = new HttpClient(new FakeGitHub(HttpStatusCode.OK, stable)))
            Require(await UpdateChecker.CheckAsync(client) is { Version: "6.0.0" } release &&
                release.Url.AbsoluteUri == root + "latest", "manual release check");
        foreach (var property in new[] { "draft", "prerelease" })
        {
            using var client = new HttpClient(new FakeGitHub(HttpStatusCode.OK, stable.Replace(property + "\":false", property + "\":true")));
            Require(await UpdateChecker.CheckAsync(client) == null, property);
        }
        foreach (var code in new[] { 403, 404, 429, 500 })
        {
            using var client = new HttpClient(new FakeGitHub((HttpStatusCode)code, stable));
            try { await UpdateChecker.CheckAsync(client); throw new Exception($"Accepted HTTP {code}"); }
            catch (HttpRequestException error) when ((int?)error.StatusCode == code) { }
        }

        long[] sizes = [11, 20, 30, 40, 50, 60];
        var four = EpisodeSelection.Next(sizes, 1, 4);
        Require(four.CanSend && four.Contiguous && four.Indices.SequenceEqual([1,2,3,4]) && four.Bytes == 140, "next four");
        var subset = EpisodeSelection.From(sizes, [5,1,3,1]);
        Require(subset.CanSend && !subset.Contiguous && subset.Indices.SequenceEqual([1,3,5]) && subset.Bytes == 120, "subset");
        Require(!EpisodeSelection.From(sizes, []).CanSend && EpisodeSelection.Next(sizes, 5, 4).Indices.Length == 1, "selection bounds");
        Require(EpisodeSelection.CanSendNext(true,true,true,false,false), "offer next");
        Require(!EpisodeSelection.CanSendNext(true,true,true,false,true), "busy");
        Require(!EpisodeSelection.CanSendNext(true,true,true,true,false), "verified");
        Require(!EpisodeSelection.CanSendNext(true,true,false,false,false), "receiver");
        Require(!EpisodeSelection.CanSendNext(true,false,true,false,false), "permissions");
        Require(!EpisodeSelection.CanSendNext(false,true,true,false,false), "disconnected");
        await UpdateChecks.Run();
        await DiscordChecks.Run();
        Phase1Checks.Run();
        Phase2Checks.Run();
        V1UpgradesChecks.Run();
        await UrlPlaybackChecks.Run();
        PassAChecks.Run();
        await PassBChecks.Run();
        LocalizationChecks.Run();
    }
}
