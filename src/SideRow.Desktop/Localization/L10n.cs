global using static SideRow.Desktop.Localization.L10n;

namespace SideRow.Desktop.Localization;

internal static class L10n
{
    /// <summary>The text for a key in the current language, with its placeholders filled in.</summary>
    public static string T(string key, params (string Name, object? Value)[] values) => Loc.Instance.Format(key, values);
}
