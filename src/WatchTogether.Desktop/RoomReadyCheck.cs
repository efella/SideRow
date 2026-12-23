namespace WatchTogether.Desktop;

internal enum ReadyReplyState
{
    Pending = 0,
    Ready = 1,
    NotYet = 2
}

internal readonly record struct ReadyReplyResult(bool Changed, bool AllReady);
internal readonly record struct ReadyDepartResult(bool Changed, bool AllReady, bool CancelledEmpty);

internal sealed class ReadyCheckTracker
{
    public const int TimeoutMs = 35_000;

    public bool Active { get; private set; }
    public string CheckId { get; private set; } = "";
    public long ExpiresAtUtcMs { get; private set; }
    public long DeadlineMonoMs { get; private set; }
    public string HostPeerId { get; private set; } = "";
    public Dictionary<string, ReadyReplyState> GuestStates { get; } = new(StringComparer.Ordinal);

    public int ReadyCount => (Active ? 1 : 0) + GuestStates.Values.Count(s => s == ReadyReplyState.Ready);
    public int TotalCount => (Active ? 1 : 0) + GuestStates.Count;

    public bool Start(
        string hostPeerId,
        IEnumerable<string> connectedGuestIds,
        long nowMonoMs,
        long nowUtcMs,
        string? checkIdOverride = null)
    {
        Reset();
        var ids = connectedGuestIds
            .Where(id => !string.IsNullOrEmpty(id) && id != hostPeerId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
            return false;

        Active = true;
        HostPeerId = hostPeerId;
        CheckId = string.IsNullOrWhiteSpace(checkIdOverride)
            ? Guid.NewGuid().ToString("N")
            : checkIdOverride;
        DeadlineMonoMs = nowMonoMs + TimeoutMs;
        ExpiresAtUtcMs = nowUtcMs + TimeoutMs;
        foreach (var id in ids)
            GuestStates[id] = ReadyReplyState.Pending;
        return true;
    }

    public ReadyReplyResult RecordReply(string checkId, string guestId, bool ready)
    {
        if (!Active || checkId != CheckId || !GuestStates.ContainsKey(guestId))
            return new(false, false);

        var next = ready ? ReadyReplyState.Ready : ReadyReplyState.NotYet;
        var changed = GuestStates[guestId] != next;
        GuestStates[guestId] = next;
        var allReady = GuestStates.Count > 0 && GuestStates.Values.All(s => s == ReadyReplyState.Ready);
        if (allReady)
            Reset();
        return new(changed || allReady, allReady);
    }

    public ReadyDepartResult RemoveGuest(string guestId)
    {
        if (!Active || !GuestStates.Remove(guestId))
            return new(false, false, false);

        if (GuestStates.Count == 0)
        {
            Reset();
            return new(true, false, true);
        }

        if (GuestStates.Values.All(s => s == ReadyReplyState.Ready))
        {
            Reset();
            return new(true, true, false);
        }

        return new(true, false, false);
    }

    public bool CheckTimeout(long nowMonoMs)
    {
        if (!Active || nowMonoMs < DeadlineMonoMs)
            return false;
        Reset();
        return true;
    }

    public void Cancel() => Reset();

    public void Reset()
    {
        Active = false;
        CheckId = "";
        ExpiresAtUtcMs = 0;
        DeadlineMonoMs = 0;
        HostPeerId = "";
        GuestStates.Clear();
    }

    public string SerializeStates()
    {
        if (!Active) return "";
        var entries = new List<string>(1 + GuestStates.Count);
        if (!string.IsNullOrEmpty(HostPeerId))
            entries.Add($"{HostPeerId}=R");
        foreach (var (id, state) in GuestStates.OrderBy(kv => kv.Key, StringComparer.Ordinal).Take(15))
        {
            var code = state switch
            {
                ReadyReplyState.Ready => "R",
                ReadyReplyState.NotYet => "N",
                _ => "W"
            };
            entries.Add($"{id}={code}");
        }
        return string.Join(';', entries);
    }

    public static Dictionary<string, ReadyReplyState> ParseStates(string? raw)
    {
        var result = new Dictionary<string, ReadyReplyState>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return result;
        foreach (var token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0 || eq != token.Length - 2) continue;
            var id = token[..eq];
            if (id.Length is 0 or > 64) continue;
            var state = token[^1] switch
            {
                'R' => ReadyReplyState.Ready,
                'N' => ReadyReplyState.NotYet,
                'W' => ReadyReplyState.Pending,
                _ => (ReadyReplyState?)null
            };
            if (state.HasValue)
                result[id] = state.Value;
        }
        return result;
    }
}
