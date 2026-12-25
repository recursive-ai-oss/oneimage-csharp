namespace OneImage;

/// <summary>
/// Everything the library and its companion packages keep only so that the next call is faster: idle pools, per-thread working
/// memory and caches that no living object owns. <see cref="Release"/> (public as <see cref="ImageEngine.ReleaseCachedMemory"/>)
/// lets go of all of it. A new static cache has to be listed there, or register itself with <see cref="Register"/>.
/// </summary>
internal static class CachedMemory
{
    private static readonly object s_gate = new();
    private static readonly List<Action> s_releasers = [];
    private static readonly List<WeakReference<IThreadSlot>> s_slots = [];
    private static int s_pruneAt = 64;
    private static int s_generation;

    /// <summary>
    /// Gets the number of releases so far. A pooled buffer rented before the latest release is left to the collector when it
    /// comes back, so that what finalizers return after a release does not fill the pools again.
    /// </summary>
    public static int Generation => Volatile.Read(ref s_generation);

    /// <summary>Adds the release of a cache that lives in another package; call it once per cache.</summary>
    /// <param name="release">Empties the cache. It must be safe from any thread while the cache is in use.</param>
    public static void Register(Action release)
    {
        lock (s_gate)
        {
            s_releasers.Add(release);
        }
    }

    /// <summary>Creates the calling thread's slot for something it keeps between calls; store it in a <c>[ThreadStatic]</c> field.</summary>
    /// <typeparam name="T">What is kept.</typeparam>
    /// <returns>An empty slot.</returns>
    public static ThreadSlot<T> NewSlot<T>()
        where T : class
    {
        var slot = new ThreadSlot<T>();
        lock (s_gate)
        {
            // Slots of threads that have ended are collected; their entries go once the list has doubled.
            if (s_slots.Count >= s_pruneAt)
            {
                s_slots.RemoveAll(static w => !w.TryGetTarget(out _));
                s_pruneAt = Math.Max(64, s_slots.Count * 2);
            }

            s_slots.Add(new WeakReference<IThreadSlot>(slot));
        }

        return slot;
    }

    public static void Release()
    {
        Interlocked.Increment(ref s_generation);

        // Tile caches first: the tiles they let go of must not be pooled again (they are older than this release).
        TileCache.Global.Clear();
        TileCache.Streaming.Clear();
        PooledTileStore.Instance.Trim();
        FloatScratch.Trim();
        SpillEpochs.Trim();
        Drawing.RasterScratch.Trim();
        Codecs.Jpeg.JpegEncodeSession.TrimPools();
        WeightTable.Trim();
        ColorTransform.Trim();
        Ops.Quantize.ColorQuantizer.Trim();

        Action[] releasers;
        lock (s_gate)
        {
            foreach (WeakReference<IThreadSlot> weak in s_slots)
            {
                if (weak.TryGetTarget(out IThreadSlot? slot))
                {
                    slot.Clear();
                }
            }

            releasers = [.. s_releasers];
        }

        foreach (Action release in releasers)
        {
            release();
        }
    }
}

internal interface IThreadSlot
{
    void Clear();
}

/// <summary>
/// What one thread keeps for its next call, held where another thread can let go of it. Only the owning thread fills the slot. Read
/// <see cref="Value"/> once into a local and use the local: a release may empty the slot at any moment.
/// </summary>
/// <typeparam name="T">What is kept.</typeparam>
internal sealed class ThreadSlot<T> : IThreadSlot
    where T : class
{
    public T? Value;

    public void Clear() => Volatile.Write(ref Value, null);
}
