using System.Numerics;
using OneImage.Drawing;

namespace OneImage.Svg.Render;

/// <summary>
/// Paints a raster picture through a placement matrix, sampling bilinearly (or the nearest pixel) with the border pixels extended, so that
/// the edge of a fill that only partly covers a border pixel still gets picture color and the fill's anti-aliasing gives the soft edge.
/// </summary>
internal sealed class SampledBrush : Brush
{
    private readonly SampledPixels _pixels;
    private readonly Matrix3x2 _inverse;
    private readonly bool _nearest;
    private readonly bool _bicubic;

    /// <param name="pixels">The picture.</param>
    /// <param name="placement">Maps picture pixel coordinates to canvas pixel coordinates (row vectors).</param>
    /// <param name="nearest">Take the nearest pixel instead of interpolating.</param>
    /// <param name="bicubic">Interpolate with the Mitchell-Netravali cubic (4 by 4 pixels) instead of bilinearly.</param>
    public SampledBrush(SampledPixels pixels, Matrix3x2 placement, bool nearest, bool bicubic = false)
    {
        _pixels = pixels;
        _nearest = nearest;
        _bicubic = bicubic;
        if (!Matrix3x2.Invert(placement, out _inverse))
        {
            _inverse = Matrix3x2.Identity;
        }
    }

    public override void FillRow(int x, int y, Span<float> rgba)
    {
        Rgba32[] data = _pixels.Pixels;
        int w = _pixels.Width;
        int h = _pixels.Height;
        Matrix3x2 m = _inverse;
        double py = y + 0.5;
        int n = rgba.Length / 4;
        const float k = 1f / 255f;
        for (int i = 0; i < n; i++)
        {
            double px = x + i + 0.5;
            double u = (px * m.M11) + (py * m.M21) + m.M31;
            double v = (px * m.M12) + (py * m.M22) + m.M32;
            int o = i * 4;
            if (!(Math.Abs(u) < 1e9 && Math.Abs(v) < 1e9))
            {
                rgba.Slice(o, 4).Clear();
                continue;
            }

            if (_nearest)
            {
                Rgba32 p = data[(Math.Clamp((int)Math.Floor(v), 0, h - 1) * w) + Math.Clamp((int)Math.Floor(u), 0, w - 1)];
                rgba[o] = p.R * k;
                rgba[o + 1] = p.G * k;
                rgba[o + 2] = p.B * k;
                rgba[o + 3] = p.A * k;
                continue;
            }

            // Sample positions are pixel centers, so the four neighbors of (u, v) start half a pixel up and left.
            double su = u - 0.5;
            double sv = v - 0.5;
            double fu0 = Math.Floor(su);
            double fv0 = Math.Floor(sv);
            if (_bicubic)
            {
                Cubic(data, w, h, fu0, fv0, (float)(su - fu0), (float)(sv - fv0), rgba.Slice(o, 4));
                continue;
            }

            float fx = (float)(su - fu0);
            float fy = (float)(sv - fv0);
            int x0 = Math.Clamp((int)fu0, 0, w - 1);
            int x1 = Math.Clamp((int)fu0 + 1, 0, w - 1);
            int y0 = Math.Clamp((int)fv0, 0, h - 1);
            int y1 = Math.Clamp((int)fv0 + 1, 0, h - 1);
            Rgba32 a = data[(y0 * w) + x0];
            Rgba32 b = data[(y0 * w) + x1];
            Rgba32 c = data[(y1 * w) + x0];
            Rgba32 d = data[(y1 * w) + x1];
            float wa = (1 - fx) * (1 - fy);
            float wb = fx * (1 - fy);
            float wc = (1 - fx) * fy;
            float wd = fx * fy;

            // Interpolate premultiplied so a transparent pixel's color does not bleed into its neighbors.
            float aa = a.A * wa, ab = b.A * wb, ac = c.A * wc, ad = d.A * wd;
            float alpha = aa + ab + ac + ad;
            if (alpha <= 0)
            {
                rgba.Slice(o, 4).Clear();
                continue;
            }

            float inv = 1f / alpha;
            rgba[o] = ((a.R * aa) + (b.R * ab) + (c.R * ac) + (d.R * ad)) * inv * k;
            rgba[o + 1] = ((a.G * aa) + (b.G * ab) + (c.G * ac) + (d.G * ad)) * inv * k;
            rgba[o + 2] = ((a.B * aa) + (b.B * ab) + (c.B * ac) + (d.B * ad)) * inv * k;
            rgba[o + 3] = alpha * k;
        }
    }

    // Mitchell-Netravali weights (B = C = 1/3) for the four taps around a position whose fraction is t.
    private static void Weights(float t, Span<float> wt)
    {
        static float K(float x)
        {
            x = Math.Abs(x);
            const float b = 1f / 3f;
            const float c = 1f / 3f;
            if (x < 1)
            {
                return (((12 - (9 * b) - (6 * c)) * x * x * x) + ((-18 + (12 * b) + (6 * c)) * x * x) + (6 - (2 * b))) / 6f;
            }

            return x < 2 ? (((-b - (6 * c)) * x * x * x) + (((6 * b) + (30 * c)) * x * x) + (((-12 * b) - (48 * c)) * x) + ((8 * b) + (24 * c))) / 6f : 0f;
        }

        wt[0] = K(t + 1);
        wt[1] = K(t);
        wt[2] = K(1 - t);
        wt[3] = K(2 - t);
    }

    // Four by four taps, border pixels extended, interpolated premultiplied; a negative lobe can overshoot, so the result is clamped.
    private static void Cubic(Rgba32[] data, int w, int h, double fu0, double fv0, float fx, float fy, Span<float> rgba)
    {
        Span<float> wx = stackalloc float[4];
        Span<float> wy = stackalloc float[4];
        Weights(fx, wx);
        Weights(fy, wy);
        float r = 0, g = 0, b = 0, a = 0;
        for (int j = 0; j < 4; j++)
        {
            int yy = Math.Clamp((int)fv0 - 1 + j, 0, h - 1);
            for (int i = 0; i < 4; i++)
            {
                int xx = Math.Clamp((int)fu0 - 1 + i, 0, w - 1);
                Rgba32 p = data[(yy * w) + xx];
                float k = wx[i] * wy[j] * p.A;
                r += p.R * k;
                g += p.G * k;
                b += p.B * k;
                a += k;
            }
        }

        if (a <= 0)
        {
            rgba.Clear();
            return;
        }

        float inv = 1f / a;
        rgba[0] = Math.Clamp(r * inv / 255f, 0f, 1f);
        rgba[1] = Math.Clamp(g * inv / 255f, 0f, 1f);
        rgba[2] = Math.Clamp(b * inv / 255f, 0f, 1f);
        rgba[3] = Math.Clamp(a / 255f, 0f, 1f);
    }
}
