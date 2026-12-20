using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private async Task CheckFormats()
    {
        if (peer != null)
            throw new InvalidOperationException("Run the format checks outside room playback.");

        string[] formats = ["mov", "m4v", "webm", "avi", "ts"];
        var fixtureDirectory = Path.GetFullPath("artifacts/formats");
        for (var index = 0; index < formats.Length; index++)
        {
            var format = formats[index];
            var stem = $"Studio.S01E{index + 1:00}";
            var path = Path.Combine(fixtureDirectory, $"{stem}.{format}");
            var subtitle = Path.Combine(fixtureDirectory, $"{stem}.tr.srt");
            if (!PickerPatterns(false).Contains("*."+format) || !IsMovie(path) || !IsMovie(Path.ChangeExtension(path, format.ToUpperInvariant())))
                throw new InvalidOperationException($"Recognition failed for .{format} or its uppercase form.");
            if (!Sidecar.Find(path).Any(match => match.Path == subtitle && match.Language == "tr"))
                throw new InvalidOperationException($"Turkish sidecar discovery failed for .{format}.");

            var item = await StorageProvider.TryGetFileFromPathAsync(path)
                ?? throw new FileNotFoundException("Generate the media fixtures with tests/Make-FormatFixtures.ps1.", path);
            OpenFiles([item]);
            await Until(() => movie == path && player.State == VLCState.Paused, $".{format} paused on load");
            if (queue.Length!=formats.Length || currentIndex!=index || !sidecars.Contains(subtitle))
                throw new InvalidOperationException($"Opening .{format} did not attach the discovered subtitle.");

            await Task.Delay(350);
            Toggle();
            await Until(() => player.IsPlaying && player.Time > 500 && player.VoutCount > 0 && player.IsSeekable && player.SpuCount>=2,
                $".{format} video output and seekability");
            VerifyEmbedded();
            Toggle();
            await Until(() => player.State == VLCState.Paused, $".{format} pause");
        }
    }
}
