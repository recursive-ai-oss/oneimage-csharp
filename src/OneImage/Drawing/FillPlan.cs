using System.Runtime.CompilerServices;
using OneImage.Kernels;

namespace OneImage.Drawing;

/// <summary>The options of one fill, after validation. Both <c>Image.Fill</c> and <c>Canvas.Fill</c> build this.</summary>
internal readonly record struct FillSettings(
    bool Antialias,
    IntersectionRule Rule,
    float Opacity,
    BlendMode Blend,
    AlphaComposition Composition,
    bool Linear,
    System.Numerics.Matrix3x2 Transform,
    float Tolerance,
    Path? Clip = null,
    IntersectionRule ClipRule = IntersectionRule.NonZero,
    SrcOverArithmetic Arithmetic = SrcOverArithmetic.Rounded)
{
    public static FillSettings Check(bool antialias, IntersectionRule rule, float opacity, BlendMode blend, AlphaComposition composition, bool linear, System.Numerics.Matrix3x2? transform, PixelFormat format, Path? clip = null, IntersectionRule clipRule = IntersectionRule.NonZero, SrcOverArithmetic arithmetic = SrcOverArithmetic.Rounded)
    {
        if (!SrcOverArithmeticNames.IsDefined(arithmetic))
        {
            throw new ArgumentOutOfRangeException(nameof(arithmetic));
        }

        if (!(opacity >= 0f && opacity <= 1f))
        {
            throw new ArgumentOutOfRangeException(nameof(opacity), "Opacity must be between 0 and 1.");
        }

        if (rule is not (IntersectionRule.NonZero or IntersectionRule.EvenOdd))
        {
            throw new ArgumentOutOfRangeException(nameof(rule));
        }

        if (clipRule is not (IntersectionRule.NonZero or IntersectionRule.EvenOdd))
        {
            throw new ArgumentOutOfRangeException(nameof(clipRule));
        }

        if (!BlendNames.IsDefined(blend))
        {
            throw new ArgumentOutOfRangeException(nameof(blend));
        }

        if (!BlendNames.IsDefined(composition))
        {
            throw new ArgumentOutOfRangeException(nameof(composition));
        }

        System.Numerics.Matrix3x2 m = transform ?? System.Numerics.Matrix3x2.Identity;
        if (!float.IsFinite(m.M11 + m.M12 + m.M21 + m.M22 + m.M31 + m.M32))
        {
            throw new ArgumentOutOfRangeException(nameof(transform), "The transform must be finite.");
        }

        if (format.Model is not (ColorModel.Rgb or ColorModel.Gray))
        {
            throw new ImageOperationException("Drawing works on RGB and gray images; convert CMYK and Lab first.");
        }

        if (!format.HasAlpha && !BlendNames.KeepsOpaqueBackdropOpaque(composition))
        {
            throw new ImageOperationException($"Composition {composition} would make an image without alpha transparent; add an alpha channel first.");
        }

        return new FillSettings(antialias, rule, opacity, blend, composition, linear, m, Path.DefaultTolerance, clip, clipRule, arithmetic);
    }
}

