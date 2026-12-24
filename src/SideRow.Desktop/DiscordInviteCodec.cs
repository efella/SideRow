using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal enum DiscordInviteUnavailableReason
{
    None = 0,
    InvalidInvite,
    LocalOnly,
    CustomRelayTooLong
}

internal sealed record DiscordInviteCompactResult(
    string? CompactCode,
    string RoomId,
    long ExpiresMs,
    DiscordInviteUnavailableReason Reason);

internal sealed record DiscordValidatedInvite(
    string RoomId,
    long ExpiresMs,
    string Relay,
    bool IsCompact);

internal static class DiscordInviteCodec
{
    public const string Sr1Prefix = "SR1-";
    public const int ShortCodeLength = 12;
    public const int MaxFullLength = 2048;
    public const int MaxCompactLength = 128;
    public const int CoreBytes = 69;
    public const int MaxRelayBytes = 23;
    public const int MaxRawBytes = 93;

    private const byte VersionMask = 0x07;
    private const byte Version1 = 0x01;
    private const byte FlagHasCustomRelay = 0x08;
    private const byte FlagRelayIsHttpLoopback = 0x10;
    private const byte ReservedMask = 0xE0;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex Base64UrlPattern = new("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex Hex64Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex ShortCodePattern = new("^[0-9A-HJKMNP-TV-Z]{12}$", RegexOptions.CultureInvariant);
    private static readonly Regex RedactPattern = new(@"(SR1-)[A-Za-z0-9_-]+", RegexOptions.CultureInvariant);

    public static bool TryNormalizeShortCode(string? input, out string formatted, out string raw)
    {
        formatted = "";
        raw = "";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var sb = new StringBuilder(ShortCodeLength);
        foreach (var ch in input.Trim())
        {
            if (ch == '-' || char.IsWhiteSpace(ch)) continue;
            var upper = char.ToUpperInvariant(ch);
            upper = upper switch
            {
                'I' or 'L' => '1',
                'O' => '0',
                _ => upper
            };
            sb.Append(upper);
            if (sb.Length > ShortCodeLength) return false;
        }

        if (sb.Length != ShortCodeLength) return false;
        var candidate = sb.ToString();
        if (!ShortCodePattern.IsMatch(candidate)) return false;
        raw = candidate;
        formatted = $"{candidate[..4]}-{candidate[4..8]}-{candidate[8..12]}";
        return true;
    }

    public static bool IsShortCode(string? input) => TryNormalizeShortCode(input, out _, out _);

    public static bool IsSupportedJoinCode(string? input)
    {
        var trimmed = input?.Trim() ?? "";
        if (IsShortCode(trimmed)) return true;
        return trimmed.StartsWith(Sr1Prefix, StringComparison.Ordinal) && trimmed.Length <= MaxFullLength;
    }

    public static DiscordInviteCompactResult TryCompact(string? fullCode, bool local)
    {
        if (!TryDecodeFull(fullCode, out var roomId, out var keyHex, out var expiresMs, out var relay))
            return new DiscordInviteCompactResult(null, "", 0, DiscordInviteUnavailableReason.InvalidInvite);

        var expiresSecLong = expiresMs / 1000L;
        if (expiresSecLong <= 0 || expiresSecLong > uint.MaxValue)
            return new DiscordInviteCompactResult(null, roomId, 0, DiscordInviteUnavailableReason.InvalidInvite);

        var expiresSec = (uint)expiresSecLong;
        var normalizedExpiresMs = expiresSec * 1000L;

        if (local)
            return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.LocalOnly);

        byte flags = Version1;
        byte[]? relayBytes = null;
        if (!string.IsNullOrEmpty(relay))
        {
            if (!NetworkConfig.TryNormalizeRelayUrl(relay, out var normalizedRelay, out _) || normalizedRelay.Length == 0)
                return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.InvalidInvite);

            bool isHttp;
            string stripped;
            if (normalizedRelay.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                isHttp = true;
                stripped = normalizedRelay["http://".Length..];
            }
            else if (normalizedRelay.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                isHttp = false;
                stripped = normalizedRelay["https://".Length..];
            }
            else
            {
                return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.InvalidInvite);
            }

            if (stripped.EndsWith('/'))
                stripped = stripped[..^1];

