using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace SideRow.Desktop;

/// <summary>Reaction pictures from Fluent Emoji. Text emoji look different on every system, and Windows draws them without color here.</summary>
internal static class ReactionIcon
{
    // The room messages still carry the emoji itself, so 1.0 understands them.
    internal static readonly Dictionary<string, (string File, string LabelKey)> All = new()
    {
        ["😂"] = ("laugh", "reactions.laugh"),
        ["🔥"] = ("fire", "reactions.fire"),
        ["😱"] = ("shock", "reactions.shock"),
        ["❤️"] = ("heart", "reactions.heart"),
        ["👏"] = ("clap", "reactions.clap"),
        ["💀"] = ("skull", "reactions.skull")
    };

    private static readonly Dictionary<string, Bitmap> Loaded = [];

    public static Image Create(string emoji, double size)
    {
        if (!Loaded.TryGetValue(emoji, out var bitmap))
        {
            using var stream = AssetLoader.Open(new Uri($"avares://SideRow.Desktop/Assets/Reactions/{All[emoji].File}.png"));
            Loaded[emoji] = bitmap = new Bitmap(stream);
        }
        var image = new Image { Source = bitmap, Width = size, Height = size };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        return image;
    }
}
