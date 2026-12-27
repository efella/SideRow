using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace SideRow.Desktop;

internal sealed record LetterboxdFilm(string Name, int? Year, bool Watched = false, bool Watchlist = false, double? Rating = null);

/// <summary>What was read from the ZIP that Letterboxd's own data export gives. It stays on this computer.</summary>
internal sealed record LetterboxdData(int Version, long Imported, LetterboxdFilm[] Films)
{
    private const long MaxFile = 64 << 20;
    private Dictionary<string, LetterboxdFilm[]>? byName;

    /// <summary>Reads the three lists. Throws <see cref="InvalidDataException"/> when the ZIP has none of them.</summary>
    public static LetterboxdData Import(Stream zip, long now)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        var films = new Dictionary<(string, int?), LetterboxdFilm>();
        var any = false;
        void Read(string name, Func<LetterboxdFilm, Func<string, string>, LetterboxdFilm> apply)
        {
            // The export also has older copies in folders such as "deleted".
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return;
            if (entry.Length > MaxFile) throw new InvalidDataException(name + " is too large.");
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var rows = Csv(reader);
            var header = rows.FirstOrDefault() ?? [];
            if (Array.IndexOf(header, "Name") < 0 || Array.IndexOf(header, "Year") < 0) throw new InvalidDataException(name + " is not a Letterboxd list.");
            any = true;
            foreach (var row in rows)
            {
                string Cell(string column) => Array.IndexOf(header, column) is var i and >= 0 && i < row.Length ? row[i].Trim() : "";
                if (Cell("Name") is not { Length: > 0 } title) continue;
                int? year = int.TryParse(Cell("Year"), NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? y : null;
                var key = (title, year);
                films[key] = apply(films.GetValueOrDefault(key) ?? new(title, year), Cell);
            }
        }
        Read("watched.csv", (film, _) => film with { Watched = true });
        Read("ratings.csv", (film, cell) => film with
        {
            Watched = true,
            Rating = double.TryParse(cell("Rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var stars) && stars is > 0 and <= 5 ? stars : film.Rating
        });
        Read("watchlist.csv", (film, _) => film with { Watchlist = true });
        if (!any) throw new InvalidDataException("This is not a Letterboxd export.");
        return new(1, now, films.Values.ToArray());
    }

    public LetterboxdFilm? Match(string name, int? year)
    {
        byName ??= Films.GroupBy(f => MediaTitle.Key(f.Name)).Where(g => g.Key.Length > 0).ToDictionary(g => g.Key, g => g.ToArray());
        if (!byName.TryGetValue(MediaTitle.Key(name), out var found)) return null;
        if (year == null) return found.Length == 1 ? found[0] : null;
        return found.FirstOrDefault(f => f.Year == year) ?? found.FirstOrDefault(f => f.Year is { } y && Math.Abs(y - year.Value) == 1);
    }

    public static LetterboxdData? Load(string path)
    {
        try { return JsonSerializer.Deserialize<LetterboxdData>(File.ReadAllText(path)) is { Films: not null } data ? data : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Titles can hold commas, quotes and line breaks, which CSV puts inside quotes.</summary>
    internal static IEnumerable<string[]> Csv(TextReader source)
    {
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (int c; (c = source.Read()) >= 0;)
        {
            if (quoted)
            {
                if (c != '"') cell.Append((char)c);
                else if (source.Peek() == '"') cell.Append((char)source.Read());
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                if (row.Count > 1 || row[0].Length > 0) yield return row.ToArray();
                row.Clear();
            }
            else if (c != '\r') cell.Append((char)c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); yield return row.ToArray(); }
    }
}
