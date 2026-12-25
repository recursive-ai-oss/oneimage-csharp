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
/// <see cref="ImageEngine.ReleaseCachedMemory"/>, and after a collection that finds the machine short of memory.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
internal sealed class ReleasablePool<T> : ArrayPool<T>
{
    public const int SharedLength = 1 << 16;
    private const int MinShift = 17;
    private const int MaxShift = 27;

    private readonly System.Collections.Concurrent.ConcurrentQueue<T[]>[] _queues = new System.Collections.Concurrent.ConcurrentQueue<T[]>[MaxShift - MinShift + 1];
    private readonly long _maxPooledElements;
    private long _pooledElements;

    public ReleasablePool(long maxPooledElements)
    {
        _maxPooledElements = maxPooledElements;
        for (int i = 0; i < _queues.Length; i++)
        {
            _queues[i] = new();
        }

        CachedMemory.Register(Trim);
        _ = new PressureTrim(this);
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

        _queues[System.Numerics.BitOperations.Log2((uint)length) - MinShift].Enqueue(array);
    }

    public void Trim()
    {
        foreach (var queue in _queues)
        {
            while (queue.TryDequeue(out T[]? idle))
            {
                Interlocked.Add(ref _pooledElements, -idle.Length);
            }
        }
    }

    // Unreachable from the start, so its finalizer runs after a collection, and again after each later one of its generation.
    private sealed class PressureTrim(ReleasablePool<T> pool)
    {
        ~PressureTrim()
        {
            GCMemoryInfo memory = GC.GetGCMemoryInfo();
            if (memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes)
            {
                pool.Trim();
            }

            GC.ReRegisterForFinalize(this);
        }
    }
}
