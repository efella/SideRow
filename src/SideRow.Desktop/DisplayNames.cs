namespace SideRow.Desktop;

/// <summary>The name shown to other people in a room.</summary>
internal static class DisplayNames
{
    /// <summary>The same rules as the room engine and chat. An empty name becomes the fallback, normally the system user name.</summary>
    public static string Clean(string? text, string? fallback = null) =>
        RoomChat.SanitizeSender(text, fallback ?? RoomChat.SanitizeSender(new AppPreferences().DisplayName));

    /// <summary>Tells the room engine about a new name. The engine passes it on to everyone.</summary>
    public static object Announcement(string name) => new { op = "name", name };

    /// <summary>The letter in the round badge.</summary>
    public static string Initial(string name)
    {
        var text = System.Globalization.StringInfo.GetNextTextElement(name.TrimStart());
        return text.Length == 0 ? "?" : text.ToUpperInvariant();
    }
}
