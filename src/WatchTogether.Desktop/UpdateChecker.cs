using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal sealed record UpdateRelease(string Version, Uri Url);

internal static class UpdateChecker
{
    private const string Releases = "https://github.com/efella/WatchTogether/releases/";
    private const string Endpoint = "https://api.github.com/repos/efella/WatchTogether/releases/latest";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(5) };
    internal static readonly string CurrentVersion = RunningVersion();

    private static string RunningVersion()
    {
        var assembly = typeof(UpdateChecker).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return info?.Split('+')[0] ?? assembly.GetName().Version!.ToString(3);
    }

    internal static bool Due(AppPreferences preferences, DateTimeOffset now) =>
        preferences.CheckForUpdatesOnStartup && now - preferences.LastUpdateCheckUtc >= TimeSpan.FromHours(12);

    private static Version? Stable(string value)
    {
        var core = value.Split('+')[0];
        return Regex.IsMatch(core, @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z")
            && Version.TryParse(core, out var version) ? version : null;
    }

    internal static bool IsNewer(string current, string tag)
    {
        var candidate = Stable(tag.StartsWith('v') ? tag[1..] : tag);
        var installed = Stable(current.Split('-')[0]);
        return candidate != null && installed != null &&
            (candidate > installed || candidate == installed && current.Contains('-'));
    }

    internal static Uri ReleaseUrl(string? url) =>
        url != null && url.StartsWith(Releases, StringComparison.Ordinal) &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.AbsoluteUri.StartsWith(Releases, StringComparison.Ordinal) ? uri : new Uri(Releases + "latest");

    // null means the check succeeded and there is no newer stable release.
    internal static async Task<UpdateRelease?> CheckAsync(HttpClient? client = null, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd("WatchTogether/" + CurrentVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Client).SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        var tag = release.GetProperty("tag_name").GetString() ?? throw new JsonException();
        if (!IsNewer(CurrentVersion, tag)) return null;
        return new(tag.TrimStart('v').Split('+')[0],
            ReleaseUrl(release.TryGetProperty("html_url", out var url) ? url.GetString() : null));
    }

    internal static async Task<bool> DownloadAsync(Avalonia.Controls.TopLevel owner, UpdateRelease release)
    {
        try { return await owner.Launcher.LaunchUriAsync(release.Url); }
        catch (Exception) { return false; }
    }
}
