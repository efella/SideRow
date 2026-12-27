using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SideRow.Desktop;

/// <summary>A title and year read from the name of a file or folder.</summary>
/// <param name="Whole">The same text with the year left in, for titles that end in one, such as "Wonder Woman 1984".</param>
internal readonly record struct MediaTitle(string Name, int? Year, string Whole)
{
    private static readonly Regex YearPattern = new(@"(?<![\p{L}\p{N}])(?:19|20)[0-9]{2}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant);
    private static readonly Regex Edition = new(
        @"(?:[\s\-([{]+(?:extended|unrated|uncut|remastered|theatrical|imax|criterion|limited|director'?s|final|special|edition|version|cut))+[\s)\]}]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly char[] Edges = [' ', '.', '-', '_', ',', '(', ')', '[', ']', '{', '}'];

    public static MediaTitle Read(string text, int? latestYear = null)
    {
        text = text.Replace('_', ' ').Trim();
        var latest = latestYear ?? DateTime.UtcNow.Year + 1;
        // The last year counts: in "2001 A Space Odyssey 1968" and "2012 2009" the first is part of the title.
        var year = YearPattern.Matches(text).LastOrDefault(m => m.Index > 0 && int.Parse(m.Value, CultureInfo.InvariantCulture) <= latest);
        var whole = WithoutEdition(text);
        if (year == null) return new(whole, null, whole);
        var name = WithoutEdition(text[..year.Index]);
        return name.Length == 0 ? new(whole, null, whole) : new(name, int.Parse(year.Value, CultureInfo.InvariantCulture), whole);
    }

    private static string WithoutEdition(string text)
    {
        text = text.Trim(Edges);
        var rest = Edition.Replace(text, "").Trim(Edges);
        return rest.Length > 0 ? rest : text;
    }

    /// <summary>
    /// The form in which titles are compared and searched: no case, accents or punctuation. A file name can hold
    /// none of the marks that a title has.
    /// </summary>
    public static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        void Space() { if (result.Length > 0 && result[^1] != ' ') result.Append(' '); }
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (c is '\'' or '’' or '‘' or '`' or 'ʼ' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (c == '&') { Space(); result.Append("and "); }
            else if (!char.IsLetterOrDigit(c) && !char.IsSurrogate(c)) Space();
            else _ = char.ToLowerInvariant(c) switch
            {
                'ı' => result.Append('i'),
                'ß' => result.Append("ss"),
                'æ' => result.Append("ae"),
                'œ' => result.Append("oe"),
                'ø' => result.Append('o'),
                'ł' => result.Append('l'),
                'đ' => result.Append('d'),
                var letter => result.Append(letter)
            };
        }
        return result.ToString().TrimEnd();
    }

    /// <summary>For comparing titles. File names often leave out the "&amp;" of a title.</summary>
    public static string Key(string text)
    {
        var all = Normalize(text);
        var words = string.Join(' ', all.Split(' ').Where(word => word != "and"));
        return words.Length > 0 ? words : all;
    }
}
