using OneImage;

namespace OneImage.Tests.Hostile;

/// <summary>
/// Parameters and sample values far outside any sensible range. A float or double converted to an integer is out of range or NaN for
/// these; .NET 9 and later saturate (NaN gives 0) while .NET 8 gives int.MinValue, which turned a huge blur radius into a tiny one
/// and a huge sample into 0 instead of 255. Every case here must give the same, typed result on both frameworks.
/// </summary>
public class CastSaturationTests
{
    private static Image Ramp(int w, int h)
    {
        var px = new Rgba32[w * h];
        for (int i = 0; i < px.Length; i++)
        {
            px[i] = new Rgba32((byte)(i * 7), (byte)(i * 13), (byte)(i * 29), 255);
        }

        return Image.FromPixels<Rgba32>(px, w, h);
    }

    // The call either produces an image of sane size or throws one of the library's typed errors; nothing else may escape.
    private static (int Width, int Height)? Outcome(Func<Image> make)
    {
        try
        {
            Image img = make();
            Rgba32[] px = img.ToArray<Rgba32>();
            Assert.Equal(img.Width * img.Height, px.Length);
            return (img.Width, img.Height);
        }
        catch (Exception e) when (e is ImageException or ArgumentException)
        {
            return null;
        }
    }

    [Fact]
    public void HugeBlurRadiiAndSigmasBehaveAlike()
    {
        Image img = Ramp(12, 9);
        foreach (int radius in new[] { 4096 })
        {
            Rgba32[] box = img.BoxBlur(radius, linear: false, edge: EdgeMode.Mirror).ToArray<Rgba32>();
            Assert.Equal(108, box.Length);
            Assert.All(box, p => Assert.Equal(box[0], p)); // A box far wider than the image averages it to one color.
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => img.BoxBlur(int.MaxValue));

        foreach (double sigma in new[] { 1e9, 1e30, 1e300, double.MaxValue })
        {
            Rgba32[] blur = img.GaussianBlur(sigma, null, linear: false, edge: EdgeMode.Mirror).ToArray<Rgba32>();
            Assert.All(blur, p => Assert.Equal(blur[0], p));
            Assert.Equal(108, img.Sharpen(1, sigma, 0, linear: false).ToArray<Rgba32>().Length);
            Assert.Equal(108, img.GaussianBlur(sigma, 1, linear: true).ToArray<Rgba32>().Length);
        }
    }

