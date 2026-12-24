using OnePdf;

namespace OneImage.Pdf.Render;

/// <summary>
/// Reuses the large buffers JPEG samples are decoded into, so that drawing page after page does not leave one behind each time. The
/// buffers are held weakly: they cost no memory once the garbage collector wants it back. A few process-wide slots serve all threads
/// (the shared array pool would keep one for every thread that ever decoded).
/// </summary>
internal static class SampleBuffers
{
    /// <summary>Smaller buffers are cheap to allocate and are not kept.</summary>
    public const int Smallest = 1 << 20;

    private static readonly WeakReference<byte[]?>[] s_slots = [new(null), new(null), new(null), new(null)];

    /// <summary>A buffer of at least <paramref name="length"/> bytes with arbitrary content.</summary>
    public static byte[] Rent(int length)
    {
        if (length >= Smallest)
        {
            lock (s_slots)
            {
                foreach (WeakReference<byte[]?> slot in s_slots)
                {
                    // Not one far larger than needed: it is wanted again for an image of its own size.
                    if (slot.TryGetTarget(out byte[]? buffer) && buffer.Length >= length && buffer.Length / 2 <= length)
                    {
                        slot.SetTarget(null);
                        return buffer;
                    }
                }
            }
        }

        return new byte[length];
    }

    /// <summary>Offers a buffer nothing reads any more.</summary>
    public static void Return(byte[] buffer)
    {
        if (buffer.Length < Smallest)
        {
            return;
        }

        lock (s_slots)
        {
            // An empty slot, else the one with the smallest buffer.
            WeakReference<byte[]?> target = s_slots[0];
            int smallest = int.MaxValue;
            foreach (WeakReference<byte[]?> slot in s_slots)
            {
                int size = slot.TryGetTarget(out byte[]? held) ? held.Length : 0;
                if (size < smallest)
                {
                    (target, smallest) = (slot, size);
                }
            }

            target.SetTarget(buffer);
        }
    }
}

/// <summary>
/// The sample buffers lent to the decoder during one call into OnePDF on this thread. OnePDF converts what the decoder returns into
/// buffers of its own, so when the call comes back the lent ones are free again. A decode made outside such a call (by other users of
/// the decoder registry) gets buffers of its own, which are never reused.
/// </summary>
internal sealed class SampleLease : IDisposable
{
    [ThreadStatic]
    private static SampleLease? t_current;

    private readonly SampleLease? _outer;
    private readonly List<byte[]> _lent = new();

    public SampleLease()
    {
        _outer = t_current;
        t_current = this;
    }

    public static SampleLease? Current => t_current;

    public void Add(byte[] buffer) => _lent.Add(buffer);

    /// <summary>Gives the buffers back, except any that <paramref name="data"/> still reads from.</summary>
    public void Recycle(PdfImageData? data)
    {
        foreach (byte[] buffer in _lent)
        {
            ReadOnlySpan<byte> lent = buffer;
            if (data is null || (!lent.Overlaps(data.Samples.Span) && !(data.Alpha is { } a && lent.Overlaps(a.Values.Span)) && !lent.Overlaps(data.EncodedData.Span)))
            {
                SampleBuffers.Return(buffer);
            }
        }

        _lent.Clear();
    }

    public void Dispose() => t_current = _outer;
}
