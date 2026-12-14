using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace OneImage.Kernels;

/// <summary>
/// How pixels of one format map to the float working rows of the resampler: color channels first, then alpha, padded with
/// zeros to <see cref="Stride"/> floats (1, 2 or 4) so a pixel is one vector for the common 3- and 4-channel cases.
/// Working values are premultiplied by alpha and, when <see cref="Linear"/>, in linear light (sRGB transfer function).
/// </summary>
internal readonly struct ResampleLayout
{
    public ResampleLayout(PixelFormat format, bool linear)
    {
        Sample = format.Sample;
        Colors = format.ColorChannels;
        HasAlpha = format.HasAlpha;
        PremultipliedStorage = format.Alpha == AlphaMode.Premultiplied;
        Channels = format.ChannelCount;
        Linear = linear && format.Model is ColorModel.Rgb or ColorModel.Gray;
        Stride = Channels switch { 1 => 1, 2 => 2, _ => 4 };
        BytesPerPixel = format.BytesPerPixel;
        if (Channels > 4)
        {
            throw new ImageOperationException($"Resampling {format} is not supported.");
        }
    }

    public SampleType Sample { get; }

    public int Colors { get; }

    public bool HasAlpha { get; }

    public bool PremultipliedStorage { get; }

    public int Channels { get; }

    public bool Linear { get; }

    public int Stride { get; }

    /// <summary>Gets the bytes one stored pixel takes.</summary>
    public int BytesPerPixel { get; }
}

/// <summary>
/// Kernels of the separable resampler. All passes run on float rows; summation order is fixed per output value (taps in
/// ascending order, one multiply and one add each, no fused multiply-add), so the vector and scalar paths give bit-identical
/// results. Callers pass buffers whose sizes were checked against the weight tables by the checks at the top of each kernel.
/// </summary>
internal static class ResampleKernel
{
    /// <summary>
    /// Converts one row of stored pixels to working floats (see <see cref="ResampleLayout"/>). 16-bit and floating-point samples
    /// pass through a temporary of <c>width * channels</c> floats: give it as <paramref name="scratch"/> to avoid renting one.
    /// </summary>
    public static void UnpackRow(ReadOnlySpan<byte> src, Span<float> dst, int width, in ResampleLayout l, Span<float> scratch = default)
    {
        int c = l.Channels;
        int cc = l.Colors;
        int p = l.Stride;
        if (src.Length < width * c * (l.Sample == SampleType.U8 ? 1 : l.Sample == SampleType.F32 ? 4 : 2) || dst.Length < width * p)
        {
            throw new ArgumentException("Row buffers are too small.");
        }

        if (l.Sample == SampleType.U8)
        {
            if (c == 1)
            {
                ResampleRowsKernel.UnpackGray8(src, dst, width, l.Linear);
                return;
            }

            float[] lut = l.Linear ? SrgbTables.ToLinear8 : SrgbTables.Identity8;
            if (BitConverter.IsLittleEndian && l.Colors == 3 && !l.PremultipliedStorage)
            {
                UnpackRgb8(src, dst, width, lut, l.HasAlpha);
                return;
            }

            ReadOnlySpan<byte> s = src[..(width * c)];
            Span<float> d = dst[..(width * p)];
            if (!l.HasAlpha)
            {
                for (int x = 0; x < width; x++)
                {
                    int si = x * c;
                    int di = x * p;
                    for (int k = 0; k < cc; k++)
                    {
                        d[di + k] = lut[s[si + k]];
                    }

                    for (int k = cc; k < p; k++)
                    {
                        d[di + k] = 0;
                    }
                }

                return;
            }

            for (int x = 0; x < width; x++)
            {
                int si = x * c;
                int di = x * p;
                float a = s[si + cc] * (1f / 255f);
                if (!l.PremultipliedStorage)
                {
                    for (int k = 0; k < cc; k++)
                    {
                        d[di + k] = lut[s[si + k]] * a;
                    }
                }
                else if (!l.Linear)
                {
                    for (int k = 0; k < cc; k++)
                    {
                        d[di + k] = s[si + k] * (1f / 255f);
                    }
                }
                else
                {
                    // Stored color is encoded * alpha: undo the alpha, decode, apply it again.
                    for (int k = 0; k < cc; k++)
                    {
                        d[di + k] = a > 0 ? SrgbTables.ToLinear16[EncodedIndex(s[si + k] * (1f / 255f) / a)] * a : 0;
                    }
                }

                d[di + cc] = a;
                for (int k = c; k < p; k++)
                {
                    d[di + k] = 0;
                }
            }

            return;
        }

        UnpackWide(src, dst, width, l, scratch);
    }