            if (stripped.Length == 0)
                return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.InvalidInvite);

            relayBytes = StrictUtf8.GetBytes(stripped);
            if (relayBytes.Length == 0 || relayBytes.Length > MaxRelayBytes)
                return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.CustomRelayTooLong);

            flags |= FlagHasCustomRelay;
            if (isHttp)
                flags |= FlagRelayIsHttpLoopback;
        }

        var rawLength = relayBytes == null ? CoreBytes : CoreBytes + 1 + relayBytes.Length;
        if (rawLength > MaxRawBytes)
            return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.CustomRelayTooLong);

        var buffer = new byte[rawLength];
        buffer[0] = flags;
        Convert.FromHexString(roomId).CopyTo(buffer.AsSpan(1, 32));
        Convert.FromHexString(keyHex).CopyTo(buffer.AsSpan(33, 32));
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(65, 4), expiresSec);
        if (relayBytes != null)
        {
            buffer[69] = (byte)relayBytes.Length;
            relayBytes.CopyTo(buffer.AsSpan(70, relayBytes.Length));
        }

        var compact = Sr1Prefix + EncodeBase64Url(buffer);
        if (compact.Length > MaxCompactLength)
            return new DiscordInviteCompactResult(null, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.CustomRelayTooLong);

        return new DiscordInviteCompactResult(compact, roomId, normalizedExpiresMs, DiscordInviteUnavailableReason.None);
    }

    public static bool TryValidate(string? code, long nowMs) =>
        TryValidate(code, nowMs, out _);

    public static bool TryValidate(string? code, long nowMs, out DiscordValidatedInvite? result)
    {
        result = null;
        if (string.IsNullOrEmpty(code) || !code.StartsWith(Sr1Prefix, StringComparison.Ordinal))
            return false;

        if (code.Length <= MaxCompactLength)
            return TryDecodeCompact(code, nowMs, out result);

        if (code.Length <= MaxFullLength)
        {
            if (!TryDecodeFull(code, out var roomId, out _, out var expiresMs, out var relay))
                return false;
            if (expiresMs <= nowMs)
                return false;
            result = new DiscordValidatedInvite(roomId, expiresMs, relay, IsCompact: false);
            return true;
        }

        return false;
    }

    public static string Redact(string? text) =>
        string.IsNullOrEmpty(text) ? "" : RedactPattern.Replace(text, "$1[redacted]");

    private static bool TryDecodeCompact(string code, long nowMs, out DiscordValidatedInvite? result)
    {
        result = null;
        if (code.Length > MaxCompactLength)
            return false;

        var body = code[Sr1Prefix.Length..];
        if (!TryDecodeBase64UrlStrict(body, out var raw))
            return false;

        if (raw.Length < CoreBytes || raw.Length > MaxRawBytes)
            return false;

        var flags = raw[0];
        if ((flags & VersionMask) != Version1 || (flags & ReservedMask) != 0)
            return false;

        var hasCustomRelay = (flags & FlagHasCustomRelay) != 0;
        var isHttp = (flags & FlagRelayIsHttpLoopback) != 0;
        if (!hasCustomRelay && isHttp)
            return false;

        var expiresSec = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(65, 4));
        var expiresMs = (long)expiresSec * 1000L;
        if (expiresMs <= nowMs)
            return false;

        var relay = "";
        if (hasCustomRelay)
        {
            if (raw.Length < CoreBytes + 2)
                return false;

            var relayLen = raw[69];
            if (relayLen < 1 || relayLen > MaxRelayBytes || raw.Length != CoreBytes + 1 + relayLen)
                return false;

            string stripped;
            try
            {
                stripped = StrictUtf8.GetString(raw, 70, relayLen);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            if (stripped.Length == 0 || stripped.Contains("://", StringComparison.Ordinal))
                return false;

            var candidate = (isHttp ? "http://" : "https://") + stripped;
            if (!NetworkConfig.TryNormalizeRelayUrl(candidate, out var normalized, out _))
                return false;

            var normalizedIsHttp = normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            if (normalizedIsHttp != isHttp)
                return false;

            relay = normalized;
        }
        else if (raw.Length != CoreBytes)
        {
            return false;
        }

        var roomId = Convert.ToHexStringLower(raw.AsSpan(1, 32));
        result = new DiscordValidatedInvite(roomId, expiresMs, relay, IsCompact: true);
        return true;
    }

    private static bool TryDecodeFull(
        string? code,
        out string roomId,
        out string keyHex,
        out long expiresMs,
        out string relay)
    {
        roomId = "";
        keyHex = "";
        expiresMs = 0;
        relay = "";

        if (string.IsNullOrEmpty(code) || !code.StartsWith(Sr1Prefix, StringComparison.Ordinal) || code.Length > MaxFullLength)
            return false;

        var body = code[Sr1Prefix.Length..];
        if (!TryDecodeBase64UrlStrict(body, out var raw))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("room", out var roomEl) || roomEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("key", out var keyEl) || keyEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("expires", out var expiresEl) || expiresEl.ValueKind != JsonValueKind.Number ||
                !root.TryGetProperty("addrs", out var addrsEl) || addrsEl.ValueKind != JsonValueKind.Array)
                return false;

            var roomRaw = roomEl.GetString() ?? "";
            var keyRaw = keyEl.GetString() ?? "";
            if (!Hex64Pattern.IsMatch(roomRaw) || !Hex64Pattern.IsMatch(keyRaw))
                return false;

            if (!expiresEl.TryGetInt64(out var parsedExpires) || parsedExpires <= 0)
                return false;

            if (addrsEl.GetArrayLength() > 10)
                return false;

            var parsedRelay = "";
            if (root.TryGetProperty("relay", out var relayEl) && relayEl.ValueKind != JsonValueKind.Null)
            {
                if (relayEl.ValueKind != JsonValueKind.String)
                    return false;
                var rawRelay = relayEl.GetString() ?? "";
                if (rawRelay.Length > 0)
                {
                    if (!NetworkConfig.TryNormalizeRelayUrl(rawRelay, out var normalizedRelay, out _))
                        return false;
                    parsedRelay = normalizedRelay;
                }
            }

            roomId = roomRaw;
            keyHex = keyRaw;
            expiresMs = parsedExpires;
            relay = parsedRelay;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string EncodeBase64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecodeBase64UrlStrict(string body, out byte[] decoded)
    {
        decoded = [];
        if (body.Length == 0 || body.Length % 4 == 1 || !Base64UrlPattern.IsMatch(body))
            return false;

        var padded = body.Replace('-', '+').Replace('_', '/');
        padded += (body.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            _ => ""
        };

        try
        {
            decoded = Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return false;
        }

        // Canonical check rejects non-zero trailing pad bits.
        return string.Equals(EncodeBase64Url(decoded), body, StringComparison.Ordinal);
    }
}
