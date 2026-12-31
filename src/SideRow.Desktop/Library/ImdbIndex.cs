using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SideRow.Desktop;

internal sealed record ImdbTitle(int Number, bool Series, string Title, string OriginalTitle, int? Year, double Rating, int Votes, string[] Genres)
{
    public string Id => "tt" + Number.ToString("0000000", CultureInfo.InvariantCulture);
    /// <summary>Films made for the cinema come before TV films and videos of the same name and year.</summary>
    public bool Cinema { get; init; }
}

/// <summary>
/// IMDb's rated films and series in one file on this computer, sorted by title so that a lookup reads a few
/// records. SideRow writes the file from the public datasets. IMDb's data is never part of SideRow itself.
/// </summary>
/// <remarks>
/// Layout, little-endian: magic (8 bytes), number of titles (int), number of keys (int), position of the keys (long),
/// records, then per key the hash of a normalized title (ulong) and the position of its record (uint), sorted by hash.
/// Last come the ratings of episodes, when the person wants them: one ulong each, sorted. See EpisodeKey.
/// </remarks>
internal sealed class ImdbIndex : IDisposable
{
    private static readonly byte[] Magic = "SRIMDB02"u8.ToArray();
    private const int HeaderSize = 24, MaxRecord = 4096;
    // The order is part of the file format.
    public static readonly string[] GenreNames =
    [
        "Action", "Adult", "Adventure", "Animation", "Biography", "Comedy", "Crime", "Documentary", "Drama", "Family", "Fantasy",
        "Film-Noir", "Game-Show", "History", "Horror", "Music", "Musical", "Mystery", "News", "Reality-TV", "Romance", "Sci-Fi",
        "Short", "Sport", "Talk-Show", "Thriller", "War", "Western"
    ];

    private readonly FileStream file;
    private readonly ulong[] hashes;
    private readonly uint[] positions;
    private readonly long end, episodes;
    public int Titles { get; }

    private ImdbIndex(FileStream file, int titles, ulong[] hashes, uint[] positions, long end) =>
        (this.file, Titles, this.hashes, this.positions, this.end, episodes) = (file, titles, hashes, positions, end, end + hashes.Length * 12L);

