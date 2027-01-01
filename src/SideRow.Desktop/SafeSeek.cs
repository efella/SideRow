namespace SideRow.Desktop;

/// <summary>Which parts of the video everyone can jump to without waiting for a download.</summary>
internal static class SafeSeek
{
    /// <summary>Less than this much video ahead pauses the room, so it doesn't count. See <c>CheckBuffer</c>.</summary>
    internal const long MarginMs = 10_000;

    /// <summary>What one person has downloaded, in bytes of the video.</summary>
    internal sealed record Have(long Size, long[][] Ranges)
    {
        internal bool IsValid
        {
            get
            {
                long from = 0;
                foreach (var range in Ranges)
                {
                    if (range is not { Length: 2 } || range[0] < from || range[1] <= range[0] || range[1] > Size) return false;
                    from = range[1];
                }
                return Size > 0;
            }
        }
    }

    /// <summary>The parts that all of them have, as fractions of the video.</summary>
    /// <remarks>A place in the file is only roughly a place in time, so each part loses the margin at both ends.</remarks>
    internal static (double Start, double End)[] Everyone(IReadOnlyCollection<Have> people, long durationMs)
    {
        if (durationMs <= 0) return [];
        var margin = (double)MarginMs / durationMs;
        List<(double Start, double End)> common = [(0, 1)];
        foreach (var person in people)
        {
            var own = person.Ranges.Select(r => (
                Start: r[0] == 0 ? 0 : (double)r[0] / person.Size + margin,
                End: r[1] == person.Size ? 1 : (double)r[1] / person.Size - margin)).ToArray();
            common = common.SelectMany(a => own.Select(b => (Start: Math.Max(a.Start, b.Start), End: Math.Min(a.End, b.End))))
                .Where(r => r.Start < r.End).ToList();
        }
        return common.ToArray();
    }
}
