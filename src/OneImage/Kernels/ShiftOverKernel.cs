using System.Runtime.Intrinsics;

namespace OneImage.Kernels;

/// <summary>
/// 8-bit Normal source-over with the shift form of the destination term (<c>SrcOverArithmetic.Shift</c>), on premultiplied integers:
/// <c>out = src + ((dst · (256 − sa)) &gt;&gt; 8)</c> per channel, alpha included, where <c>src</c> is the premultiplied source channel
/// <c>round(c · sa / 255)</c> and <c>sa</c> the source alpha scaled by opacity. The scalar functions are the reference; the vector
/// kernels give the same bytes on every hardware path.
/// </summary>
internal static class ShiftOverKernel
{
    /// <summary>Exact rounded division of 0..65025 by 255.</summary>
    public static int Div255(int t)
    {
        t += 128;
        return (t + (t >> 8)) >> 8;
    }

    /// <summary>The source alpha after opacity (16.16 fixed point, 0..65536): <c>(a · opacity + 32768) &gt;&gt; 16</c>.</summary>
    public static int ScaleAlpha(int a, uint opacity) => (int)((((uint)a * opacity) + 32768u) >> 16);

    /// <summary>
    /// One straight-alpha pixel: lays a source of premultiplied color (<paramref name="pr"/>, <paramref name="pg"/>, <paramref name="pb"/>) and alpha
    /// <paramref name="sa"/> over the 4 bytes at <paramref name="back"/>, writing <paramref name="dst"/> (which may be the same memory). A backdrop with
    /// alpha below 255 is premultiplied with rounding first and the result divided by its alpha with rounding; a zero source alpha leaves the pixel as it is.
    /// </summary>
    public static void StraightPixel(ReadOnlySpan<byte> back, int pr, int pg, int pb, int sa, Span<byte> dst)
    {
        if (sa == 0)
        {
            back[..4].CopyTo(dst);
            return;
        }

        int inv = 256 - sa;
        int ba = back[3];
        int b0 = back[0], b1 = back[1], b2 = back[2];
        if (ba == 255)
        {
            dst[0] = (byte)Math.Min(255, pr + ((b0 * inv) >> 8));
            dst[1] = (byte)Math.Min(255, pg + ((b1 * inv) >> 8));
            dst[2] = (byte)Math.Min(255, pb + ((b2 * inv) >> 8));
            dst[3] = 255;
            return;
        }

        int outA = Math.Min(255, sa + ((ba * inv) >> 8));
        dst[0] = Unpremultiply(pr + ((Div255(b0 * ba) * inv) >> 8), outA);
        dst[1] = Unpremultiply(pg + ((Div255(b1 * ba) * inv) >> 8), outA);
        dst[2] = Unpremultiply(pb + ((Div255(b2 * ba) * inv) >> 8), outA);
        dst[3] = (byte)outA;
    }

    private static byte Unpremultiply(int v, int alpha) => alpha == 0 ? (byte)0 : (byte)Math.Min(255, ((v * 255) + (alpha >> 1)) / alpha);

    /// <summary>One opaque 3-byte pixel under a source of premultiplied color and alpha <paramref name="sa"/>.</summary>
    public static void OpaquePixel(ReadOnlySpan<byte> back, int pr, int pg, int pb, int sa, Span<byte> dst)
    {
        int inv = 256 - sa;
        int b0 = back[0], b1 = back[1], b2 = back[2];
        dst[0] = (byte)Math.Min(255, pr + ((b0 * inv) >> 8));
        dst[1] = (byte)Math.Min(255, pg + ((b1 * inv) >> 8));
        dst[2] = (byte)Math.Min(255, pb + ((b2 * inv) >> 8));
    }

