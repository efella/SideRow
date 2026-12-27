using System.Diagnostics;
using System.Text.Json;

namespace SideRow.Desktop;

/// <summary>
/// The program that runs the JavaScript of a video page for yt-dlp, which YouTube needs. An installed Deno or Node is
/// used when there is one. Otherwise SideRow can download QuickJS, which is a single small file.
/// </summary>
internal sealed record JsRuntime(string Kind, string Path)
{
    internal const string QuickJsReleaseUrl = "https://api.github.com/repos/quickjs-ng/quickjs/releases/latest";
    private const long MaxSize = 30L << 20;
    // yt-dlp refuses older versions of Node.
    private const int MinNode = 22;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, bool> NodeWorks = [];

    public string Name => Kind switch { "deno" => "Deno", "node" => "Node.js", _ => "QuickJS" };

    internal static string QuickJsAsset => OperatingSystem.IsWindows() ? "qjs-windows-x86_64.exe" : OperatingSystem.IsMacOS() ? "qjs-darwin-arm64" : "qjs-linux-x86_64";
    private static string File(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>Starts Node once to read its version, so call it from a background thread.</summary>
    internal static JsRuntime? Find(string? toolsRoot = null, IEnumerable<string>? searchPaths = null)
    {
        var folders = (searchPaths ?? YtDlpManager.SearchFolders()).ToArray();
        string? In(string name) => folders.Select(folder => System.IO.Path.Combine(folder, File(name))).FirstOrDefault(System.IO.File.Exists);
        if (In("deno") is { } deno) return new("deno", deno);
        if (In("node") is { } node && WorksWithNode(node)) return new("node", node);
        var own = System.IO.Path.Combine(toolsRoot ?? ToolPlatform.ToolsRoot, File("qjs"));
        return System.IO.File.Exists(own) ? new("quickjs", own) : In("qjs") is { } quick ? new("quickjs", quick) : null;
    }

    private static bool WorksWithNode(string path)
    {
        lock (Gate)
        {
            if (NodeWorks.TryGetValue(path, out var known)) return known;
            var works = false;
            try
            {
                var start = ToolPlatform.Start(path);
                start.ArgumentList.Add("--version");
                using var process = ToolPlatform.Run(start);
                if (!process.WaitForExit(5000)) process.Kill();
                else works = Version.TryParse(process.StandardOutput.ReadToEnd().Trim().TrimStart('v'), out var version) && version.Major >= MinNode;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
            return NodeWorks[path] = works;
        }
    }

    /// <summary>Downloads QuickJS from its GitHub releases and checks it against the SHA-256 that GitHub publishes.</summary>
    internal static async Task<string> InstallQuickJs(IProgress<UpdateDownloadProgress>? progress, CancellationToken token,
        HttpClient? client = null, string? toolsRoot = null, Action? onVerifying = null)
    {
        using var release = await YtDlpManager.ReadRelease(QuickJsReleaseUrl, token, client).ConfigureAwait(false);
        var asset = YtDlpManager.Asset(release.RootElement, QuickJsAsset, out var digest)
            ?? throw new InvalidDataException($"The latest QuickJS release has no {QuickJsAsset}.");
        if (digest == null) throw new UpdateChecksumException(Localization.Loc.Instance["url.errorToolChecksum"]);
        return await YtDlpManager.DownloadTool(asset, digest, System.IO.Path.Combine(toolsRoot ?? ToolPlatform.ToolsRoot, File("qjs")), MaxSize, progress, token, client, onVerifying).ConfigureAwait(false);
    }
}
