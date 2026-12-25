namespace OneImage;

/// <summary>The standard definitions of the reconstruction kernels.</summary>
internal static class FilterFunctions
{
    /// <summary>Half-width of the filter's support in output-scale units.</summary>
    public static double Support(ResamplingFilter filter) => filter switch
    {
        ResamplingFilter.Nearest or ResamplingFilter.Box => 0.5,
        ResamplingFilter.Bilinear => 1,
        ResamplingFilter.Lanczos5 => 5,
        ResamplingFilter.Lanczos8 => 8,
        ResamplingFilter.Hermite => 1,
        ResamplingFilter.Lanczos3 or ResamplingFilter.Welch => 3,
        _ => 2,
    };

    /// <summary>Language-neutral name of a filter, used in op descriptors.</summary>
    public static string Name(ResamplingFilter f) => f switch
    {
        ResamplingFilter.Nearest => "nearest",
        ResamplingFilter.Box => "box",
        ResamplingFilter.Bilinear => "bilinear",
        ResamplingFilter.CatmullRom => "catmull-rom",
        ResamplingFilter.Mitchell => "mitchell",
        ResamplingFilter.Lanczos2 => "lanczos2",
        ResamplingFilter.Lanczos3 => "lanczos3",
        ResamplingFilter.Hermite => "hermite",
        ResamplingFilter.Lanczos5 => "lanczos5",
        ResamplingFilter.Lanczos8 => "lanczos8",
        ResamplingFilter.Robidoux => "robidoux",
        ResamplingFilter.RobidouxSharp => "robidoux-sharp",
        ResamplingFilter.Spline => "spline",
        ResamplingFilter.Welch => "welch",
        _ => "auto",
    };

    /// <summary>The (B, C) pair of the Mitchell–Netravali cubic a filter is, or null when it is not one.</summary>
    public static (double B, double C)? CubicParameters(ResamplingFilter f) => f switch
    {
        ResamplingFilter.CatmullRom => (0, 0.5),
        ResamplingFilter.Mitchell => (1.0 / 3, 1.0 / 3),
        ResamplingFilter.Hermite => (0, 0),
        ResamplingFilter.Spline => (1, 0),
        // N. Robidoux's optimal cubics, as published with ImageMagick's resize filters: B = 12 / (19 + 9 sqrt 2), C = 113 / (58 + 216 sqrt 2).
        ResamplingFilter.Robidoux => (12 / (19 + (9 * Math.Sqrt(2))), 113 / (58 + (216 * Math.Sqrt(2)))),
        // Sharp variant: B = 6 / (13 + 7 sqrt 2), C = 7 / (2 + 12 sqrt 2).
        ResamplingFilter.RobidouxSharp => (6 / (13 + (7 * Math.Sqrt(2))), 7 / (2 + (12 * Math.Sqrt(2)))),
        _ => null,
    };

    /// <summary>Evaluates the kernel at distance <paramref name="x"/> from the sample center. Box and nearest are 1 on [-0.5, 0.5).</summary>
    public static double Evaluate(ResamplingFilter filter, double x)
    {
        double ax = Math.Abs(x);
        switch (filter)
        {
            case ResamplingFilter.Nearest:
            case ResamplingFilter.Box:
                return x >= -0.5 && x < 0.5 ? 1 : 0;
            case ResamplingFilter.Bilinear:
                return ax < 1 ? 1 - ax : 0;
            case ResamplingFilter.Lanczos2:
                return Lanczos(ax, 2);
            case ResamplingFilter.Lanczos3:
                return Lanczos(ax, 3);
            case ResamplingFilter.Lanczos5:
                return Lanczos(ax, 5);
            case ResamplingFilter.Lanczos8:
                return Lanczos(ax, 8);
            case ResamplingFilter.Welch:
                // Sinc windowed by a Welch parabola over its three lobes: sinc(x) * (1 - (x/3)^2).
                return ax >= 3 ? 0 : Sinc(ax) * (1 - (ax * ax / 9));
            default:
                if (CubicParameters(filter) is var (b, c))
                {
                    return Cubic(ax, b, c);
                }

                throw new ArgumentOutOfRangeException(nameof(filter));
        }
    }

    // Mitchell & Netravali, "Reconstruction filters in computer graphics" (1988), eq. (8).
    private static double Cubic(double ax, double b, double c)
    {
        if (ax < 1)
        {
            return (((12 - (9 * b) - (6 * c)) * ax * ax * ax) + ((-18 + (12 * b) + (6 * c)) * ax * ax) + (6 - (2 * b))) / 6;
        }

        if (ax < 2)
        {
            return (((-b - (6 * c)) * ax * ax * ax) + (((6 * b) + (30 * c)) * ax * ax) + (((-12 * b) - (48 * c)) * ax) + ((8 * b) + (24 * c))) / 6;
        }

        return 0;
    }

