using System.Buffers;

namespace OneImage;

/// <summary>
/// The array pool the library rents scratch buffers from, one per element type: a <see cref="ReleasablePool{T}"/>. The indirection
/// also lets tests substitute a pool that poisons returned arrays and reports writes after a return and double returns.
/// </summary>
internal static class Pools<T>
{
    /// <summary>Gets or sets the pool; only tests replace it.</summary>
    public static ArrayPool<T> Pool { get; set; } = new ReleasablePool<T>(typeof(T) == typeof(byte) ? 128L << 20 : 16L << 20);
}

/// <summary>
/// Arrays of up to <see cref="SharedLength"/> elements come from the shared pool. Larger ones are kept here, because what the shared
/// pool holds cannot be let go of from outside, and after decoding large pictures that is a lot of memory. These are dropped by
/// <see cref="ImageEngine.ReleaseCachedMemory"/>, after a collection that finds the machine short of memory, and, like the shared
/// pool's, once they have gone unused for a while: collections look at them, no timer does.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
internal sealed class ReleasablePool<T> : ArrayPool<T>
{
    public const int SharedLength = 1 << 16;
    private const int MinShift = 17;
    private const int MaxShift = 27;

    /// <summary>An array nobody has needed for this long (and at most twice as long) goes at the next collection that looks.</summary>
    public const long IdleMilliseconds = 30_000;

    private readonly System.Collections.Concurrent.ConcurrentQueue<T[]>[] _queues = new System.Collections.Concurrent.ConcurrentQueue<T[]>[MaxShift - MinShift + 1];
    private readonly long _maxPooledElements;
    private long _pooledElements;
    private readonly int[] _count = new int[MaxShift - MinShift + 1];
    private readonly int[] _unused = new int[MaxShift - MinShift + 1]; // the fewest idle since the last look: nobody needed those
    private long _lookedAt = Environment.TickCount64;

    public ReleasablePool(long maxPooledElements)
    {
        _maxPooledElements = maxPooledElements;
        for (int i = 0; i < _queues.Length; i++)
        {
            _queues[i] = new();
        }

        CachedMemory.Register(Trim);
        _ = new Collected(this);
    }

    /// <summary>Gets the elements held idle here (diagnostics).</summary>
    public long PooledElements => Interlocked.Read(ref _pooledElements);

    public override T[] Rent(int minimumLength)
    {
        if (minimumLength <= SharedLength)
        {
            return Shared.Rent(minimumLength);
        }

        if (minimumLength > 1 << MaxShift)
        {
            return GC.AllocateUninitializedArray<T>(minimumLength);
        }

        int shift = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)minimumLength - 1);
        if (_queues[shift - MinShift].TryDequeue(out T[]? pooled))
        {
            Interlocked.Add(ref _pooledElements, -pooled.Length);
            int left = Interlocked.Decrement(ref _count[shift - MinShift]);
            if (left < Volatile.Read(ref _unused[shift - MinShift]))
            {
                Volatile.Write(ref _unused[shift - MinShift], left);
            }

            return pooled;
        }

        return GC.AllocateUninitializedArray<T>(1 << shift);
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        ArgumentNullException.ThrowIfNull(array);
        int length = array.Length;
        if (length <= SharedLength)
        {
            Shared.Return(array, clearArray);
            return;
        }

        if (length > 1 << MaxShift || !System.Numerics.BitOperations.IsPow2(length))
        {
            return;
        }

        if (Interlocked.Add(ref _pooledElements, length) > _maxPooledElements)
        {
            Interlocked.Add(ref _pooledElements, -length);
            return;
        }

        if (clearArray)
        {
            Array.Clear(array);
        }

        int index = System.Numerics.BitOperations.Log2((uint)length) - MinShift;
        _queues[index].Enqueue(array);
        Interlocked.Increment(ref _count[index]);
    }

    /// <summary>
    /// Drops the arrays that stayed idle since the previous look, if that was long enough ago. Returns and rentals running at the
    /// same time can only make it keep or drop an array more than it should, which costs memory or an allocation, nothing else.
    /// </summary>
    /// <param name="now">The time, as <see cref="Environment.TickCount64"/> counts it.</param>
    public void Age(long now)
    {
        long last = Volatile.Read(ref _lookedAt);
        if (now - last < IdleMilliseconds || Interlocked.CompareExchange(ref _lookedAt, now, last) != last)
        {
            return;
        }

        for (int i = 0; i < _queues.Length; i++)
        {
            for (int n = Volatile.Read(ref _unused[i]); n > 0 && Drop(i); n--)
            {
            }

            Volatile.Write(ref _unused[i], Volatile.Read(ref _count[i]));
        }
    }

    public void Trim()
    {
        for (int i = 0; i < _queues.Length; i++)
        {
            while (Drop(i))
            {
            }
        }
    }

    private bool Drop(int index)
    {
        if (!_queues[index].TryDequeue(out T[]? idle))
        {
            return false;
        }

        Interlocked.Add(ref _pooledElements, -idle.Length);
        Interlocked.Decrement(ref _count[index]);
        return true;
    }

    // Unreachable from the start, so its finalizer runs after a collection, and again after each later one of its generation.
    private sealed class Collected(ReleasablePool<T> pool)
    {
        ~Collected()
        {
            GCMemoryInfo memory = GC.GetGCMemoryInfo();
            if (memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes)
            {
                pool.Trim();
            }
            else
            {
                pool.Age(Environment.TickCount64);
            }

            GC.ReRegisterForFinalize(this);
        }
    }
}
