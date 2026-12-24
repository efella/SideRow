namespace SideRow.Desktop.Localization;

public sealed record LocaleInfo(string Code, string NativeName, string EnglishName, bool IsRtl)
{
    public string DisplayLabel => $"{NativeName} ({EnglishName})";
    public override string ToString() => DisplayLabel;
}