    /// <summary>One premultiplied RGBA pixel: the source channels <paramref name="s0"/>, <paramref name="s1"/>, <paramref name="s2"/> and alpha <paramref name="sa"/> are premultiplied and already scaled by opacity.</summary>
    public static void PremultipliedPixel(ReadOnlySpan<byte> back, int s0, int s1, int s2, int sa, Span<byte> dst)
    {
        int inv = 256 - sa;
        int b0 = back[0], b1 = back[1], b2 = back[2], b3 = back[3];
        dst[0] = (byte)Math.Min(255, s0 + ((b0 * inv) >> 8));
        dst[1] = (byte)Math.Min(255, s1 + ((b1 * inv) >> 8));
        dst[2] = (byte)Math.Min(255, s2 + ((b2 * inv) >> 8));
        dst[3] = (byte)Math.Min(255, sa + ((b3 * inv) >> 8));
    }

    /// <summary>Scalar reference: straight RGBA over straight RGBA.</summary>
    public static void StraightScalar(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> overlay, Span<byte> destination, int pixels, uint opacity)
    {
        for (int x = 0; x < pixels; x++)
        {
            int i = 4 * x;
            int sa = ScaleAlpha(overlay[i + 3], opacity);
            StraightPixel(backdrop.Slice(i, 4), Div255(overlay[i] * sa), Div255(overlay[i + 1] * sa), Div255(overlay[i + 2] * sa), sa, destination.Slice(i, 4));
        }
    }

    /// <summary>Scalar reference: straight RGBA over opaque RGB.</summary>
    public static void OpaqueScalar(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> overlay, Span<byte> destination, int pixels, uint opacity)
    {
        for (int x = 0; x < pixels; x++)
        {
            int i = 4 * x;
            int sa = ScaleAlpha(overlay[i + 3], opacity);
            OpaquePixel(backdrop.Slice(3 * x, 3), Div255(overlay[i] * sa), Div255(overlay[i + 1] * sa), Div255(overlay[i + 2] * sa), sa, destination.Slice(3 * x, 3));
        }
    }

    /// <summary>Scalar reference: premultiplied RGBA over premultiplied RGBA; every source channel is scaled by the opacity with rounding.</summary>
    public static void PremultipliedScalar(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> overlay, Span<byte> destination, int pixels, uint opacity)
    {
        for (int x = 0; x < pixels; x++)
        {
            int i = 4 * x;
            int sa = ScaleAlpha(overlay[i + 3], opacity);
            PremultipliedPixel(backdrop.Slice(i, 4), ScaleAlpha(overlay[i], opacity), ScaleAlpha(overlay[i + 1], opacity), ScaleAlpha(overlay[i + 2], opacity), sa, destination.Slice(i, 4));
        }
    }

    private static readonly Vector128<byte> ExpandRgb = Vector128.Create((byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80);
    private static readonly Vector128<byte> PackRgb = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
    private static readonly Vector128<byte> AlphaOfPixel = Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);

    // premultiplied source (widened) over backdrop (widened) with the source alpha in every lane: min(255, s + ((d * (256 - a)) >> 8)).
    private static Vector128<ushort> Over(Vector128<ushort> s, Vector128<ushort> d, Vector128<ushort> a) =>
        Vector128.Min(s + Vector128.ShiftRightLogical(d * (Vector128.Create((ushort)256) - a), 8), Vector128.Create((ushort)255));

    private static Vector256<ushort> Over(Vector256<ushort> s, Vector256<ushort> d, Vector256<ushort> a) =>
        Vector256.Min(s + Vector256.ShiftRightLogical(d * (Vector256.Create((ushort)256) - a), 8), Vector256.Create((ushort)255));

    private static Vector128<ushort> Premultiply(Vector128<ushort> c, Vector128<ushort> a)
    {
        Vector128<ushort> t = (c * a) + Vector128.Create((ushort)128);
        return Vector128.ShiftRightLogical(t + Vector128.ShiftRightLogical(t, 8), 8);
    }

    private static Vector256<ushort> Premultiply(Vector256<ushort> c, Vector256<ushort> a)
    {
        Vector256<ushort> t = (c * a) + Vector256.Create((ushort)128);
        return Vector256.ShiftRightLogical(t + Vector256.ShiftRightLogical(t, 8), 8);
    }