/// <summary>Everything a tile needs to paint a fill: the target format, the color source and how to combine it with the pixels.</summary>
// A value, so that a fill on a canvas allocates nothing for its plan; pass it by reference.
internal readonly struct FillPlan
{
    // The most channels a working pixel has and the most bytes a stored one has (four 32-bit floats).
    [InlineArray(4)]
    private struct Channels
    {
        private float _first;
    }

    [InlineArray(16)]
    private struct PixelBytes
    {
        private byte _first;
    }

    private readonly Channels _solid; // the color in the working format, when the brush is solid
    private readonly PixelBytes _replace; // what a fully covered pixel becomes, when that does not depend on the backdrop
    private readonly bool _hasReplace;

    private enum Fast
    {
        None,
        Rgba8,
        Rgb8,
        Rgba8Shift,
        Rgb8Shift,
        Rgba8PremultipliedShift,
    }

    private readonly Fast _fast;
    private readonly bool _opaqueReplace; // normal source-over at full opacity: an opaque brush pixel on a covered pixel is the result
    private readonly byte _cr, _cg, _cb;
    private readonly float _alpha255; // the color's alpha times opacity, 0..255, for the shift arithmetic
    private readonly float _fr, _fg, _fb, _alpha; // color in 0..255 and its alpha times opacity

    private readonly bool _lin8; // 8-bit sRGB storage blended in linear light, one run of covered pixels at a time
    private readonly PixelFormat _surface; // the straight float layout of a decoded run when _lin8

    private FillPlan(PixelFormat format, Brush brush, FillSettings s, float[]? solidWork, bool linear8)
    {
        this = default;
        Format = format;
        _lin8 = linear8;
        _surface = new PixelFormat(format.Model, SampleType.F32, format.Alpha);
        Work = new PixelFormat(format.Model, SampleType.F32, AlphaMode.Premultiplied);
        Brush = brush;
        Settings = s;
        Solid = brush.TryGetSolid(out Rgba32 color);
        if (!Solid)
        {
            _opaqueReplace = s.Blend == BlendMode.Normal && s.Composition == AlphaComposition.SrcOver && s.Opacity >= 1f;
            return;
        }

        int ch = Work.ChannelCount;
        Span<float> solid = ((Span<float>)_solid)[..ch];
        if (solidWork != null)
        {
            solidWork.CopyTo(solid);
        }
        else if (linear8)
        {
            LinearSolid8(color, format, solid);
        }
        else
        {
            Span<byte> px = [color.R, color.G, color.B, color.A];
            ConvertKernel.ConvertRow(px, PixelFormat.Rgba8, SpanCast.AsBytes(solid), Work, 1);
        }

        float alpha = solid[ch - 1] * s.Opacity;
        bool normalOver = s.Blend == BlendMode.Normal && s.Composition == AlphaComposition.SrcOver;
        if (normalOver && !s.Linear && s.Arithmetic == SrcOverArithmetic.Shift && format == PixelFormat.Rgba8)
        {
            _fast = Fast.Rgba8Shift;
        }
        else if (normalOver && !s.Linear && s.Arithmetic == SrcOverArithmetic.Shift && format == PixelFormat.Rgb8)
        {
            _fast = Fast.Rgb8Shift;
        }
        else if (normalOver && !s.Linear && s.Arithmetic == SrcOverArithmetic.Shift && format == PixelFormat.Rgba8Premultiplied)
        {
            _fast = Fast.Rgba8PremultipliedShift;
        }
        else if (normalOver && !s.Linear && format == PixelFormat.Rgba8)
        {
            _fast = Fast.Rgba8;
        }
        else if (normalOver && !s.Linear && format == PixelFormat.Rgb8)
        {
            _fast = Fast.Rgb8;
        }

        _cr = color.R;
        _cg = color.G;
        _cb = color.B;
        _fr = color.R;
        _fg = color.G;
        _fb = color.B;
        _alpha = color.A / 255f * s.Opacity;
        _alpha255 = color.A * s.Opacity;

        // A fully covered pixel's result does not depend on the backdrop for these combinations, so it can be written directly.
        Span<float> full = stackalloc float[4];
        full = full[..ch];
        full.Clear();
        if (s.Composition == AlphaComposition.Clear)
        {
            _hasReplace = true;
        }
        else if (s.Blend == BlendMode.Normal && s.Composition == AlphaComposition.Src)
        {
            _hasReplace = true;
            for (int i = 0; i < ch; i++)
            {
                full[i] = solid[i] * s.Opacity;
            }
        }
        else if (normalOver && alpha >= 1f)
        {
            _hasReplace = true;
            solid.CopyTo(full);
        }

        if (_hasReplace)
        {
            Span<byte> replace = ((Span<byte>)_replace)[..format.BytesPerPixel];
            if (_lin8)
            {
                Span<byte> px = stackalloc byte[16];
                px = px[.._surface.BytesPerPixel];
                ConvertKernel.ConvertRow(SpanCast.AsBytes(full), Work, px, _surface, 1);
                EncodeStorage(px, replace, 1);
            }
            else
            {
                ConvertKernel.ConvertRow(SpanCast.AsBytes(full), Work, replace, format, 1);
            }
        }
    }

    public PixelFormat Format { get; }

    public PixelFormat Work { get; }

    public Brush Brush { get; }

    public FillSettings Settings { get; }

    public bool Solid { get; }

    /// <summary>The plan of a fill; <paramref name="solidWork"/> overrides the working-format color of a solid brush.</summary>
    public static FillPlan Create(PixelFormat format, Brush brush, FillSettings settings, float[]? solidWork = null)
    {
        return new FillPlan(format, brush, settings, solidWork, false);
    }

    /// <summary>
    /// Whether a linear-light fill on pixels of <paramref name="format"/> in the default color space can blend the covered pixels
    /// alone: 8-bit gray or RGB, without premultiplied alpha. Other formats and tagged profiles convert whole tiles instead.
    /// </summary>
    public static bool CanBlendLinear8(PixelFormat format) =>
        format.Sample == SampleType.U8 && format.Alpha != AlphaMode.Premultiplied && format.Model is ColorModel.Rgb or ColorModel.Gray;

    /// <summary>The plan of a linear-light fill on 8-bit storage (see <see cref="CanBlendLinear8"/>); a solid brush's color is linearized here, so only other brushes need wrapping.</summary>
    public static FillPlan CreateLinear8(PixelFormat format, Brush brush, FillSettings settings) =>
        new FillPlan(format, brush, settings, null, true);

    /// <summary>The linear, premultiplied working-format color of an sRGB-encoded solid color, as the profile conversion of a one-pixel image gives it.</summary>
    private static void LinearSolid8(Rgba32 color, PixelFormat format, Span<float> v)
    {
        float a = color.A / 255f;
        if (format.Model == ColorModel.Gray)
        {
            // A gray fill color is the 8-bit gray of the color, as converting it to a gray image gives.
            Span<byte> rgba = [color.R, color.G, color.B, color.A];
            Span<byte> gray = stackalloc byte[2];
            ConvertKernel.ConvertRow(rgba, PixelFormat.Rgba8, gray, PixelFormat.GrayAlpha8, 1);
            v[0] = SrgbTables.ToLinear8[gray[0]] * a;
        }
        else
        {
            v[0] = SrgbTables.ToLinear8[color.R] * a;
            v[1] = SrgbTables.ToLinear8[color.G] * a;
            v[2] = SrgbTables.ToLinear8[color.B] * a;
        }

        v[^1] = a;
    }

    private void EncodeStorage(ReadOnlySpan<byte> surface, Span<byte> storage, int n) =>
        LinearLightKernel.Encode(SpanCast.As<float>(surface), Work.ColorChannels, Format.HasAlpha, storage, n);

    /// <summary>Paints the rasterized coverage in <paramref name="s"/> into <paramref name="tile"/> (a tile in <see cref="Format"/>, rows of Tile.Size pixels).</summary>
    public void Paint(Span<byte> tile, int tw, int th, int originX, int originY, RasterScratch s)
    {
        int bpp = Format.BytesPerPixel;
        for (int r = 0; r < th; r++)
        {
            int a = s.SpanStart[r], b = s.SpanEnd[r];
            if (a >= b)
            {
                continue;
            }

            ReadOnlySpan<float> cov = s.Coverage.AsSpan(r * Tile.Size, Tile.Size);
            Span<byte> row = tile.Slice(r * Tile.Size * bpp, tw * bpp);
            switch (_fast)
            {
                case Fast.Rgba8:
                    PaintRgba8(row, cov, a, b);
                    break;
                case Fast.Rgb8:
                    PaintRgb8(row, cov, a, b);
                    break;
                case Fast.Rgba8Shift:
                case Fast.Rgb8Shift:
                case Fast.Rgba8PremultipliedShift:
                    PaintShift(row, cov, a, b);
                    break;
                default:
                    PaintGeneral(row, cov, a, b, originX, originY + r, s);
                    break;
            }
        }
    }

    private void PaintRgba8(Span<byte> row, ReadOnlySpan<float> cov, int a, int b)
    {
        for (int x = a; x < b; x++)
        {
            float c = cov[x];
            if (c <= 0f)
            {
                continue;
            }

            float sa = c * _alpha;
            Span<byte> p = row.Slice(x * 4, 4);
            if (sa >= 1f)
            {
                p[0] = _cr;
                p[1] = _cg;
                p[2] = _cb;
                p[3] = 255;
                continue;
            }

            byte ba = p[3];
            float oa, k;
            if (ba == 255)
            {
                oa = 255f;
                k = sa;
            }
            else if (ba == 0)
            {
                // Nothing underneath: the straight color stands, only its alpha is partial.
                p[0] = _cr;
                p[1] = _cg;
                p[2] = _cb;
                p[3] = (byte)((sa * 255f) + 0.5f);
                continue;
            }
            else
            {
                float baf = ba * (1f / 255f);
                float ra = sa + (baf * (1f - sa));
                oa = ra * 255f;
                k = sa / ra;
            }

            p[0] = (byte)(p[0] + ((_fr - p[0]) * k) + 0.5f);
            p[1] = (byte)(p[1] + ((_fg - p[1]) * k) + 0.5f);
            p[2] = (byte)(p[2] + ((_fb - p[2]) * k) + 0.5f);
            p[3] = (byte)(oa + 0.5f);
        }
    }

    // Normal source-over in the shift arithmetic (see SrcOverArithmetic.Shift): the source alpha is the coverage times the color's alpha times opacity,
    // rounded to 8 bits, and the pixel then follows the integer formula, so a fully covered pixel is exactly what the formula gives.
    private void PaintShift(Span<byte> row, ReadOnlySpan<float> cov, int a, int b)
    {
        int bpp = _fast == Fast.Rgb8Shift ? 3 : 4;
        for (int x = a; x < b; x++)
        {
            float c = cov[x];
            if (c <= 0f)
            {
                continue;
            }

            int sa = Math.Min(255, (int)((c * _alpha255) + 0.5f));
            if (sa <= 0)
            {
                continue;
            }

            Span<byte> p = row.Slice(x * bpp, bpp);
            switch (_fast)
            {
                case Fast.Rgba8Shift:
                    ShiftOverKernel.StraightPixel(p, ShiftOverKernel.Div255(_cr * sa), ShiftOverKernel.Div255(_cg * sa), ShiftOverKernel.Div255(_cb * sa), sa, p);
                    break;
                case Fast.Rgb8Shift:
                    ShiftOverKernel.OpaquePixel(p, ShiftOverKernel.Div255(_cr * sa), ShiftOverKernel.Div255(_cg * sa), ShiftOverKernel.Div255(_cb * sa), sa, p);
                    break;
                default:
                    ShiftOverKernel.PremultipliedPixel(p, ShiftOverKernel.Div255(_cr * sa), ShiftOverKernel.Div255(_cg * sa), ShiftOverKernel.Div255(_cb * sa), sa, p);
                    break;
            }
        }
    }

    private void PaintRgb8(Span<byte> row, ReadOnlySpan<float> cov, int a, int b)
    {
        for (int x = a; x < b; x++)
        {
            float c = cov[x];
            if (c <= 0f)
            {
                continue;
            }

            float sa = c * _alpha;
            Span<byte> p = row.Slice(x * 3, 3);
            if (sa >= 1f)
            {
                p[0] = _cr;
                p[1] = _cg;
                p[2] = _cb;
                continue;
            }

            p[0] = (byte)(p[0] + ((_fr - p[0]) * sa) + 0.5f);
            p[1] = (byte)(p[1] + ((_fg - p[1]) * sa) + 0.5f);
            p[2] = (byte)(p[2] + ((_fb - p[2]) * sa) + 0.5f);
        }
    }

    // Any format, any blend mode and brush: the operator is applied at full strength to a run of pixels and the result is
    // mixed back with the backdrop by the coverage. For Normal/source-over that equals scaling the alpha by the coverage.
    private void PaintGeneral(Span<byte> row, ReadOnlySpan<float> cov, int a, int b, int originX, int y, RasterScratch s)
    {
        int bpp = Format.BytesPerPixel;
        ReadOnlySpan<byte> replace = ((ReadOnlySpan<byte>)_replace)[..bpp];
        int x = a;
        while (x < b)
        {
            if (cov[x] <= 0f)
            {
                x++;
                continue;
            }

            if (_hasReplace && cov[x] >= 1f)
            {
                int e = x;
                while (e < b && cov[e] >= 1f)
                {
                    e++;
                }

                if (bpp == 4)
                {
                    SpanCast.As<uint>(row.Slice(x * 4, (e - x) * 4)).Fill(BitConverter.ToUInt32(replace));
                }
                else
                {
                    for (int i = x; i < e; i++)
                    {
                        replace.CopyTo(row.Slice(i * bpp, bpp));
                    }
                }

                x = e;
                continue;
            }

            int end = x + 1;
            while (end < b && cov[end] > 0f && (!_hasReplace || cov[end] < 1f))
            {
                end++;
            }

            BlendRun(row, cov, x, end, originX, y, s);
            x = end;
        }
    }

    private void BlendRun(Span<byte> row, ReadOnlySpan<float> cov, int x0, int x1, int originX, int y, RasterScratch s)
    {
        int n = x1 - x0;
        int ch = Work.ChannelCount;
        int count = n * ch;
        int bpp = Format.BytesPerPixel;
        Span<byte> stored = row.Slice(x0 * bpp, n * bpp);

        // Linear light on 8-bit storage: the run is decoded to straight linear floats and encoded back, so only covered pixels pay.
        PixelFormat fmt = Format;
        Span<byte> pixels = stored;
        if (_lin8)
        {
            fmt = _surface;
            pixels = s.LinearBytes.AsSpan(0, n * _surface.BytesPerPixel);
        }

        bool decoded = !_lin8;
        Span<float> rgba = default;
        if (!Solid)
        {
            rgba = s.BrushRow.AsSpan(0, n * 4);
            if (Brush.ReadsBackdrop)
            {
                if (!decoded)
                {
                    LinearLightKernel.Decode(stored, Work.ColorChannels, Format.HasAlpha, SpanCast.As<float>(pixels), n);
                    decoded = true;
                }

                Span<float> backdrop = s.Straight.AsSpan(0, n * 4);
                ConvertKernel.ConvertRow(pixels, fmt, SpanCast.AsBytes(backdrop), PixelFormat.RgbaF32, n);
                Brush.FillRow(originX + x0, y, backdrop, rgba);
            }
            else
            {
                Brush.FillRow(originX + x0, y, rgba);
            }

            // Opaque brush colors over fully covered pixels replace them: no need to read the backdrop and blend.
            if (_opaqueReplace && AllOpaqueAndCovered(cov.Slice(x0, n), rgba))
            {
                if (_lin8)
                {
                    ConvertKernel.ConvertRow(SpanCast.AsBytes(rgba), PixelFormat.RgbaF32, pixels, fmt, n);
                    EncodeStorage(pixels, stored, n);
                }
                else if (Format == PixelFormat.Rgba8)
                {
                    BrushKernel.RgbaF32ToRgba8(rgba, pixels);
                }
                else
                {
                    ConvertKernel.ConvertRow(SpanCast.AsBytes(rgba), PixelFormat.RgbaF32, pixels, Format, n);
                }

                return;
            }
        }

        if (!decoded)
        {
            LinearLightKernel.Decode(stored, Work.ColorChannels, Format.HasAlpha, SpanCast.As<float>(pixels), n);
        }

        Span<float> back = s.Back.AsSpan(0, count), over = s.Over.AsSpan(0, count), result = s.Result.AsSpan(0, count);
        ConvertKernel.ConvertRow(pixels, fmt, SpanCast.AsBytes(back), Work, n);
        if (Solid)
        {
            ReadOnlySpan<float> solid = ((ReadOnlySpan<float>)_solid)[..ch];
            for (int i = 0; i < n; i++)
            {
                solid.CopyTo(over.Slice(i * ch, ch));
            }
        }
        else
        {
            ConvertKernel.ConvertRow(SpanCast.AsBytes(rgba), PixelFormat.RgbaF32, SpanCast.AsBytes(over), Work, n);
        }

        FillSettings st = Settings;
        BlendKernel.Row(st.Blend, back, over, result, Work.ColorChannels, st.Opacity, st.Composition);
        for (int i = 0; i < n; i++)
        {
            float c = cov[x0 + i];
            if (c < 1f)
            {
                for (int k = 0; k < ch; k++)
                {
                    int j = (i * ch) + k;
                    result[j] = back[j] + ((result[j] - back[j]) * c);
                }
            }
        }

        ConvertKernel.ConvertRow(SpanCast.AsBytes(result), Work, pixels, fmt, n);
        if (_lin8)
        {
            EncodeStorage(pixels, stored, n);
        }
    }

    private static bool AllOpaqueAndCovered(ReadOnlySpan<float> cov, ReadOnlySpan<float> rgba)
    {
        for (int i = 0; i < cov.Length; i++)
        {
            if (cov[i] < 1f || rgba[(i * 4) + 3] < 1f)
            {
                return false;
            }
        }

        return true;
    }
}
