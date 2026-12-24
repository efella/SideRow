using System.Diagnostics;
using System.Xml.Linq;
using SkiaSharp;

namespace SideRow.Desktop;

internal static class MacIconCheck
{
    internal static void Bundle(string app)
    {
        var contents = Path.Combine(Path.GetFullPath(app), "Contents");
        var entries = XDocument.Load(Path.Combine(contents, "Info.plist")).Root!.Element("dict")!;
        string Value(string key) => entries.Elements("key").Single(k => k.Value == key)
            .ElementsAfterSelf().First().Value;
        var version = typeof(App).Assembly.GetName().Version!.ToString(3);
        if (Value("CFBundleShortVersionString") != version ||
            Value("CFBundleIdentifier") != "com.efella.siderow" ||
            Value("CFBundleExecutable") != "SideRow.Desktop" ||
            !File.Exists(Path.Combine(contents, "MacOS", Value("CFBundleExecutable"))) ||
            Value("CFBundleIconFile") != "SideRow.icns")
            throw new Exception($"Incorrect bundle metadata for SideRow {version}");

        var icon = Path.Combine(contents, "Resources", Value("CFBundleIconFile"));
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var set = Path.Combine(temp.FullName, "SideRow.iconset");
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/iconutil")
                { ArgumentList = { "-c", "iconset", icon, "-o", set } })!;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new Exception("Cannot extract " + icon);
            foreach (var size in new[] {16, 32, 128, 256, 512})
            foreach (var scale in new[] {1, 2})
            {
                var file = $"icon_{size}x{size}{(scale == 2 ? "@2x" : "")}.png";
                using var image = SKBitmap.Decode(Path.Combine(set, file));
                var pixels = size * scale;
                if (image == null || image.Width != pixels || image.Height != pixels ||
                    image.GetPixel(pixels * 3 / 8, pixels / 2) is not { Alpha: > 200, Red: > 190, Green: > 110, Blue: < 100 } ||
                    image.GetPixel(pixels / 2, pixels / 8).Red > 70)
                    throw new Exception("Invalid app mark in " + file);
            }
            Console.WriteLine($"Verified SideRow {version} bundle and all ten icon representations");
        }
        finally { temp.Delete(true); }
    }
}