    /// <summary>Straight RGBA over straight RGBA: the same bytes as <see cref="StraightScalar"/>. Groups whose backdrop is fully opaque run in vector lanes; the others take the scalar path.</summary>
    public static void Straight(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> overlay, Span<byte> destination, int pixels, uint opacity)
    {
        backdrop = backdrop[..(pixels * 4)];
        overlay = overlay[..(pixels * 4)];
        destination = destination[..(pixels * 4)];
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var op = Vector256.Create(opacity);
            var round = Vector256.Create(32768u);
            for (; x + 8 <= pixels; x += 8)
            {
                Vector256<byte> bk = Vector256.Create(backdrop.Slice(4 * x, 32));
                if (!Vector256.EqualsAll(Vector256.ShiftRightLogical(bk.AsUInt32(), 24), Vector256.Create(255u)))
                {
                    StraightScalar(backdrop[(4 * x)..], overlay[(4 * x)..], destination[(4 * x)..], 8, opacity);
                    continue;
                }

                Vector256<byte> ov = Vector256.Create(overlay.Slice(4 * x, 32));
                Vector256<uint> sa = Vector256.ShiftRightLogical((Vector256.ShiftRightLogical(ov.AsUInt32(), 24) * op) + round, 16);
                Vector256<byte> rep = (sa * Vector256.Create(0x01010101u)).AsByte();
                Vector256<ushort> aLo = Vector256.WidenLower(rep), aHi = Vector256.WidenUpper(rep);
                Vector256<ushort> rLo = Over(Premultiply(Vector256.WidenLower(ov), aLo), Vector256.WidenLower(bk), aLo);
                Vector256<ushort> rHi = Over(Premultiply(Vector256.WidenUpper(ov), aHi), Vector256.WidenUpper(bk), aHi);
                Vector256<byte> r = Vector256.Narrow(rLo, rHi) | Vector256.Create(0xFF000000u).AsByte();
                r.CopyTo(destination.Slice(4 * x, 32));
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            var op = Vector128.Create(opacity);
            var round = Vector128.Create(32768u);
            for (; x + 4 <= pixels; x += 4)
            {
                Vector128<byte> bk = Vector128.Create(backdrop.Slice(4 * x, 16));
                if (!Vector128.EqualsAll(Vector128.ShiftRightLogical(bk.AsUInt32(), 24), Vector128.Create(255u)))
                {
                    StraightScalar(backdrop[(4 * x)..], overlay[(4 * x)..], destination[(4 * x)..], 4, opacity);
                    continue;
                }

                Vector128<byte> ov = Vector128.Create(overlay.Slice(4 * x, 16));
                Vector128<uint> sa = Vector128.ShiftRightLogical((Vector128.ShiftRightLogical(ov.AsUInt32(), 24) * op) + round, 16);
                Vector128<byte> rep = (sa * Vector128.Create(0x01010101u)).AsByte();
                Vector128<ushort> aLo = Vector128.WidenLower(rep), aHi = Vector128.WidenUpper(rep);
                Vector128<ushort> rLo = Over(Premultiply(Vector128.WidenLower(ov), aLo), Vector128.WidenLower(bk), aLo);
                Vector128<ushort> rHi = Over(Premultiply(Vector128.WidenUpper(ov), aHi), Vector128.WidenUpper(bk), aHi);
                Vector128<byte> r = Vector128.Narrow(rLo, rHi) | Vector128.Create(0xFF000000u).AsByte();
                r.CopyTo(destination.Slice(4 * x, 16));
            }
        }

        if (x < pixels)
        {
            StraightScalar(backdrop[(4 * x)..], overlay[(4 * x)..], destination[(4 * x)..], pixels - x, opacity);
        }
    }

