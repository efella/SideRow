using System.Globalization;

namespace SideRow.Desktop;

internal sealed record TrackLanguage(string Code, string Name)
{
    public override string ToString() => Code == "und" ? Name : $"{Name} ({Code})";

    static TrackLanguage Undefined { get; } = new("und", T("mediaInfo.unknownLanguage"));
    internal static readonly TrackLanguage[] Choices = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Where(c => c.Name != "" && c.TwoLetterISOLanguageName.Length == 2 && !c.Name.Contains('-'))
        .Select(c => new TrackLanguage(c.ThreeLetterISOLanguageName, c.EnglishName))
        .DistinctBy(l => l.Code).OrderBy(l => l.Name).Prepend(Undefined).ToArray();

    internal static TrackLanguage Find(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code == "und") return Undefined;
        var iso = Sidecar.LanguageCode(code);
        var key = iso is "und" or "off" ? code.ToLowerInvariant() : EpisodeEmbedQueue.Language(iso);
        return Choices.FirstOrDefault(l => l.Code == key) ?? new(key, T("mediaInfo.unknownLanguage"));
    }

    internal static string Title(string path)
    {
        var ep = Episode.Parse(path);
        if (ep.Token != "") return ep.Series == "" ? ep.Token : $"{ep.Series} — {ep.Token}";
        return ep.Title == "" ? Path.GetFileNameWithoutExtension(path) : ep.Title;
    }
}
