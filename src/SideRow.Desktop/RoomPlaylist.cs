using System.Text.Json;

namespace SideRow.Desktop;

internal sealed record PlaylistItemMeta(
    string Id,
    string Title,
    long DurationMs = 0,
    string FileHash = "",
    long Size = 0,
    string Url = "");

internal sealed record PlaylistSyncState(
    long Revision,
    int ActiveIndex,
    PlaylistItemMeta[] Items);

internal static class RoomPlaylistManager
{
    public const int MaxItems = 128;
    public const int MaxIdLength = 32;
    public const int MaxTitleLength = 160;
    public const int MaxPayloadBytes = 20480;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool CanMutate(bool inRoom, bool isHost, bool hostOnly) =>
        !inRoom || isHost || !hostOnly;

    public static string NewItemId() => Guid.NewGuid().ToString("N")[..12];

    public static PlaylistItemMeta SanitizeItem(PlaylistItemMeta item)
    {
        var id = string.IsNullOrWhiteSpace(item.Id) ? NewItemId() : item.Id.Trim();
        if (id.Length > MaxIdLength) id = id[..MaxIdLength];
        var title = SanitizeTitle(item.Title);
        if (title.Length == 0) title = "Untitled";
        var duration = Math.Max(0, item.DurationMs);
        var size = Math.Max(0, item.Size);
        var hash = IsValidHash(item.FileHash) ? item.FileHash.ToUpperInvariant() : "";
        var url = "";
        if (!string.IsNullOrWhiteSpace(item.Url) && UrlPlayback.TryNormalizeUrl(item.Url, out _, out var normalizedUrl, out _))
            url = normalizedUrl;
        return new PlaylistItemMeta(id, title, duration, hash, size, url);
    }

    public static bool IsValidHash(string? hash) =>
        hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    public static string SanitizeTitle(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var chars = raw.Normalize(System.Text.NormalizationForm.FormC)
            .Where(c => !char.IsControl(c) && c is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
            .Take(MaxTitleLength)
            .ToArray();
        return new string(chars).Trim();
    }

    public static PlaylistSyncState AddItems(PlaylistSyncState state, IEnumerable<PlaylistItemMeta> additions)
    {
        var list = new List<PlaylistItemMeta>(state.Items);
        var seenIds = new HashSet<string>(list.Select(x => x.Id), StringComparer.Ordinal);
        foreach (var raw in additions)
        {
            if (list.Count >= MaxItems) break;
            var item = SanitizeItem(raw);
            if (!seenIds.Add(item.Id))
                item = item with { Id = NewItemId() };
            seenIds.Add(item.Id);
            list.Add(item);
        }
        var active = list.Count == 0 ? -1 : Math.Clamp(state.ActiveIndex, -1, list.Count - 1);
        return new PlaylistSyncState(state.Revision + 1, active, list.ToArray());
    }

    public static PlaylistSyncState RemoveAt(PlaylistSyncState state, int index)
    {
        if ((uint)index >= state.Items.Length) return state;
        var list = state.Items.ToList();
        list.RemoveAt(index);
        var active = state.ActiveIndex;
        if (list.Count == 0) active = -1;
        else if (active == index) active = Math.Min(index, list.Count - 1);
        else if (active > index) active--;
        return new PlaylistSyncState(state.Revision + 1, active, list.ToArray());
    }

    public static PlaylistSyncState Move(PlaylistSyncState state, int fromIndex, int toIndex)
    {
        if ((uint)fromIndex >= state.Items.Length || (uint)toIndex >= state.Items.Length || fromIndex == toIndex)
            return state;
        var list = state.Items.ToList();
        var item = list[fromIndex];
        list.RemoveAt(fromIndex);
        list.Insert(toIndex, item);

        var active = state.ActiveIndex;
        if (active == fromIndex) active = toIndex;
        else if (fromIndex < active && toIndex >= active) active--;
        else if (fromIndex > active && toIndex <= active) active++;
        return new PlaylistSyncState(state.Revision + 1, active, list.ToArray());
    }

    public static PlaylistSyncState SetActive(PlaylistSyncState state, int index)
    {
        var active = (uint)index < state.Items.Length ? index : -1;
        if (active == state.ActiveIndex) return state;
        return state with { Revision = state.Revision + 1, ActiveIndex = active };
    }

    public static PlaylistSyncState Clear(PlaylistSyncState state) =>
        state.Items.Length == 0 ? state : new PlaylistSyncState(state.Revision + 1, -1, []);

    public static PlaylistSyncState? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxPayloadBytes) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<PlaylistSyncState>(json, JsonOptions);
            if (parsed?.Items == null || parsed.Items.Length > MaxItems) return null;
            var items = parsed.Items.Select(SanitizeItem).ToArray();
            var active = parsed.ActiveIndex >= -1 && parsed.ActiveIndex < items.Length ? parsed.ActiveIndex : -1;
            return new PlaylistSyncState(Math.Max(0, parsed.Revision), active, items);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PlaylistSyncState? FromJsonElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        return Deserialize(el.GetRawText());
    }

    public static string Serialize(PlaylistSyncState state) =>
        JsonSerializer.Serialize(state, JsonOptions);

    public static string SerializeItems(PlaylistItemMeta[] items) =>
        JsonSerializer.Serialize(items, JsonOptions);

    public static PlaylistItemMeta[]? DeserializeItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxPayloadBytes) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<PlaylistItemMeta[]>(json, JsonOptions);
            if (parsed == null || parsed.Length > MaxItems) return null;
            return parsed.Select(SanitizeItem).ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
