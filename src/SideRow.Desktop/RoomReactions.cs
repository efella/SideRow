namespace SideRow.Desktop;

internal static class RoomReactions
{
    public const int RateLimitMax = 3;
    public const int RateLimitWindowMs = 2000;
    public const int MaxConcurrentActive = 24;
    public const long FloatDurationMs = 2600;

    public static readonly string[] AllowedEmojis = ["😂", "🔥", "😱", "❤️", "👏", "💀"];

    private static readonly HashSet<string> AllowedSet = new(AllowedEmojis, StringComparer.Ordinal);

    public static bool IsAllowedEmoji(string? emoji) =>
        !string.IsNullOrEmpty(emoji) && AllowedSet.Contains(emoji);
}

internal sealed class ReactionRateLimiter
{
    private readonly int maxReactions;
    private readonly int windowMs;
    private readonly Dictionary<string, Queue<long>> buckets = new(StringComparer.Ordinal);

    public ReactionRateLimiter(
        int maxReactions = RoomReactions.RateLimitMax,
        int windowMs = RoomReactions.RateLimitWindowMs)
    {
        this.maxReactions = maxReactions;
        this.windowMs = windowMs;
    }

    public bool TryConsume(string peerKey, long nowMs)
    {
        if (!buckets.TryGetValue(peerKey, out var queue))
        {
            queue = new Queue<long>(maxReactions);
            buckets[peerKey] = queue;
        }
        while (queue.Count > 0 && nowMs - queue.Peek() >= windowMs)
            queue.Dequeue();
        if (queue.Count >= maxReactions)
            return false;
        queue.Enqueue(nowMs);
        return true;
    }

    public void Remove(string peerKey) => buckets.Remove(peerKey);

    public void Clear() => buckets.Clear();
}
