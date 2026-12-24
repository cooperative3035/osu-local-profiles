namespace OsuLocalProfiles;

/// <summary>
/// Gives memory back to the system once the app has gone quiet. The runtime keeps what a burst of
/// work needed (indexing beatmaps, recalculating pp, an import or export) in case of another, and an
/// app that then waits hours for the next play would sit on it for nothing.
/// </summary>
internal sealed class IdleMemory : IDisposable
{
    /// <summary>How often it looks, which is also how long the app must have been quiet.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /// <summary>Allocated since the last time memory was given back, before doing it again is worth a pause.</summary>
    public const long Worth = 24L * 1024 * 1024;

    /// <summary>Allocating less than this between two looks counts as quiet.</summary>
    public const long Quiet = 2L * 1024 * 1024;

    private readonly Timer timer;
    private long lastSeen;
    private long lastTrim;

    public IdleMemory()
    {
        timer = new Timer(_ => Look(), null, Every, Every);
    }

    /// <summary>Whether memory should be given back now, from the bytes allocated so far, at the last look and at the last trim.</summary>
    public static bool Due(long allocated, long lastSeen, long lastTrim) =>
        allocated - lastSeen < Quiet && allocated - lastTrim >= Worth;

    private void Look()
    {
        var allocated = GC.GetTotalAllocatedBytes();
        if (Due(allocated, lastSeen, lastTrim))
        {
            // Compacting stops the app for a few milliseconds, which nothing is waiting on by then.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            lastTrim = allocated;
        }
        lastSeen = allocated;
    }

    public void Dispose() => timer.Dispose();
}
