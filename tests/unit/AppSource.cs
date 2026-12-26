using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

// Tests that change the app language would otherwise disturb tests that read it.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SideRow.Desktop.Tests;

/// <summary>The app's source files, for checks that nothing in them was forgotten.</summary>
internal static class AppSource
{
    internal static readonly string Folder = Path.GetFullPath(Path.Combine(Here(), "../../../src/SideRow.Desktop"));

    internal static string[] Matches(string pattern, params string[] kinds) =>
        (kinds.Length > 0 ? kinds : ["*.axaml", "*.cs"])
            .SelectMany(kind => Directory.EnumerateFiles(Folder, kind, SearchOption.AllDirectories))
            .Where(file => !Path.GetRelativePath(Folder, file).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), pattern).Select(match => match.Groups[1].Value)).ToArray();

    private static string Here([CallerFilePath] string path = "") => path;
}
