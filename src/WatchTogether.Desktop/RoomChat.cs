using System.Text;

namespace WatchTogether.Desktop;

internal sealed record ChatMessage(
    string SenderId,
    string SenderName,
    string Text,
    bool IsPing,
    long ReceivedAtMs,
    long SentAtUtcMs);

internal static class RoomChat
{
    public const int MaxMessageLength = 240;
    public const int MaxSenderLength = 32;
    public const int MaxOverlayMessages = 4;
    public const int MaxHistoryMessages = 40;
    public const int RateLimitMaxMessages = 5;
    public const int RateLimitWindowMs = 4000;
    public const int OverlayFadeMs = 6000;

    public static readonly string[] QuickPings = ["Wait", "Ready", "Haha", "Nice"];

    public static string SanitizeText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(Math.Min(raw.Length, MaxMessageLength));
        foreach (var ch in raw)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
                continue;
            }
            if (char.IsControl(ch) || IsBidiOverride(ch))
                continue;
            sb.Append(ch);
        }
        var trimmed = sb.ToString().Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.Length <= MaxMessageLength) return trimmed;
        var cut = MaxMessageLength;
        if (char.IsHighSurrogate(trimmed[cut - 1]))
            cut--;
        return trimmed[..cut].TrimEnd();
    }

    public static string SanitizeSender(string? raw, string fallback = "Viewer")
    {
        if (string.IsNullOrEmpty(raw)) return fallback;
        var sb = new StringBuilder(Math.Min(raw.Length, MaxSenderLength));
        foreach (var ch in raw.Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(ch) || IsBidiOverride(ch))
                continue;
            sb.Append(ch);
        }
        var trimmed = sb.ToString().Trim();
        if (trimmed.Length == 0) return fallback;
        if (trimmed.Length <= MaxSenderLength) return trimmed;
        var cut = MaxSenderLength;
        if (char.IsHighSurrogate(trimmed[cut - 1]))
            cut--;
        return trimmed[..cut].TrimEnd();
    }

    private static bool IsBidiOverride(char ch) =>
        ch is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
}

internal sealed class ChatRateLimiter
{
    private readonly int maxMessages;
    private readonly int windowMs;
    private readonly Dictionary<string, Queue<long>> buckets = new(StringComparer.Ordinal);

    public ChatRateLimiter(
        int maxMessages = RoomChat.RateLimitMaxMessages,
        int windowMs = RoomChat.RateLimitWindowMs)
    {
        this.maxMessages = maxMessages;
        this.windowMs = windowMs;
    }

    public bool TryConsume(string peerKey, long nowMs)
    {
        if (!buckets.TryGetValue(peerKey, out var queue))
        {
            queue = new Queue<long>(maxMessages);
            buckets[peerKey] = queue;
        }
        while (queue.Count > 0 && nowMs - queue.Peek() >= windowMs)
            queue.Dequeue();
        if (queue.Count >= maxMessages)
            return false;
        queue.Enqueue(nowMs);
        return true;
    }

    public void Remove(string peerKey) => buckets.Remove(peerKey);

    public void Clear() => buckets.Clear();
}

internal sealed class RoomChatLog
{
    private readonly List<ChatMessage> messages = [];
    public int Count => messages.Count;
    public IReadOnlyList<ChatMessage> Messages => messages;

    public void Add(ChatMessage message)
    {
        messages.Add(message);
        if (messages.Count > RoomChat.MaxHistoryMessages)
            messages.RemoveRange(0, messages.Count - RoomChat.MaxHistoryMessages);
    }

    public ChatMessage[] RecentForOverlay(long nowMonoMs, long fadeWindowMs = RoomChat.OverlayFadeMs)
    {
        var active = new List<ChatMessage>(RoomChat.MaxOverlayMessages);
        for (var i = messages.Count - 1; i >= 0 && active.Count < RoomChat.MaxOverlayMessages; i--)
        {
            var m = messages[i];
            if (nowMonoMs - m.ReceivedAtMs < fadeWindowMs)
                active.Add(m);
            else
                break;
        }
        active.Reverse();
        return active.ToArray();
    }

    public void Clear() => messages.Clear();
}
