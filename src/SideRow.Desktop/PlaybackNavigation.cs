using System.Text.RegularExpressions;

namespace SideRow.Desktop;

internal sealed class SeekHistory(int capacity = 10)
{
    private readonly int _capacity = Math.Max(1, capacity);
    private readonly List<long> _items = [];

    public int Count => _items.Count;

    public void Push(long positionMs)
    {
        var clamped = Math.Max(0, positionMs);
        if (_items.Count > 0 && _items[^1] == clamped) return;
        if (_items.Count >= _capacity)
            _items.RemoveAt(0);
        _items.Add(clamped);
    }

    public bool TryPop(out long positionMs)
    {
        if (_items.Count == 0)
        {
            positionMs = 0;
            return false;
        }
        positionMs = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        return true;
    }

    public void Clear() => _items.Clear();
}

internal readonly record struct ChapterInfo(long StartMs, long EndMs, string Name);

internal static class ChapterNavigation
{
    private static readonly Regex IntroTitleRegex = new(
        @"\b(?:intro|opening|op(?:\s*\d+)?|title\s+sequence|opening\s+credits|credits)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static ChapterInfo[] Build(IEnumerable<(long Time, string Name)> chapters, long durationMs)
    {
        var ordered = chapters
            .Select(c => (Time: Math.Max(0, c.Time), Name: c.Name?.Trim() ?? ""))
            .OrderBy(c => c.Time)
            .ToArray();
        if (ordered.Length == 0) return [];

        var result = new ChapterInfo[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var start = ordered[i].Time;
            var end = i + 1 < ordered.Length
                ? ordered[i + 1].Time
                : Math.Max(start, durationMs);
            var name = ordered[i].Name.Length > 0 ? ordered[i].Name : T("player.chapterNumber", ("number", i + 1));
            result[i] = new ChapterInfo(start, end, name);
        }
        return result;
    }

    internal static ChapterInfo? FindNext(IReadOnlyList<ChapterInfo> chapters, long currentMs)
    {
        for (var i = 0; i < chapters.Count; i++)
        {
            if (chapters[i].StartMs > currentMs + 250)
                return chapters[i];
        }
        return null;
    }

    internal static ChapterInfo? FindPrevious(IReadOnlyList<ChapterInfo> chapters, long currentMs)
    {
        if (chapters.Count == 0) return null;
        var currentIndex = -1;
        for (var i = 0; i < chapters.Count; i++)
        {
            if (chapters[i].StartMs <= currentMs) currentIndex = i;
            else break;
        }
        if (currentIndex <= 0) return chapters[0];
        if (currentMs - chapters[currentIndex].StartMs > 3000)
            return chapters[currentIndex];
        return chapters[currentIndex - 1];
    }

    internal static ChapterInfo? FindIntroChapter(IReadOnlyList<ChapterInfo> chapters, long durationMs)
    {
        if (durationMs <= 0 || chapters.Count == 0) return null;
        var maxStart = (long)(durationMs * 0.25);

        foreach (var ch in chapters)
        {
            if (ch.StartMs < 0 || ch.StartMs > maxStart) continue;
            if (ch.EndMs >= durationMs) continue;
            var length = ch.EndMs - ch.StartMs;
            if (length < 15_000 || length > 210_000) continue;
            if (IntroTitleRegex.IsMatch(ch.Name))
                return ch;
        }
        return null;
    }
}
