namespace OneImage.Tests;

/// <summary>
/// The 8- and 16-bit conversion paths (lookup grids, tabulated curves) against the exact float pipeline, and the 16-bit rounding rule.
/// Over a dense lattice (including gamut-edge colors where a table clips) nearly every sample is within two steps and the mean error is
/// a fraction of a step. The profiles are small synthetic ones with sharp table features and a steep inverse power curve.
/// </summary>
public class FastPathAccuracyTests
{
    private static ColorProfile Load(string name) => ColorProfile.FromIcc(File.ReadAllBytes(ColorTestUtil.TestDataPath("icc/" + name)));

    private static (float Mean, float Within2) StepDifference(ColorTransform t, int inChannels, int stepsPerAxis)
    {
        var inputs = new List<float>();
        long total = 1;
        for (int i = 0; i < inChannels; i++)
        {
            total *= stepsPerAxis;
        }

        for (long n = 0; n < total; n++)
        {
            long r = n;
            for (int c = 0; c < inChannels; c++)
            {
                int idx = (int)(r % stepsPerAxis);
                r /= stepsPerAxis;
                inputs.Add((float)Math.Round(idx * 255.0 / (stepsPerAxis - 1)) / 255f);
            }
        }

        float[] src = inputs.ToArray();
        int count = (int)total;
        float[] fast = new float[count * t.OutChannels];
        float[] exact = new float[count * t.OutChannels];
        t.ConvertFast(src, fast, count);
        t.ConvertExact(src, exact, count);
        double sum = 0;
        int within = 0;
        for (int i = 0; i < fast.Length; i++)
        {
            // What an 8-bit buffer would hold: clamped to the range.
            float a = Math.Clamp(fast[i], 0f, 1f) * 255f;
            float b = Math.Clamp(exact[i], 0f, 1f) * 255f;
            sum += Math.Abs(a - b);
            if (Math.Abs(a - b) <= 2f)
            {
                within++;
            }
        }

        return ((float)(sum / fast.Length), (float)within / fast.Length);
    }

    [Theory]
    [InlineData("rgb-lut8-v2.icc", "srgb", RenderingIntent.Perceptual, true)]
    [InlineData("rgb-lut8-v2.icc", "srgb", RenderingIntent.AbsoluteColorimetric, false)]
    [InlineData("srgb", "rgb-lut8-v2.icc", RenderingIntent.RelativeColorimetric, true)]
    [InlineData("srgb", "sRGB_v4_ICC_preference.icc", RenderingIntent.Perceptual, true)]
    [InlineData("sRGB_v4_ICC_preference.icc", "srgb", RenderingIntent.Saturation, true)]
    public void RgbTablesAgreeWithExactEvaluation(string from, string to, RenderingIntent intent, bool bpc)
    {
        ColorProfile s = from == "srgb" ? ColorProfile.Srgb : Load(from);
        ColorProfile d = to == "srgb" ? ColorProfile.Srgb : Load(to);
        ColorTransform t = ColorTransform.Get(s, d, intent, bpc);
        Assert.True(t.UsesGrid);
        (float mean, float within) = StepDifference(t, 3, 27);
        Assert.True(mean <= 0.3f && within >= 0.99f, $"mean {mean} within {within}");
    }

    [Theory]
    [InlineData(RenderingIntent.RelativeColorimetric, true)]
    [InlineData(RenderingIntent.Perceptual, false)]
    public void CmykTablesAgreeWithExactEvaluation(RenderingIntent intent, bool bpc)
    {
        ColorTransform t = ColorTransform.Get(Load("cmyk-mab-v4.icc"), ColorProfile.Srgb, intent, bpc);
        (float mean, float within) = StepDifference(t, 4, 11);
        Assert.True(mean <= 0.4f && within >= 0.95f, $"mean {mean} within {within}");
    }

    [Fact]
    public void EncodingIntoAPurePowerCurveIsAccurateNearBlack()
    {
        ColorTransform t = ColorTransform.Get(ColorProfile.LinearSrgb, Load("matrix-v2-curv-gamma24.icc"), RenderingIntent.RelativeColorimetric, false);
        Assert.False(t.UsesGrid);
        var src = new float[256 * 3];
        for (int i = 0; i < 256; i++)
        {
            // Dense near black, where the inverse curve is steepest.
            float v = i < 128 ? i * (1f / 255f) * 0.02f : (i - 127) / 128f;
            src[i * 3] = src[(i * 3) + 1] = src[(i * 3) + 2] = v;
        }

        var fast = new float[src.Length];
        var exact = new float[src.Length];
        t.ConvertFast(src, fast, 256);
        t.ConvertExact(src, exact, 256);
        for (int i = 0; i < src.Length; i++)
        {
            Assert.True(Math.Abs(fast[i] - exact[i]) * 255f <= 0.1f, $"sample {i}: {fast[i]} vs {exact[i]}");
        }
    }

    [Fact]
    public void HalfFloatRoundsToSixteenBitsHalfUpOfTheExactProduct()
    {
        // 0.501953125 = 257/512 is exactly representable as a half; times 65535 it is 32895.498..., so it rounds to 32895.
        var px = new[] { new RgbaHalf((Half)0.501953125f, (Half)0.5f, (Half)0.25f, (Half)1f) };
        Image img = Image.FromPixels(px, 1, 1);
        Rgb48 rgb = img.ConvertTo(PixelFormat.Rgb16).ToArray<Rgb48>()[0];
        Assert.Equal((ushort)32895, rgb.R);
        Assert.Equal((ushort)32768, rgb.G);
        Assert.Equal((ushort)16384, rgb.B);
        Rgba64 rgba = img.ConvertTo(PixelFormat.Rgba16).ToArray<Rgba64>()[0];
        Assert.Equal((ushort)32895, rgba.R);
        Assert.Equal((ushort)65535, rgba.A);
    }

    [Fact]
    public void FloatToSixteenBitRoundsHalfUpForEveryHalfFloatInUnitRange()
    {
        for (int bits = 0; bits <= 0x3C00; bits++)
        {
            float v = (float)BitConverter.UInt16BitsToHalf((ushort)bits);
            double exact = Math.Floor((v * 65535.0) + 0.5);
            Assert.Equal((ushort)exact, OneImage.Kernels.ConvertKernel.FloatToU16(v));
        }
    }
}
