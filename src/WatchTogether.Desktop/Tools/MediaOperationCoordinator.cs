namespace WatchTogether.Desktop;

// UI-thread only. A real media change supersedes any decoder-only reload.
internal sealed class MediaOperationCoordinator
{
    private readonly Queue<Frame> pending = new();
    public long Generation { get; private set; }
    public int PendingCount => pending.Count;
    public bool Busy { get; private set; }

    public void ChangeMedia()
    {
        Generation++;
        Busy = false;
        pending.Clear();
    }

    public long BeginReload()
    {
        if (Busy) throw new InvalidOperationException("Decoder reload already in progress.");
        Busy = true;
        return ++Generation;
    }

    public bool Defer(Frame frame)
    {
        if (pending.Count >= 64) return false;
        pending.Enqueue(frame);
        return true;
    }

    public Frame[] Finish(long generation)
    {
        if (generation != Generation) return [];
        Busy = false;
        var frames = pending.ToArray();
        pending.Clear();
        return frames;
    }
}