    private static double Sinc(double ax)
    {
        if (ax == 0)
        {
            return 1;
        }

        double px = Math.PI * ax;
        return Math.Sin(px) / px;
    }

    private static double Lanczos(double ax, int lobes)
    {
        if (ax == 0)
        {
            return 1;
        }

        if (ax >= lobes)
        {
            return 0;
        }

        double px = Math.PI * ax;
        return lobes * Math.Sin(px) * Math.Sin(px / lobes) / (px * px);
    }
}

/// <summary>
/// For every output index along one axis: the first source index, the number of taps and the normalized weights.
/// Source positions follow the pixel-center convention: output pixel <c>o</c> samples at <c>(o + 0.5) * scale - 0.5</c> in
/// source index space. When shrinking (scale above 1) the kernel is stretched by the scale so it band-limits the signal.
/// Taps that fall outside the source are folded onto the nearest edge pixel (edge replication), so every table entry reads
/// only valid indices and sums to 1. An axis whose size does not change is an exact copy (one tap of weight 1).
/// </summary>
internal sealed class WeightTable
{
    private WeightTable(int[] start, int[] count, int[] offset, float[] weights, int sourceSize)
    {
        Start = start;
        Count = count;
        Offset = offset;
        Weights = weights;
        SourceSize = sourceSize;
    }

    public int[] Start { get; }

    public int[] Count { get; }

    public int[] Offset { get; }

    public float[] Weights { get; }

    public int SourceSize { get; }

    public int OutputSize => Start.Length;

    /// <summary>Builds the table.</summary>
    /// <param name="sourceSize">Samples on the source grid.</param>
    /// <param name="outputSize">Output samples.</param>
    /// <param name="scale">Source samples per output sample (may differ from the size ratio when the source grid is itself a reduced grid).</param>
    /// <param name="filter">A concrete filter (not <see cref="ResamplingFilter.Auto"/>).</param>
    /// <returns>The table.</returns>
    public static WeightTable Build(int sourceSize, int outputSize, double scale, ResamplingFilter filter)
    {
        // Tables are immutable and depend only on these four values; a service making many thumbnails of the same few sizes
        // would otherwise rebuild (and throw away) the same tables for every image.
        var key = (sourceSize, outputSize, BitConverter.DoubleToInt64Bits(scale), filter);
        if (s_cache.TryGetValue(key, out WeightTable? cached))
        {
            return cached;
        }

        WeightTable table = BuildCore(sourceSize, outputSize, scale, filter);
        if (s_cache.Count >= MaxCached)
        {
            s_cache.Clear();
        }

        s_cache[key] = table;
        return table;
    }

    private const int MaxCached = 64;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, long, ResamplingFilter), WeightTable> s_cache = new();

    // Tables are built in per-thread scratch and only the exact-size result is allocated: a miss for a size that was never seen
    // (a stream of differently sized crops) used to cost a growing list plus its copy as well.
    [ThreadStatic]
    private static ThreadSlot<WeightBuffers>? t_scratch;

    private const long MaxRetainedScratchBytes = 4L << 20;

    /// <summary>Lets go of the cached tables (each thread's build scratch is a <see cref="ThreadSlot{T}"/>).</summary>
    public static void Trim() => s_cache.Clear();

    private static WeightTable BuildCore(int sourceSize, int outputSize, double scale, ResamplingFilter filter)
    {
        ThreadSlot<WeightBuffers> slot = t_scratch ??= CachedMemory.NewSlot<WeightBuffers>();
        WeightBuffers? buffers = slot.Value;
        if (buffers is null)
        {
            slot.Value = buffers = new WeightBuffers();
        }

        try
        {
            buffers.Fill(sourceSize, outputSize, scale, filter);
            return new WeightTable(
                buffers.Start.AsSpan(0, outputSize).ToArray(),
                buffers.Count.AsSpan(0, outputSize).ToArray(),
                buffers.Offset.AsSpan(0, outputSize).ToArray(),
                buffers.Weights.AsSpan(0, buffers.WeightCount).ToArray(),
                sourceSize);
        }
        finally
        {
            if (buffers.CapacityBytes > MaxRetainedScratchBytes)
            {
                buffers.Dispose();
            }
        }
    }

    /// <summary>The source index range [first, end) read by output indices [<paramref name="outFirst"/>, <paramref name="outEnd"/>).</summary>
    public (int First, int End) SourceRange(int outFirst, int outEnd)
    {
        int first = int.MaxValue;
        int end = 0;
        for (int o = outFirst; o < outEnd; o++)
        {
            first = Math.Min(first, Start[o]);
            end = Math.Max(end, Start[o] + Count[o]);
        }

        return (first, end);
    }
}