    /// <summary>Straight RGBA over opaque RGB: the same bytes as <see cref="OpaqueScalar"/>. Each step reads and writes 16 bytes at a 3-byte stride, so it needs 4 spare bytes after its 4 pixels, and the backdrop must not be the destination.</summary>
    public static void Opaque(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> overlay, Span<byte> destination, int pixels, uint opacity)
    {
        backdrop = backdrop[..(pixels * 3)];
        overlay = overlay[..(pixels * 4)];
        destination = destination[..(pixels * 3)];
        int x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var op = Vector128.Create(opacity);
            var round = Vector128.Create(32768u);
            for (; x + 6 <= pixels; x += 4)
            {
                Vector128<byte> ov = Vector128.Create(overlay.Slice(4 * x, 16));
                Vector128<byte> bk = Vector128.Shuffle(Vector128.Create(backdrop.Slice(3 * x, 16)), ExpandRgb);
                Vector128<uint> sa = Vector128.ShiftRightLogical((Vector128.ShiftRightLogical(ov.AsUInt32(), 24) * op) + round, 16);
                Vector128<byte> rep = (sa * Vector128.Create(0x01010101u)).AsByte();
                Vector128<ushort> aLo = Vector128.WidenLower(rep), aHi = Vector128.WidenUpper(rep);
                Vector128<ushort> rLo = Over(Premultiply(Vector128.WidenLower(ov), aLo), Vector128.WidenLower(bk), aLo);
                Vector128<ushort> rHi = Over(Premultiply(Vector128.WidenUpper(ov), aHi), Vector128.WidenUpper(bk), aHi);
                Vector128.Shuffle(Vector128.Narrow(rLo, rHi), PackRgb).CopyTo(destination.Slice(3 * x, 16));
            }
        }

        if (x < pixels)
        {
            OpaqueScalar(backdrop[(3 * x)..], overlay[(4 * x)..], destination[(3 * x)..], pixels - x, opacity);
        }
    }

    /// <summary>Premultiplied RGBA over premultiplied RGBA: the same bytes as <see cref="PremultipliedScalar"/>. Full opacity runs in vector lanes; any other opacity is scalar.</summary>
    public static void Premultiplied(ReadOnlySpan<byte> backdrop, ReadOnlySpan<byte> overlay, Span<byte> destination, int pixels, uint opacity)
    {
        backdrop = backdrop[..(pixels * 4)];
        overlay = overlay[..(pixels * 4)];
        destination = destination[..(pixels * 4)];
        int x = 0;
        if (opacity == 65536u)
        {
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<byte> pick = Vector256.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15, 19, 19, 19, 19, 23, 23, 23, 23, 27, 27, 27, 27, 31, 31, 31, 31);
                for (; x + 8 <= pixels; x += 8)
                {
                    Vector256<byte> ov = Vector256.Create(overlay.Slice(4 * x, 32));
                    Vector256<byte> bk = Vector256.Create(backdrop.Slice(4 * x, 32));
                    Vector256<byte> rep = Vector256.Shuffle(ov, pick);
                    Vector256<ushort> aLo = Vector256.WidenLower(rep), aHi = Vector256.WidenUpper(rep);
                    Vector256<ushort> rLo = Over(Vector256.WidenLower(ov), Vector256.WidenLower(bk), aLo);
                    Vector256<ushort> rHi = Over(Vector256.WidenUpper(ov), Vector256.WidenUpper(bk), aHi);
                    Vector256.Narrow(rLo, rHi).CopyTo(destination.Slice(4 * x, 32));
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; x + 4 <= pixels; x += 4)
                {
                    Vector128<byte> ov = Vector128.Create(overlay.Slice(4 * x, 16));
                    Vector128<byte> bk = Vector128.Create(backdrop.Slice(4 * x, 16));
                    Vector128<byte> rep = Vector128.Shuffle(ov, AlphaOfPixel);
                    Vector128<ushort> aLo = Vector128.WidenLower(rep), aHi = Vector128.WidenUpper(rep);
                    Vector128<ushort> rLo = Over(Vector128.WidenLower(ov), Vector128.WidenLower(bk), aLo);
                    Vector128<ushort> rHi = Over(Vector128.WidenUpper(ov), Vector128.WidenUpper(bk), aHi);
                    Vector128.Narrow(rLo, rHi).CopyTo(destination.Slice(4 * x, 16));
                }
            }
        }

        if (x < pixels)
        {
            PremultipliedScalar(backdrop[(4 * x)..], overlay[(4 * x)..], destination[(4 * x)..], pixels - x, opacity);
        }
    }
}
