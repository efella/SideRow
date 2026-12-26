namespace SideRow.Desktop;

/// <summary>
/// How long one room connection has been silent. Short gaps are common on Wi-Fi and usually heal by
/// themselves, so playback carries on through them and only a longer one counts as a lost connection.
/// </summary>
internal sealed class ReconnectGrace
{
    /// <summary>Everyone in a room says something at least once a second. Twice that is a gap.</summary>
    public const int QuietMs = 2000;
    /// <summary>Counted from the last message, whether or not the connection was closed meanwhile.</summary>
    public const int LimitMs = 5000;

    private long since = -1;
    private bool expired;

    /// <summary>The other side is silent, but not for long enough to interrupt anyone.</summary>
    public bool Waiting => since >= 0 && !expired;

    /// <summary>Starts waiting if an open connection has gone silent.</summary>
    public void Check(long now, long lastHeard)
    {
        if (since < 0 && now - lastHeard >= QuietMs) since = lastHeard;
    }

    /// <summary>Starts waiting because the connection closed.</summary>
    public void Drop(long lastHeard)
    {
        if (since < 0) since = lastHeard;
    }

    /// <summary>True once, when the time is up.</summary>
    public bool Expire(long now)
    {
        if (!Waiting || now - since < LimitMs) return false;
        expired = true;
        return true;
    }

    public void Recover()
    {
        since = -1;
        expired = false;
    }

    /// <summary>
    /// After a reconnect, whether the host's state is what this player is already doing. If so it only
    /// needs the usual small drift correction, not a pause and a seek.
    /// </summary>
    public static bool AlreadyInStep(Frame state, bool running, double rate, bool busy) =>
        !busy && !state.Holding && state.Playing == running && state.Rate == rate;
}
