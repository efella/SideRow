using System.Text;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private static void CheckSubtitleCache()
    {
        var fixtureDirectory = Directory.CreateTempSubdirectory("WatchTogether-subtitle-checks-").FullName;
        try
        {
            const string turkish = "1\r\n00:00:00,000 --> 00:00:02,000\r\nÇığ, İŞ, ölü\r\n";
            const string western = "1\n00:00:00,000 --> 00:00:02,000\nCafé, déjà vu, “touché”\n";
            const string icelandic = "1\n00:00:00,000 --> 00:00:02,000\nÞjóð\n";
            var cp1254 = CodePagesEncodingProvider.Instance.GetEncoding(1254)!;
            var cp1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
            var turkishBytes = cp1254.GetBytes(turkish);
            var turkishPath = Write("turkish.srt", turkishBytes);
            var westernPath = Write("western.srt", cp1252.GetBytes(western));
            var ambiguousPath = Write("ambiguous.srt", cp1252.GetBytes(icelandic));
            var unicode = Encoding.BigEndianUnicode;
            var unicodePath = Write("unicode.ass", [.. unicode.GetPreamble(), .. unicode.GetBytes(turkish)]);
            var utf8Path = Write("utf8.srt", new UTF8Encoding(false).GetBytes(turkish));
            var utf8BomPath = Write("utf8-bom.vtt", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(turkish)]);

            var cache = new SubtitleCache();
            string converted;
            using (cache)
            {
                converted = cache.ForPlayback(turkishPath, "tr");
                if (converted == turkishPath || !File.ReadAllBytes(converted).SequenceEqual(Encoding.UTF8.GetBytes(turkish)))
                    throw new Exception("CP1254 subtitle was not converted to UTF-8.");
                if (cache.ForPlayback(turkishPath, "und") != converted)
                    throw new Exception("CP1254 auto detection and Turkish language produced duplicate cache files.");
                if (File.ReadAllText(cache.ForPlayback(westernPath, "und"), Encoding.UTF8) != western)
                    throw new Exception("CP1252 subtitle was decoded incorrectly.");
                if (File.ReadAllText(cache.ForPlayback(unicodePath, "und"), Encoding.UTF8) != turkish)
                    throw new Exception("BOM-marked UTF-16 subtitle was decoded incorrectly.");
                if (cache.ForPlayback(utf8Path, "tr") != utf8Path || cache.ForPlayback(utf8BomPath, "und") != utf8BomPath)
                    throw new Exception("Valid UTF-8 subtitle was unnecessarily copied.");

                cache.CodePage = 1252;
                if (File.ReadAllText(cache.ForPlayback(ambiguousPath, "tr"), Encoding.UTF8) != icelandic)
                    throw new Exception("The subtitle code page override was ignored.");
                if (!File.ReadAllBytes(turkishPath).SequenceEqual(turkishBytes))
                    throw new Exception("Subtitle conversion modified the original file.");
            }
            if (File.Exists(converted) || Directory.Exists(Path.GetDirectoryName(converted)))
                throw new Exception("The subtitle cache was not cleaned up.");
        }
        finally
        {
            Directory.Delete(fixtureDirectory, recursive: true);
        }

        string Write(string name, byte[] bytes)
        {
            var path = Path.Combine(fixtureDirectory, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }
    }
}