    [Fact]
    public void NonFiniteParametersAreRefused()
    {
        Image img = Ramp(12, 9);
        Assert.Throws<ArgumentOutOfRangeException>(() => img.GaussianBlur(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => img.GaussianBlur(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => img.Rotate(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => img.Affine(double.NaN, 0, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => img.Affine(1, 0, 0, double.PositiveInfinity));
    }

    [Fact]
    public void HugeRotateAndAffineValuesAreHandledTheSameWay()
    {
        Image img = Ramp(12, 9);
        foreach (double degrees in new[] { 1e9, -1e15, 1e300, double.MaxValue, double.MinValue })
        {
            (int Width, int Height)? r = Outcome(() => img.Rotate(degrees));
            Assert.NotNull(r);
            Assert.InRange(r.Value.Width, 1, 100);
            Assert.InRange(r.Value.Height, 1, 100);
        }

        // A scale that large puts the output far beyond the size limits: a typed error, never a 1-pixel or empty image.
        Assert.Throws<ImageLimitException>(() => img.Affine(1e300, 0, 0, 1e300));
        Assert.Throws<ImageLimitException>(() => img.Affine(double.MaxValue, 0, 0, double.MaxValue));

        // Tiny scales are singular or collapse to the smallest image; either way the result is typed and sane.
        (int Width, int Height)? small = Outcome(() => img.Affine(1e-300, 0, 0, 1e-300));
        Assert.True(small is null || (small.Value.Width >= 1 && small.Value.Height >= 1));
    }

    [Fact]
    public void HugePadAndResizeSizesAreTypedErrors()
    {
        Image img = Ramp(12, 9);
        Assert.Null(Outcome(() => img.Pad(int.MaxValue, 0, 0, 0)));
        Assert.Null(Outcome(() => img.Pad(0, 0, int.MaxValue, int.MaxValue)));
        Assert.Null(Outcome(() => img.Pad(int.MinValue, 0, 0, 0)));
        Assert.Null(Outcome(() => img.Resize(int.MaxValue, 1, Fit.Stretch)));
        Assert.Null(Outcome(() => img.Resize(1, int.MaxValue, Fit.Stretch)));
        Assert.Null(Outcome(() => img.Resize(int.MaxValue, int.MaxValue, Fit.Cover)));
        Assert.Null(Outcome(() => img.Resize(-3, 5, Fit.Stretch)));
        Assert.Equal((1, 1), Outcome(() => img.Resize(1, 1, Fit.Stretch)));
    }

    [Fact]
    public void HugeVignetteAndGlowRadiiBehaveAlike()
    {
        Image img = Ramp(40, 30);
        foreach (double radius in new[] { 1e-300, 1e-30, 1e30, 1e300, double.MaxValue })
        {
            Assert.Equal((40, 30), Outcome(() => img.Vignette(null, radius, radius)));
            Assert.Equal((40, 30), Outcome(() => img.Glow(null, radius)));
        }
    }

    // Float samples that are NaN, infinite or far beyond the 8-bit range come out the same on every runtime: NaN and negative values
    // give 0, large and positive-infinite values give 255.
    private static readonly float[] Wild = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1e30f, -1e30f, 0.5f, 3e9f, -3e9f, 1e10f, 0.25f, 7f];

    private static string Dump(Image img) => string.Join(' ', img.ToArray<Rgba32>().Select(p => $"{p.R},{p.G},{p.B},{p.A}"));

    private static Image WildImage(bool inAlpha) =>
        Image.FromPixels<RgbaFloat>([.. Wild.Select(v => inAlpha ? new RgbaFloat(0.5f, 0.5f, 0.5f, v) : new RgbaFloat(v, v, v, 1f))], Wild.Length, 1);

    [Fact]
    public void WildFloatSamplesConvertTheSameOnEveryRuntime()
    {
        Assert.Equal("0,0,0,255 255,255,255,255 0,0,0,255 255,255,255,255 0,0,0,255 128,128,128,255 255,255,255,255 0,0,0,255 255,255,255,255 64,64,64,255 255,255,255,255", Dump(WildImage(false)));
        Assert.Equal("128,128,128,0 128,128,128,255 128,128,128,0 128,128,128,255 128,128,128,0 128,128,128,128 128,128,128,255 128,128,128,0 128,128,128,255 128,128,128,64 128,128,128,255", Dump(WildImage(true)));
    }

    [Fact]
    public void WildFloatSamplesThroughToneOpsAgreeAcrossRuntimes()
    {
        Image src = WildImage(false);
        Assert.Equal("0,0,0,255 255,255,255,255 0,0,0,255 255,255,255,255 0,0,0,255 172,153,119,255 255,255,255,255 0,0,0,255 255,255,255,255 86,77,60,255 255,255,255,255", Dump(src.Sepia()));
        Assert.Equal("0,0,0,255 255,255,255,255 0,0,0,255 255,255,255,255 0,0,0,255 186,186,186,255 255,255,255,255 0,0,0,255 255,255,255,255 136,136,136,255 255,255,255,255", Dump(src.Gamma(2.2)));
        Assert.Equal("0,0,0,255 255,255,255,255 0,0,0,255 255,255,255,255 0,0,0,255 143,143,143,255 255,255,255,255 0,0,0,255 255,255,255,255 63,63,63,255 255,255,255,255", Dump(src.Levels(0.1, 0.9, 1.2)));
        Assert.Equal("0,0,0,255 255,255,255,255 0,0,0,255 255,255,255,255 0,0,0,255 179,179,179,255 255,255,255,255 0,0,0,255 255,255,255,255 74,74,74,255 255,255,255,255", Dump(src.BrightnessContrast(0.2, 0.3)));
    }

    [Fact]
    public void WildFloatSamplesThroughResamplingAndFiltersStayTyped()
    {
        Image src = WildImage(false);
        Assert.Equal((23, 1), Outcome(() => src.Resize(23, 1, Fit.Stretch)));
        Assert.Equal((5, 1), Outcome(() => src.Resize(5, 1, Fit.Stretch)));
        Assert.Equal((7, 1), Outcome(() => src.Resize(7, 1, Fit.Stretch, linear: false)));
        Assert.Equal((11, 1), Outcome(() => src.GaussianBlur(1)));
        Assert.Equal((11, 1), Outcome(() => src.BoxBlur(1)));
        Assert.Equal((11, 1), Outcome(() => src.Sepia()));
        Assert.Equal((11, 1), Outcome(() => src.HistogramEqualization()));
    }
}
