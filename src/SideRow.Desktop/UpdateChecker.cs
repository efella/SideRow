using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal sealed record UpdateAsset(string Name, Uri DownloadUrl, long Size);

internal sealed record UpdateRelease(string Version, Uri Url, IReadOnlyList<UpdateAsset> Assets)
{
    internal UpdateRelease(string version, Uri url) : this(version, url, []) { }
}

internal static class UpdateChecker
{
    private const string Releases = "https://github.com/efella/SideRow/releases/";
    private const string Endpoint = "https://api.github.com/repos/efella/SideRow/releases/latest";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(5) };
    internal static readonly string CurrentVersion = RunningVersion();

    private static string RunningVersion()
    {
        var assembly = typeof(UpdateChecker).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return info?.Split('+')[0] ?? assembly.GetName().Version!.ToString(3);
    }

    internal static bool Due(AppPreferences preferences, DateTimeOffset now, bool? isStorePackaged = null) =>
        !(isStorePackaged ?? StorePackage.IsPackaged) &&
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

    internal static bool IsSafeAssetFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name is "." or "..") return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(['/', '\\', ':']) >= 0) return false;
        foreach (var ch in name)
            if (char.IsControl(ch)) return false;
        return Path.GetFileName(name) == name;
    }

    internal static bool IsTrustedDownloadUrl(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true }) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.Host;
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)) return true;
        const string suffix = ".githubusercontent.com";
        return host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    // null means the check succeeded and there is no newer stable release.
    internal static async Task<UpdateRelease?> CheckAsync(HttpClient? client = null, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd("SideRow/" + CurrentVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Client).SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        var tag = release.GetProperty("tag_name").GetString() ?? throw new JsonException();
        if (!IsNewer(CurrentVersion, tag)) return null;
        var parsedAssets = new List<UpdateAsset>();
        if (release.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var assetEl in assetsEl.EnumerateArray())
            {
                if (assetEl.ValueKind != JsonValueKind.Object) continue;
                var name = assetEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                var rawUrl = assetEl.TryGetProperty("browser_download_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                    ? urlEl.GetString()
                    : null;
                var size = assetEl.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number && sizeEl.TryGetInt64(out var parsedSize) && parsedSize >= 0
                    ? parsedSize
                    : 0L;
                if (IsSafeAssetFileName(name) && Uri.TryCreate(rawUrl, UriKind.Absolute, out var dlUri) && IsTrustedDownloadUrl(dlUri))
                    parsedAssets.Add(new UpdateAsset(name!, dlUri, size));
            }
        }
        return new(tag.TrimStart('v').Split('+')[0],
            ReleaseUrl(release.TryGetProperty("html_url", out var url) ? url.GetString() : null),
            parsedAssets);
    }

    internal static async Task<bool> DownloadAsync(Avalonia.Controls.TopLevel owner, UpdateRelease release)
    {
        try { return await owner.Launcher.LaunchUriAsync(release.Url); }
        catch (Exception) { return false; }
    }
}