    public static ImdbIndex Open(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not an IMDb index.");
            int titles = reader.ReadInt32(), keys = reader.ReadInt32();
            var start = reader.ReadInt64();
            if (titles < 0 || keys < 0 || start < HeaderSize || start + keys * 12L is var keysEnd && (keysEnd > file.Length || (file.Length - keysEnd) % 8 != 0)) throw new InvalidDataException("The IMDb index is damaged.");
            file.Position = start;
            var bytes = reader.ReadBytes(checked(keys * 12));
            var hashes = new ulong[keys];
            var positions = new uint[keys];
            for (var i = 0; i < keys; i++)
            {
                hashes[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * 12));
                positions[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 12 + 8));
            }
            return new(file, titles, hashes, positions, start);
        }
        catch { file.Dispose(); throw; }
    }

    public void Dispose() => file.Dispose();

    /// <summary>Every title with this exact name, apart from case, accents and punctuation.</summary>
    public List<ImdbTitle> Find(string name)
    {
        var found = new List<ImdbTitle>();
        var key = MediaTitle.Key(name);
        if (key.Length == 0) return found;
        var hash = Hash(key);
        var at = Array.BinarySearch(hashes, hash);
        if (at < 0) return found;
        while (at > 0 && hashes[at - 1] == hash) at--;
        for (; at < hashes.Length && hashes[at] == hash; at++)
        {
            var title = Read(positions[at]);
            // Two names can share a hash.
            if (MediaTitle.Key(title.Title) == key || MediaTitle.Key(title.OriginalTitle) == key) found.Add(title);
        }
        return found;
    }

    // The series takes 31 bits, the season 12, the episode 14 and the rating times ten 7.
    private static ulong EpisodeKey(int series, int season, int episode, int rating) =>
        (ulong)(uint)series << 33 | (ulong)(uint)season << 21 | (ulong)(uint)episode << 7 | (uint)rating;

    /// <summary>The ratings of all episodes of a series, by season and episode number.</summary>
    public Dictionary<(int Season, int Episode), double> Episodes(int series)
    {
        var found = new Dictionary<(int, int), double>();
        ulong At(long i)
        {
            Span<byte> bytes = stackalloc byte[8];
            RandomAccess.Read(file.SafeFileHandle, bytes, episodes + i * 8);
            return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        }
        long low = 0, count = (file.Length - episodes) / 8, high = count;
        for (var first = EpisodeKey(series, 0, 0, 0); low < high;)
        {
            var middle = (low + high) / 2;
            if (At(middle) < first) low = middle + 1; else high = middle;
        }
        for (; low < count && At(low) is var key && (int)(key >> 33) == series; low++)
            found[((int)(key >> 21) & 0xFFF, (int)(key >> 7) & 0x3FFF)] = (key & 0x7F) / 10d;
        return found;
    }

    /// <summary>Makes the index smaller by taking the episodes out of it.</summary>
    public static void RemoveEpisodes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var reader = new BinaryReader(file);
        file.Position = Magic.Length + 4;
        var keys = reader.ReadInt32();
        file.SetLength(reader.ReadInt64() + keys * 12L);
    }

    private ImdbTitle Read(uint position)
    {
        if (position < HeaderSize || position >= end) throw new InvalidDataException("The IMDb index is damaged.");
        var toRead = (int)Math.Min(MaxRecord, end - position);
        var bytes = ArrayPool<byte>.Shared.Rent(toRead);
        try
        {
            var length = RandomAccess.Read(file.SafeFileHandle, bytes.AsSpan(0, toRead), position);
            using var reader = new BinaryReader(new MemoryStream(bytes, 0, length, writable: false), Encoding.UTF8);
            var number = reader.ReadInt32();
            var kind = reader.ReadByte();
            var year = reader.ReadUInt16();
            var rating = reader.ReadByte() / 10d;
            var votes = reader.ReadInt32();
            var genres = reader.ReadUInt32();
            var title = reader.ReadString();
            var original = reader.ReadString();
            return new(number, (kind & 1) != 0, title, original.Length > 0 ? original : title, year == 0 ? null : year, rating, votes,
                GenreNames.Where((_, i) => (genres & 1u << i) != 0).ToArray()) { Cinema = (kind & 2) != 0 };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static ulong Hash(string key)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in key) hash = (hash ^ c) * 1099511628211UL;
        return hash;
    }

    /// <summary>
    /// Finds the title that a file or folder name stands for, or nothing when it could be several. A wrong rating
    /// is worse than none.
    /// </summary>
    public ImdbTitle? Match(MediaTitle name, bool series)
    {
        // A title that ends in a year reads like a title and a year, so the whole text is tried first.
        if (name.Year != null && Clear(Find(name.Whole).Where(t => t.Series == series).ToList()) is { } whole) return whole;
        foreach (var part in name.Name.Split([" aka ", " AKA ", " a.k.a. "], 3, StringSplitOptions.RemoveEmptyEntries))
        {
            var found = Find(part).Where(t => t.Series == series).ToList();
            if (name.Year is not { } year) { if (Clear(found) is { } only) return only; continue; }
            // Festivals and countries can put a film one year apart.
            var near = found.Where(t => t.Year == year).ToList();
            if (near.Count == 0) near = found.Where(t => t.Year is { } y && Math.Abs(y - year) == 1).ToList();
            if (near.OrderByDescending(t => t.Cinema).ThenByDescending(t => t.Votes).FirstOrDefault() is { } best) return best;
        }
        return null;
    }

    /// <summary>Without a year, only a title that is far better known than the others of the same name counts.</summary>
    private static ImdbTitle? Clear(List<ImdbTitle> found)
    {
        var ordered = found.OrderByDescending(t => t.Votes).ToArray();
        return ordered.Length > 0 && ordered[0].Votes >= 1000 && (ordered.Length == 1 || ordered[0].Votes >= ordered[1].Votes * 5L) ? ordered[0] : null;
    }

    /// <summary>Reads title.ratings.tsv. Titles that nobody rated are left out of the index.</summary>
    public static Dictionary<int, (byte Rating, int Votes)> ReadRatings(TextReader source, CancellationToken cancel = default)
    {
        var ratings = new Dictionary<int, (byte, int)>();
        Header(source, "tconst\taverageRating\tnumVotes");
        while (source.ReadLine() is { } line)
        {
            if ((ratings.Count & 0xFFFF) == 0) cancel.ThrowIfCancellationRequested();
            var parts = line.Split('\t');
            if (parts.Length >= 3 && Number(parts[0]) is { } id
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) && rating is > 0 and <= 10
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var votes))
                ratings[id] = ((byte)Math.Round(rating * 10), votes);
        }
        return ratings;
    }

    /// <summary>
    /// Reads title.basics.tsv and, when wanted, title.episode.tsv, and writes the index. Returns the number of titles.
    /// </summary>
    public static int Build(TextReader basics, Dictionary<int, (byte Rating, int Votes)> ratings, string path, CancellationToken cancel = default, Func<TextReader>? episodes = null)
    {
        Header(basics, "tconst\ttitleType\tprimaryTitle\toriginalTitle\tisAdult\tstartYear\tendYear\truntimeMinutes\tgenres");
        var keys = new List<(ulong Hash, uint Position)>();
        var genres = GenreNames.Select((name, i) => (name, i)).ToDictionary(g => g.name, g => 1u << g.i);
        var titles = 0;
        var series = new HashSet<int>();
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        file.Write(new byte[HeaderSize]);
        var writePos = (long)HeaderSize;
        using var record = new MemoryStream(256);
        using var recWriter = new BinaryWriter(record, Encoding.UTF8, leaveOpen: true);
        for (var row = 0; basics.ReadLine() is { } line; row++)
        {
            if ((row & 0xFFFF) == 0) cancel.ThrowIfCancellationRequested();
            var parts = line.Split('\t');
            if (parts.Length < 9 || Kind(parts[1]) is not { } kind || Number(parts[0]) is not { } id || !ratings.TryGetValue(id, out var rated)) continue;
            string title = parts[2], original = parts[3] == title || parts[3] == "\\N" ? "" : parts[3];
            var key = MediaTitle.Key(title);
            if (key.Length == 0 || title.Length > 500 || original.Length > 500) continue;
            var position = checked((uint)writePos);
            record.SetLength(0);
            recWriter.Write(id);
            recWriter.Write(kind);
            recWriter.Write(ushort.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : (ushort)0);
            recWriter.Write(rated.Rating);
            recWriter.Write(rated.Votes);
            recWriter.Write(parts[8].Split(',').Aggregate(0u, (all, name) => all | genres.GetValueOrDefault(name)));
            recWriter.Write(title);
            recWriter.Write(original);
            recWriter.Flush();
            var len = (int)record.Length;
            file.Write(record.GetBuffer(), 0, len);
            writePos += len;
            var hash = Hash(key);
            keys.Add((hash, position));
            if (original.Length > 0 && MediaTitle.Key(original) is { Length: > 0 } other && Hash(other) is var second && second != hash) keys.Add((second, position));
            if ((kind & 1) != 0) series.Add(id);
            titles++;
        }
        if (titles == 0) throw new InvalidDataException("The IMDb data has no titles.");
        keys.Sort();
        using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
        var start = writePos;
        foreach (var (hash, position) in keys) { writer.Write(hash); writer.Write(position); }
        if (episodes != null)
        {
            using var source = episodes();
            foreach (var key in ReadEpisodes(source, ratings, series, cancel)) writer.Write(key);
        }
        writer.Flush();
        file.Position = 0;
        writer.Write(Magic);
        writer.Write(titles);
        writer.Write(keys.Count);
        writer.Write(start);
        writer.Flush();
        return titles;
    }

    private static List<ulong> ReadEpisodes(TextReader source, Dictionary<int, (byte Rating, int Votes)> ratings, HashSet<int> series, CancellationToken cancel)
    {
        Header(source, "tconst\tparentTconst\tseasonNumber\tepisodeNumber");
        var found = new List<ulong>();
        for (var row = 0; source.ReadLine() is { } line; row++)
        {
            if ((row & 0xFFFF) == 0) cancel.ThrowIfCancellationRequested();
            var parts = line.Split('\t');
            if (parts.Length >= 4 && Number(parts[1]) is { } parent && series.Contains(parent) && Number(parts[0]) is { } id && ratings.TryGetValue(id, out var rated)
                && ushort.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var season) && season <= 0xFFF
                && ushort.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var episode) && episode <= 0x3FFF)
                found.Add(EpisodeKey(parent, season, episode, rated.Rating));
        }
        if (found.Count == 0) throw new InvalidDataException("The IMDb data has no episodes.");
        found.Sort();
        return found;
    }

    // Bit 0: a series. Bit 1: a film made for the cinema.
    private static byte? Kind(string type) => type switch
    {
        "movie" => 2,
        "tvMovie" or "video" or "tvSpecial" or "short" or "tvShort" => 0,
        "tvSeries" or "tvMiniSeries" => 1,
        _ => null
    };

    private static int? Number(string id) =>
        id.StartsWith("tt", StringComparison.Ordinal) && int.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static void Header(TextReader source, string expected)
    {
        if (source.ReadLine()?.StartsWith(expected, StringComparison.Ordinal) != true) throw new InvalidDataException("IMDb changed the format of its data.");
    }
}