    /// <summary>
    /// Converts working floats back to stored pixels: un-premultiplies, encodes and rounds half up with clamping (floats are not clamped).
    /// 16-bit and floating-point samples pass through a temporary of <c>width * channels</c> floats, which may be given as <paramref name="scratch"/>.
    /// </summary>
    public static void PackRow(ReadOnlySpan<float> src, Span<byte> dst, int width, in ResampleLayout l, Span<float> scratch = default)
    {
        int c = l.Channels;
        int cc = l.Colors;
        int p = l.Stride;
        if (src.Length < width * p || dst.Length < width * c * (l.Sample == SampleType.U8 ? 1 : l.Sample == SampleType.F32 ? 4 : 2))
        {
            throw new ArgumentException("Row buffers are too small.");
        }

        if (l.Sample == SampleType.U8)
        {
            if (c == 1)
            {
                ResampleRowsKernel.PackGray8(src, dst, width, l.Linear);
                return;
            }

            byte[] enc = SrgbTables.FromLinear8;
            if (l.Colors == 3 && !l.PremultipliedStorage)
            {
                PackRgb8(src, dst, width, l.Linear, l.HasAlpha, enc);
                return;
            }

            ReadOnlySpan<float> s = src[..(width * p)];
            Span<byte> d = dst[..(width * c)];
            for (int x = 0; x < width; x++)
            {
                int si = x * p;
                int di = x * c;
                float a = l.HasAlpha ? s[si + cc] : 1f;
                float inv = a > 0 ? 1f / a : 0f;
                if (l.HasAlpha)
                {
                    d[di + cc] = (byte)Math.Clamp(Saturating.ToInt32((a * 255f) + 0.5f), 0, 255);
                }

                for (int k = 0; k < cc; k++)
                {
                    float v = s[si + k] * inv;
                    int code;
                    if (l.Linear)
                    {
                        code = enc[EncodedIndex(v)];
                    }
                    else
                    {
                        code = Math.Clamp(Saturating.ToInt32((v * 255f) + 0.5f), 0, 255);
                    }

                    if (l.PremultipliedStorage)
                    {
                        code = Math.Min(255, Saturating.ToInt32((code * a) + 0.5f));
                    }

                    d[di + k] = (byte)code;
                }
            }

            return;
        }

        PackWide(src, dst, width, l, scratch);
    }

    // Fast paths for 8-bit RGB / RGBA (the common case). They compute exactly what the generic loops compute, one pixel per vector.
    private static void UnpackRgb8(ReadOnlySpan<byte> src, Span<float> dst, int width, float[] lut, bool alpha)
    {
        int c = alpha ? 4 : 3;
        if (src.Length < width * c || dst.Length < width * 4)
        {
            throw new ArgumentException("Row buffers are too small.");
        }

        ref byte s = ref MemoryMarshal.GetReference(src);
        ref float d = ref MemoryMarshal.GetReference(dst);
        ref float t = ref MemoryMarshal.GetArrayDataReference(lut);
        if (alpha)
        {
            for (int x = 0; x < width; x++)
            {
                uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, x * 4));
                float a = (v >> 24) * (1f / 255f);
                var px = Vector128.Create(Unsafe.Add(ref t, (int)(v & 255)), Unsafe.Add(ref t, (int)((v >> 8) & 255)), Unsafe.Add(ref t, (int)((v >> 16) & 255)), 1f);
                (px * a).StoreUnsafe(ref d, (nuint)(x * 4));
            }

