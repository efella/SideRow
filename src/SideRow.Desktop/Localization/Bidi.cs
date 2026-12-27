using System.Text.RegularExpressions;

namespace SideRow.Desktop.Localization;

/// <summary>Invisible marks that keep Latin words and the punctuation around them in order inside Arabic and Urdu text.</summary>
internal static partial class Bidi
{
    private const char LeftToRightMark = '\u200E', RightToLeftMark = '\u200F';

    // "... VPN." needs a mark after the full stop, or the full stop is drawn on the wrong side of the word.
    [GeneratedRegex("(?<=[A-Za-z0-9)%][.!?:…]+)$")]
    private static partial Regex EndsWithLatinWord();

    // "https://…" needs a mark after its last sign, or the slashes are drawn in front of it.
    [GeneratedRegex("https?://[!-~]*…?")]
    private static partial Regex Address();

    // "4 ms" and "+50 ms" need marks around them, or the unit is drawn in front of the number.
    // So does "+1.2" before a unit in Arabic letters, or its sign is drawn behind it.
    [GeneratedRegex(@"(?<![\w.,+\-−\u200E])[+\-−]?\d[\d.,]*[ \u00A0]?(?:ms|s|B|[KMGT]iB|kHz|fps|kbps|Mbps|dB)(?:/s)?(?!\w)|(?<![\w.,\u200E])[+\-−]\d[\d.,]*(?=[ \u00A0]\p{IsArabic})")]
    private static partial Regex Measurement();

    public static string Mark(string text)
    {
        text = Address().Replace(text, m => m.Value + LeftToRightMark);
        text = Measurement().Replace(text, m => LeftToRightMark + m.Value + RightToLeftMark);
        return EndsWithLatinWord().Replace(text, RightToLeftMark.ToString());
    }
}
