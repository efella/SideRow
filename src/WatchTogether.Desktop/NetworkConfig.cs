namespace WatchTogether.Desktop;

internal static class NetworkConfig
{
    public static bool IsValidHostPort(int port) =>
        port == 0 || port is >= 1024 and <= 65535;

    public static bool TryNormalizeRelayUrl(string? raw, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0)
            return true;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length > 0 ||
            uri.Fragment.Length > 0)
        {
            error = "Enter an HTTPS relay URL (or http://localhost for local testing) without credentials or a fragment.";
            return false;
        }

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        var isLocalHttp = uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
        if (!isHttps && !isLocalHttp)
        {
            error = "Custom relay URL must use https:// (or http://localhost for local testing).";
            return false;
        }

        normalized = uri.AbsoluteUri;
        return true;
    }
}
