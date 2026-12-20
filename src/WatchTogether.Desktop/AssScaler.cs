using System.Globalization;
using System.Text.RegularExpressions;

namespace WatchTogether.Desktop;

internal static class AssScaler
{
    private static readonly Regex Lines = new(@"[^\r\n]+");
    private static readonly Regex OverrideBlocks = new(@"\{[^{}]*\}");
    private static readonly Regex AbsoluteFontSizes = new(@"(?<tag>\\fs[ \t]*)(?<size>[0-9]+(?:\.[0-9]+)?)(?![0-9.])");
    private static readonly Regex StyleFontSize = new(@"^(?<leading>[ \t]*)(?<size>[0-9]+(?:\.[0-9]+)?)(?<trailing>[ \t]*)$");

    public static string Scale(string text, int percent)
    {
        if (percent == 100)
            return text;

        var section = string.Empty;
        var fontSizeField = 2;
        var textField = 9;
        var textIsLast = true;
        return Lines.Replace(text, match =>
        {
            var line = match.Value;
            var trimmed = line.Trim().TrimStart('\uFEFF');
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                section = trimmed.ToLowerInvariant();
                fontSizeField = 2;
                textField = 9;
                textIsLast = true;
                return line;
            }

            var colon = line.IndexOf(':');
            if (colon < 0)
                return line;

            var key = line[..colon].Trim();
            var isStyles = section is "[v4 styles]" or "[v4+ styles]" or "[v4++ styles]";
            if (key.Equals("Format", StringComparison.OrdinalIgnoreCase))
            {
                var fields = line[(colon + 1)..].Split(',', StringSplitOptions.TrimEntries);
                if (isStyles)
                    fontSizeField = Array.FindIndex(fields, field => field.Equals("Fontsize", StringComparison.OrdinalIgnoreCase));
                if (section == "[events]")
                {
                    textField = Array.FindIndex(fields, field => field.Equals("Text", StringComparison.OrdinalIgnoreCase));
                    textIsLast = textField == fields.Length - 1;
                }
                return line;
            }

            if (isStyles && key.Equals("Style", StringComparison.OrdinalIgnoreCase))
            {
                return ReplaceField(line, colon + 1, fontSizeField, false, value =>
                    StyleFontSize.Replace(value, size => size.Groups["leading"].Value
                        + ScaleNumber(size.Groups["size"].Value, percent) + size.Groups["trailing"].Value));
            }

            if (section == "[events]" && key.Equals("Dialogue", StringComparison.OrdinalIgnoreCase))
            {
                return ReplaceField(line, colon + 1, textField, textIsLast, value =>
                    OverrideBlocks.Replace(value, block => AbsoluteFontSizes.Replace(block.Value, size =>
                        size.Groups["tag"].Value + ScaleNumber(size.Groups["size"].Value, percent))));
            }
            return line;
        });
    }

    private static string ReplaceField(string line, int start, int index, bool remainder, Func<string, string> replace)
    {
        if (index < 0)
            return line;

        for (var field = 0; field < index; field++)
        {
            var comma = line.IndexOf(',', start);
            if (comma < 0)
                return line;
            start = comma + 1;
        }

        var end = remainder ? line.Length : line.IndexOf(',', start);
        if (end < 0)
            end = line.Length;
        return line[..start] + replace(line[start..end]) + line[end..];
    }

    private static string ScaleNumber(string value, int percent)
    {
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size)
            || size <= 0 || percent <= 0)
            return value;

        try
        {
            return (size * (percent / 100m)).ToString("0.############################", CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            return value;
        }
    }
}
