using System.Globalization;

namespace SideRow.Desktop;

/// <summary>The site of a web address, for asking about it and for remembering the answer.</summary>
/// <param name="Key">The same for every address of one site.</param>
/// <param name="Name">The name as people read it, such as bücher.example.</param>
/// <param name="AsciiName">The same name in its xn-- form, or null when the name has only plain letters.</param>
/// <param name="Address">The full address, with the host in plain letters.</param>
internal sealed record WebSite(string Key, string Name, string? AsciiName, string Address)
{
    internal static WebSite? From(string? url)
    {
        if (!UrlPlayback.TryNormalizeUrl(url, out var uri, out _, out _) || uri == null) return null;
        var dns = uri.HostNameType == UriHostNameType.Dns;
        var host = (dns ? uri.IdnHost.TrimEnd('.') : uri.Host).ToLowerInvariant();
        if (host.Length == 0) return null;

        var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        var encoded = dns && host.Split('.').Any(part => part.StartsWith("xn--", StringComparison.Ordinal));
        var name = encoded ? Readable(host) : host;
        return new(UrlPlayback.IsYouTube(url) ? "youtube.com" : host + port, name + port, encoded ? host + port : null,
            $"{uri.Scheme}://{host}{port}{uri.PathAndQuery}{uri.Fragment}");
    }

    private static string Readable(string host)
    {
        try { return new IdnMapping().GetUnicode(host); }
        // A name that can't be decoded is shown the way it was sent.
        catch (ArgumentException) { return host; }
    }
}

/// <summary>What this person answered about each site since they joined the room.</summary>
internal sealed class RoomSites
{
    private readonly Dictionary<string, bool> answers = new(StringComparer.Ordinal);

    internal bool Allowed(WebSite site) => answers.TryGetValue(site.Key, out var allowed) && allowed;
    internal bool Declined(WebSite site) => answers.TryGetValue(site.Key, out var allowed) && !allowed;
    internal void Remember(WebSite site, bool allow) => answers[site.Key] = allow;
    internal void Forget() => answers.Clear();
}