            return;
        }

        for (int x = 0; x < width; x++)
        {
            ref byte p = ref Unsafe.Add(ref s, x * 3);
            Vector128.Create(Unsafe.Add(ref t, p), Unsafe.Add(ref t, Unsafe.Add(ref p, 1)), Unsafe.Add(ref t, Unsafe.Add(ref p, 2)), 0f).StoreUnsafe(ref d, (nuint)(x * 4));
        }
    }

    private static void PackRgb8(ReadOnlySpan<float> src, Span<byte> dst, int width, bool linear, bool alpha, byte[] enc)
    {
        int c = alpha ? 4 : 3;
        if (src.Length < width * 4 || dst.Length < width * c)
        {
            throw new ArgumentException("Row buffers are too small.");
        }

        ref float s = ref MemoryMarshal.GetReference(src);
        ref byte d = ref MemoryMarshal.GetReference(dst);
        ref byte e = ref MemoryMarshal.GetArrayDataReference(enc);
        float scale = linear ? 65535f : 255f;
        int max = linear ? 65535 : 255;
        var vScale = Vector128.Create(scale);
        var vHalf = Vector128.Create(0.5f);
        var vMax = Vector128.Create(max);
        for (int x = 0; x < width; x++)
        {
            Vector128<float> px = Vector128.LoadUnsafe(ref s, (nuint)(x * 4));
            float a = alpha ? px.GetElement(3) : 1f;
            float inv = a > 0 ? 1f / a : 0f;
            Vector128<int> idx = Vector128.Min(Vector128.Max(SaturatingVector.ConvertToInt32((px * inv * vScale) + vHalf), Vector128<int>.Zero), vMax);
            ref byte o = ref Unsafe.Add(ref d, x * c);
            if (linear)
            {
                o = Unsafe.Add(ref e, idx.GetElement(0));
                Unsafe.Add(ref o, 1) = Unsafe.Add(ref e, idx.GetElement(1));
                Unsafe.Add(ref o, 2) = Unsafe.Add(ref e, idx.GetElement(2));
            }
            else
            {
                o = (byte)idx.GetElement(0);
                Unsafe.Add(ref o, 1) = (byte)idx.GetElement(1);
                Unsafe.Add(ref o, 2) = (byte)idx.GetElement(2);
            }

            if (alpha)
            {
                Unsafe.Add(ref o, 3) = (byte)Math.Clamp(Saturating.ToInt32((a * 255f) + 0.5f), 0, 255);
            }
        }
    }

    private static int EncodedIndex(float v) => Math.Clamp(Saturating.ToInt32((v * 65535f) + 0.5f), 0, 65535);

    // 16-bit and floating-point samples: through normalized floats, with table or pow based transfer functions.
    private static void UnpackWide(ReadOnlySpan<byte> src, Span<float> dst, int width, in ResampleLayout l, Span<float> scratch)
    {
        int c = l.Channels;
        int cc = l.Colors;
        int p = l.Stride;
        float[]? rented = scratch.Length >= width * c ? null : Pools<float>.Pool.Rent(width * c);
        Span<float> tmp = rented ?? scratch;
        try
        {
            ConvertKernel.Unpack(src, l.Sample, tmp.Slice(0, width * c));
            bool floatSamples = l.Sample is SampleType.F16 or SampleType.F32;
            for (int x = 0; x < width; x++)
            {
                int si = x * c;
                int di = x * p;
                float a = l.HasAlpha ? tmp[si + cc] : 1f;
                for (int k = 0; k < cc; k++)
                {
                    float v = tmp[si + k];
                    if (l.PremultipliedStorage)
                    {
                        v = a != 0 ? v / a : 0;
                    }

                    if (l.Linear)
                    {
                        v = floatSamples ? SrgbTables.Decode(v) : SrgbTables.ToLinear16[EncodedIndex(v)];
                    }

                    dst[di + k] = v * a;
                }

                if (l.HasAlpha)
                {
                    dst[di + cc] = a;
                }

                for (int k = c; k < p; k++)
                {
                    dst[di + k] = 0;
                }
            }
        }
        finally
        {
            if (rented != null)
            {
                Pools<float>.Pool.Return(rented);
            }
        }
    }

    private static void PackWide(ReadOnlySpan<float> src, Span<byte> dst, int width, in ResampleLayout l, Span<float> scratch)
    {
        int c = l.Channels;
        int cc = l.Colors;
        int p = l.Stride;
        float[]? rented = scratch.Length >= width * c ? null : Pools<float>.Pool.Rent(width * c);
        Span<float> tmp = rented ?? scratch;
        try
        {
            bool floatSamples = l.Sample is SampleType.F16 or SampleType.F32;
            for (int x = 0; x < width; x++)
            {
                int si = x * p;
                int di = x * c;
                float a = l.HasAlpha ? src[si + cc] : 1f;
                float inv = a != 0 ? 1f / a : 0f;
                for (int k = 0; k < cc; k++)
                {
                    float v = src[si + k] * inv;
                    if (!floatSamples)
                    {
                        v = Math.Clamp(v, 0f, 1f);
                    }

                    if (l.Linear)
                    {
                        v = SrgbTables.Encode(v);
                    }

                    tmp[di + k] = l.PremultipliedStorage ? v * a : v;
                }

                if (l.HasAlpha)
                {
                    tmp[di + cc] = floatSamples ? a : Math.Clamp(a, 0f, 1f);
                }
            }

            ConvertKernel.Pack(tmp.Slice(0, width * c), l.Sample, dst[..(width * c * (l.Sample == SampleType.F32 ? 4 : 2))]);
        }
        finally
        {
            if (rented != null)
            {
                Pools<float>.Pool.Return(rented);
            }
        }
    }

    /// <summary>True when <see cref="UnpackReduceRow"/> handles the layout (8-bit RGB/RGBA with straight alpha).</summary>
    public static bool CanFuseReduce(in ResampleLayout l) =>
        BitConverter.IsLittleEndian && l.Sample == SampleType.U8 && l.Colors == 3 && !l.PremultipliedStorage;

    /// <summary>
    /// <see cref="UnpackRow"/> followed by <see cref="ReduceRow"/> in one pass, with the same arithmetic in the same order (so the
    /// result is bit-identical) but without the full-width float row in between. Pairs of output pixels run side by side because the
    /// sum inside one group is a dependent chain of float adds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void UnpackReduceRow(ReadOnlySpan<byte> src, Span<float> dst, int width, int factor, int outputPixels, in ResampleLayout l)
    {
        int c = l.Channels;
        if (!CanFuseReduce(l) || factor < 1 || src.Length < width * c || dst.Length < outputPixels * 4 || (long)outputPixels * factor < width || (long)(outputPixels - 1) * factor >= width)
        {
            throw new ArgumentException("Row buffers do not match the reduction.");
        }

        float[] lut = l.Linear ? SrgbTables.ToLinear8 : SrgbTables.Identity8;
        ref byte s0 = ref MemoryMarshal.GetReference(src);
        ref float d0 = ref MemoryMarshal.GetReference(dst);
        ref float t = ref MemoryMarshal.GetArrayDataReference(lut);
        int i = 0;
        if (c == 4)
        {
            float inv = 1f / factor;
            for (; ((i + 2) * factor) <= width; i += 2)
            {
                int a = i * factor;
                int b = a + factor;
                Vector128<float> accA = Px4(ref s0, ref t, a);
                Vector128<float> accB = Px4(ref s0, ref t, b);
                for (int j = 1; j < factor; j++)
                {
                    accA += Px4(ref s0, ref t, a + j);
                    accB += Px4(ref s0, ref t, b + j);
                }

                (accA * inv).StoreUnsafe(ref d0, (nuint)(i * 4));
                (accB * inv).StoreUnsafe(ref d0, (nuint)((i + 1) * 4));
            }

            for (; i < outputPixels; i++)
            {
                int first = i * factor;
                int n = Math.Min(factor, width - first);
                Vector128<float> acc = Px4(ref s0, ref t, first);
                for (int j = 1; j < n; j++)
                {
                    acc += Px4(ref s0, ref t, first + j);
                }

                (acc * (1f / n)).StoreUnsafe(ref d0, (nuint)(i * 4));
            }

            return;
        }

        float inv3 = 1f / factor;
        for (; ((i + 2) * factor) <= width; i += 2)
        {
            int a = i * factor;
            int b = a + factor;
            Vector128<float> accA = Px3(ref s0, ref t, a);
            Vector128<float> accB = Px3(ref s0, ref t, b);
            for (int j = 1; j < factor; j++)
            {
                accA += Px3(ref s0, ref t, a + j);
                accB += Px3(ref s0, ref t, b + j);
            }

            (accA * inv3).StoreUnsafe(ref d0, (nuint)(i * 4));
            (accB * inv3).StoreUnsafe(ref d0, (nuint)((i + 1) * 4));
        }

        for (; i < outputPixels; i++)
        {
            int first = i * factor;
            int n = Math.Min(factor, width - first);
            Vector128<float> acc = Px3(ref s0, ref t, first);
            for (int j = 1; j < n; j++)
            {
                acc += Px3(ref s0, ref t, first + j);
            }

            (acc * (1f / n)).StoreUnsafe(ref d0, (nuint)(i * 4));
        }
    }

    private static readonly float OpaqueAlpha = 255 * (1f / 255f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Px4(ref byte s, ref float t, int x)
    {
        uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, x * 4));
        Vector128<float> px = Vector128.Create(Unsafe.Add(ref t, (int)(v & 255)), Unsafe.Add(ref t, (int)((v >> 8) & 255)), Unsafe.Add(ref t, (int)((v >> 16) & 255)), 1f);
        // Opaque pixels (the usual case): multiplying by exactly 1 changes nothing, so skip it.
        return (v >> 24) == 255 && OpaqueAlpha == 1f ? px : px * ((v >> 24) * (1f / 255f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Px3(ref byte s, ref float t, int x)
    {
        ref byte p = ref Unsafe.Add(ref s, x * 3);
        return Vector128.Create(Unsafe.Add(ref t, p), Unsafe.Add(ref t, Unsafe.Add(ref p, 1)), Unsafe.Add(ref t, Unsafe.Add(ref p, 2)), 0f);
    }

    /// <summary>
    /// Box-averages groups of <paramref name="factor"/> pixels: output pixel i is the mean of source pixels
    /// [i * factor, min((i + 1) * factor, sourcePixels)). The last group may be shorter and is averaged over what exists.
    /// </summary>
    public static void ReduceRow(ReadOnlySpan<float> src, Span<float> dst, int stride, int factor, int sourcePixels, int outputPixels)
    {
        if (src.Length < sourcePixels * stride || dst.Length < outputPixels * stride || (long)outputPixels * factor < sourcePixels || (long)(outputPixels - 1) * factor >= sourcePixels)
        {
            throw new ArgumentException("Row buffers do not match the reduction.");
        }

        ref float s0 = ref MemoryMarshal.GetReference(src);
        ref float d0 = ref MemoryMarshal.GetReference(dst);
        for (int i = 0; i < outputPixels; i++)
        {
            int first = i * factor;
            int n = Math.Min(factor, sourcePixels - first);
            float inv = 1f / n;
            if (stride == 4)
            {
                Vector128<float> acc = Vector128.LoadUnsafe(ref s0, (nuint)(first * 4));
                for (int j = 1; j < n; j++)
                {
                    acc += Vector128.LoadUnsafe(ref s0, (nuint)((first + j) * 4));
                }

                (acc * inv).StoreUnsafe(ref d0, (nuint)(i * 4));
            }
            else
            {
                for (int k = 0; k < stride; k++)
                {
                    float acc = Unsafe.Add(ref s0, (first * stride) + k);
                    for (int j = 1; j < n; j++)
                    {
                        acc += Unsafe.Add(ref s0, ((first + j) * stride) + k);
                    }

                    Unsafe.Add(ref d0, (i * stride) + k) = acc * inv;
                }
            }
        }
    }

    /// <summary><c>dst[i] += src[i]</c>.</summary>
    public static void AddRow(ReadOnlySpan<float> src, Span<float> dst)
    {
        if (src.Length < dst.Length)
        {
            throw new ArgumentException("Source row is shorter than the destination.");
        }

        ref float s0 = ref MemoryMarshal.GetReference(src);
        ref float d0 = ref MemoryMarshal.GetReference(dst);
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 8 <= dst.Length; i += 8)
            {
                (Vector256.LoadUnsafe(ref d0, (nuint)i) + Vector256.LoadUnsafe(ref s0, (nuint)i)).StoreUnsafe(ref d0, (nuint)i);
            }
        }

        for (; i < dst.Length; i++)
        {
            Unsafe.Add(ref d0, i) += Unsafe.Add(ref s0, i);
        }
    }

    /// <summary><c>dst[i] *= factor</c>.</summary>
    public static void ScaleRow(Span<float> dst, float factor)
    {
        ref float d0 = ref MemoryMarshal.GetReference(dst);
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 8 <= dst.Length; i += 8)
            {
                (Vector256.LoadUnsafe(ref d0, (nuint)i) * factor).StoreUnsafe(ref d0, (nuint)i);
            }
        }

        for (; i < dst.Length; i++)
        {
            Unsafe.Add(ref d0, i) *= factor;
        }
    }

    /// <summary>
    /// Horizontal pass: output pixel i is the weighted sum of <c>count[i]</c> source pixels starting at source index
    /// <c>start[i]</c>. <paramref name="src"/> holds source pixels from index <paramref name="srcFirst"/> on.
    /// </summary>
    // Loops that run for the whole call: compiled fully optimized on the first call, so no unoptimized-then-recompiled copies (and their resident memory) in the first calls.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public static void HorizontalFilter(
        ReadOnlySpan<float> src,
        int srcFirst,
        Span<float> dst,
        int stride,
        ReadOnlySpan<int> start,
        ReadOnlySpan<int> count,
        ReadOnlySpan<int> offset,
        ReadOnlySpan<float> weights)
    {
        int n = start.Length;
        if (count.Length < n || offset.Length < n || dst.Length < n * stride)
        {
            throw new ArgumentException("Output buffers do not match the weight table.");
        }

        for (int i = 0; i < n; i++)
        {
            long first = start[i] - srcFirst;
            if (first < 0 || count[i] <= 0 || (first + count[i]) * stride > src.Length || (long)offset[i] + count[i] > weights.Length)
            {
                throw new ArgumentException("Weight table reads outside the source row.");
            }
        }

        ref float s0 = ref MemoryMarshal.GetReference(src);
        ref float w0 = ref MemoryMarshal.GetReference(weights);
        ref float d0 = ref MemoryMarshal.GetReference(dst);
        int done = 0;
        if (stride == 4)
        {
            // Four output pixels at a time: each one's sum is a dependent chain of adds, so interleaving independent chains hides the
            // add latency. Every output still adds its own taps in ascending order.
            for (; done + 4 <= n; done += 4)
            {
                int f0 = start[done] - srcFirst;
                int f1 = start[done + 1] - srcFirst;
                int f2 = start[done + 2] - srcFirst;
                int f3 = start[done + 3] - srcFirst;
                int k0 = count[done];
                int k1 = count[done + 1];
                int k2 = count[done + 2];
                int k3 = count[done + 3];
                ref float w0a = ref Unsafe.Add(ref w0, offset[done]);
                ref float w1a = ref Unsafe.Add(ref w0, offset[done + 1]);
                ref float w2a = ref Unsafe.Add(ref w0, offset[done + 2]);
                ref float w3a = ref Unsafe.Add(ref w0, offset[done + 3]);
                Vector128<float> a0 = Vector128.LoadUnsafe(ref s0, (nuint)(f0 * 4)) * w0a;
                Vector128<float> a1 = Vector128.LoadUnsafe(ref s0, (nuint)(f1 * 4)) * w1a;
                Vector128<float> a2 = Vector128.LoadUnsafe(ref s0, (nuint)(f2 * 4)) * w2a;
                Vector128<float> a3 = Vector128.LoadUnsafe(ref s0, (nuint)(f3 * 4)) * w3a;
                int common = Math.Min(Math.Min(k0, k1), Math.Min(k2, k3));
                int t = 1;
                for (; t < common; t++)
                {
                    a0 += Vector128.LoadUnsafe(ref s0, (nuint)((f0 + t) * 4)) * Unsafe.Add(ref w0a, t);
                    a1 += Vector128.LoadUnsafe(ref s0, (nuint)((f1 + t) * 4)) * Unsafe.Add(ref w1a, t);
                    a2 += Vector128.LoadUnsafe(ref s0, (nuint)((f2 + t) * 4)) * Unsafe.Add(ref w2a, t);
                    a3 += Vector128.LoadUnsafe(ref s0, (nuint)((f3 + t) * 4)) * Unsafe.Add(ref w3a, t);
                }

                for (int u = t; u < k0; u++)
                {
                    a0 += Vector128.LoadUnsafe(ref s0, (nuint)((f0 + u) * 4)) * Unsafe.Add(ref w0a, u);
                }

                for (int u = t; u < k1; u++)
                {
                    a1 += Vector128.LoadUnsafe(ref s0, (nuint)((f1 + u) * 4)) * Unsafe.Add(ref w1a, u);
                }

                for (int u = t; u < k2; u++)
                {
                    a2 += Vector128.LoadUnsafe(ref s0, (nuint)((f2 + u) * 4)) * Unsafe.Add(ref w2a, u);
                }

                for (int u = t; u < k3; u++)
                {
                    a3 += Vector128.LoadUnsafe(ref s0, (nuint)((f3 + u) * 4)) * Unsafe.Add(ref w3a, u);
                }

                a0.StoreUnsafe(ref d0, (nuint)(done * 4));
                a1.StoreUnsafe(ref d0, (nuint)((done + 1) * 4));
                a2.StoreUnsafe(ref d0, (nuint)((done + 2) * 4));
                a3.StoreUnsafe(ref d0, (nuint)((done + 3) * 4));
            }
        }

        for (int i = done; i < n; i++)
        {
            int first = start[i] - srcFirst;
            int taps = count[i];
            ref float w = ref Unsafe.Add(ref w0, offset[i]);
            if (stride == 4)
            {
                Vector128<float> acc = Vector128.LoadUnsafe(ref s0, (nuint)(first * 4)) * Unsafe.Add(ref w, 0);
                for (int t = 1; t < taps; t++)
                {
                    acc += Vector128.LoadUnsafe(ref s0, (nuint)((first + t) * 4)) * Unsafe.Add(ref w, t);
                }

                acc.StoreUnsafe(ref d0, (nuint)(i * 4));
            }
            else
            {
                for (int k = 0; k < stride; k++)
                {
                    float acc = Unsafe.Add(ref s0, (first * stride) + k) * Unsafe.Add(ref w, 0);
                    for (int t = 1; t < taps; t++)
                    {
                        acc += Unsafe.Add(ref s0, ((first + t) * stride) + k) * Unsafe.Add(ref w, t);
                    }

                    Unsafe.Add(ref d0, (i * stride) + k) = acc;
                }
            }
        }
    }

    /// <summary>
    /// Vertical pass: <c>dst[j] = sum over t of weights[t] * rows[(firstRow + t) * rowStride + j]</c> for j below
    /// <c>dst.Length</c>, with the same per-element summation order whichever vector width is used.
    /// </summary>
    public static void VerticalFilter(ReadOnlySpan<float> rows, int rowStride, int firstRow, ReadOnlySpan<float> weights, Span<float> dst)
    {
        if (weights.Length == 0 || firstRow < 0 || dst.Length > rowStride || ((long)(firstRow + weights.Length - 1) * rowStride) + dst.Length > rows.Length)
        {
            throw new ArgumentException("Weights read outside the intermediate rows.");
        }

        ref float r0 = ref MemoryMarshal.GetReference(rows);
        ref float w0 = ref MemoryMarshal.GetReference(weights);
        ref float d0 = ref MemoryMarshal.GetReference(dst);
        int taps = weights.Length;
        nuint baseIndex = (nuint)firstRow * (nuint)rowStride;
        int j = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            // Four vectors at a time: the taps of one vector are a dependent chain of adds, so independent chains hide the add latency.
            // Each element still sums its taps in ascending order.
            for (; j + 32 <= dst.Length; j += 32)
            {
                nuint at = baseIndex + (nuint)j;
                float w = w0;
                Vector256<float> a0 = Vector256.LoadUnsafe(ref r0, at) * w;
                Vector256<float> a1 = Vector256.LoadUnsafe(ref r0, at + 8) * w;
                Vector256<float> a2 = Vector256.LoadUnsafe(ref r0, at + 16) * w;
                Vector256<float> a3 = Vector256.LoadUnsafe(ref r0, at + 24) * w;
                for (int t = 1; t < taps; t++)
                {
                    at += (nuint)rowStride;
                    w = Unsafe.Add(ref w0, t);
                    a0 += Vector256.LoadUnsafe(ref r0, at) * w;
                    a1 += Vector256.LoadUnsafe(ref r0, at + 8) * w;
                    a2 += Vector256.LoadUnsafe(ref r0, at + 16) * w;
                    a3 += Vector256.LoadUnsafe(ref r0, at + 24) * w;
                }

                a0.StoreUnsafe(ref d0, (nuint)j);
                a1.StoreUnsafe(ref d0, (nuint)(j + 8));
                a2.StoreUnsafe(ref d0, (nuint)(j + 16));
                a3.StoreUnsafe(ref d0, (nuint)(j + 24));
            }

            for (; j + 8 <= dst.Length; j += 8)
            {
                Vector256<float> acc = Vector256.LoadUnsafe(ref r0, baseIndex + (nuint)j) * w0;
                for (int t = 1; t < taps; t++)
                {
                    acc += Vector256.LoadUnsafe(ref r0, baseIndex + ((nuint)t * (nuint)rowStride) + (nuint)j) * Unsafe.Add(ref w0, t);
                }

                acc.StoreUnsafe(ref d0, (nuint)j);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; j + 4 <= dst.Length; j += 4)
            {
                Vector128<float> acc = Vector128.LoadUnsafe(ref r0, baseIndex + (nuint)j) * w0;
                for (int t = 1; t < taps; t++)
                {
                    acc += Vector128.LoadUnsafe(ref r0, baseIndex + ((nuint)t * (nuint)rowStride) + (nuint)j) * Unsafe.Add(ref w0, t);
                }

                acc.StoreUnsafe(ref d0, (nuint)j);
            }
        }

        for (; j < dst.Length; j++)
        {
            float acc = Unsafe.Add(ref r0, baseIndex + (nuint)j) * w0;
            for (int t = 1; t < taps; t++)
            {
                acc += Unsafe.Add(ref r0, baseIndex + ((nuint)t * (nuint)rowStride) + (nuint)j) * Unsafe.Add(ref w0, t);
            }

            Unsafe.Add(ref d0, j) = acc;
        }
    }
}
