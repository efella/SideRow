namespace WatchTogether.Desktop;

internal sealed record EpisodeSelection(int[] Indices, long Bytes)
{
    internal bool CanSend => Indices.Length is > 0 and <= 128 && Bytes is > 0 and <= 549755813888;
    internal bool Contiguous => Indices.Length > 0 && Indices[^1] - Indices[0] + 1 == Indices.Length;

    internal static EpisodeSelection From(long[] sizes, IEnumerable<int> selected)
    {
        var ordered = selected.Where(i => (uint)i < sizes.Length && sizes[i] > 0).Distinct().Order().ToArray();
        return new(ordered, ordered.Sum(i => sizes[i]));
    }

    internal static EpisodeSelection Next(long[] sizes, int start, int count) =>
        From(sizes, Enumerable.Range(0, sizes.Length).Skip(start).Take(Math.Clamp(count, 0, 128)));

    internal static bool CanSendNext(bool connected, bool allowed, bool local, bool partnerHas, bool busy) =>
        connected && allowed && local && !partnerHas && !busy;
}
