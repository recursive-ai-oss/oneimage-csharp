using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OneImage.Drawing;
using Path = OneImage.Drawing.Path;
using OneImage.Kernels;
using OneImage.Layers;
using Xunit;

namespace OneImage.Tests.Composite;

public class ShiftOverTests
{
    // The formula, written independently of the kernels: premultiplied source round(c*sa/255), destination term (d*(256-sa))>>8.
    private static int Expected(int c, int sa, int d) => Math.Min(255, ((c * sa) + 127) / 255 + ((d * (256 - sa)) >> 8));

    [Fact]
    public void OpaqueBackdropFollowsTheFormulaForEverySourceAlphaAndBackdrop()
    {
        // Every (color, alpha, backdrop) triple through the scalar reference and the public Composite on RGBA and on RGB.
        byte[] over = new byte[256 * 256 * 4];
        for (int a = 0; a < 256; a++)
        {
            for (int s = 0; s < 256; s++)
            {
                int i = ((a * 256) + s) * 4;
                over[i] = (byte)s;
                over[i + 1] = (byte)(255 - s);
                over[i + 2] = (byte)((s * 7) & 255);
                over[i + 3] = (byte)a;
            }
        }

        Image overlay = Image.FromPixels<Rgba32>(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Rgba32>(over), 256, 256);
        for (int d = 0; d < 256; d++)
        {
            var back = new Rgba32[256 * 256];
            Array.Fill(back, new Rgba32((byte)d, (byte)(d ^ 0x55), (byte)(255 - d), 255));
            Rgba32[] got = Image.FromPixels<Rgba32>(back, 256, 256).Composite(overlay, SrcOverArithmetic.Shift).ToArray<Rgba32>();
            var back3 = new Rgb24[256 * 256];
            Array.Fill(back3, new Rgb24((byte)d, (byte)(d ^ 0x55), (byte)(255 - d)));
            Rgb24[] got3 = Image.FromPixels<Rgb24>(back3, 256, 256).Composite(overlay, SrcOverArithmetic.Shift).ToArray<Rgb24>();
            for (int i = 0; i < got.Length; i++)
            {
                int sa = over[(i * 4) + 3];
                var e = new Rgba32(
                    (byte)Expected(over[i * 4], sa, d),
                    (byte)Expected(over[(i * 4) + 1], sa, d ^ 0x55),
                    (byte)Expected(over[(i * 4) + 2], sa, 255 - d),
                    255);
                if (!got[i].Equals(e) || !got3[i].Equals(new Rgb24(e.R, e.G, e.B)))
                {
                    Assert.Fail($"d={d} pixel {i}: expected {e}, rgba {got[i]}, rgb {got3[i]}");
                }
            }
        }
    }

    [Fact]
    public void BrowserProbeValuesAreReproduced()
    {
        // Values read back from a browser's 2D canvas: a gray source (255) with alpha 128 over opaque gray backdrops, and black with alpha 3 over 200.
        (int d, int expected)[] white128 = [(0, 128), (1, 128), (17, 136), (51, 153), (64, 160), (100, 178), (128, 192), (129, 192), (170, 213), (200, 228), (254, 255), (255, 255)];
        foreach ((int d, int e) in white128)
        {
            Image b = Image.FromPixels<Rgba32>([new Rgba32((byte)d, (byte)d, (byte)d, 255)], 1, 1);
            Image o = Image.FromPixels<Rgba32>([new Rgba32(255, 255, 255, 128)], 1, 1);
            Assert.Equal(e, b.Composite(o, SrcOverArithmetic.Shift).ToArray<Rgba32>()[0].R);
        }

        Image back = Image.FromPixels<Rgba32>([new Rgba32(200, 200, 200, 255)], 1, 1);
        Image black3 = Image.FromPixels<Rgba32>([new Rgba32(0, 0, 0, 3)], 1, 1);
        Assert.Equal(197, back.Composite(black3, SrcOverArithmetic.Shift).ToArray<Rgba32>()[0].R);
        Assert.Equal(198, back.Composite(black3).ToArray<Rgba32>()[0].R); // the default rounds to nearest
    }

    [Fact]
    public void TransparentBackdropKeepsTheSourceAndAZeroAlphaSourceChangesNothing()
    {
        Image clear = Image.FromPixels<Rgba32>([new Rgba32(10, 20, 30, 0), new Rgba32(1, 2, 3, 77)], 2, 1);
        Image src = Image.FromPixels<Rgba32>([new Rgba32(200, 100, 50, 255), new Rgba32(9, 9, 9, 0)], 2, 1);
        Rgba32[] got = clear.Composite(src, SrcOverArithmetic.Shift).ToArray<Rgba32>();
        Assert.Equal(new Rgba32(200, 100, 50, 255), got[0]);
        Assert.Equal(new Rgba32(1, 2, 3, 77), got[1]);
    }

    [Fact]
    public void DefaultOutputAndDescriptorsAreUnchanged()
    {
        var rng = new Random(5);
        var a = new Rgba32[300 * 200];
        var b = new Rgba32[300 * 200];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = new Rgba32((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
            b[i] = new Rgba32((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        }

        Image back = Image.FromPixels<Rgba32>(a, 300, 200);
        Image over = Image.FromPixels<Rgba32>(b, 300, 200);
        Rgba32[] plain = back.Composite(over, 3, -2, 0.6f).ToArray<Rgba32>();
        Rgba32[] explicitRounded = back.Composite(over, SrcOverArithmetic.Rounded, 3, -2, 0.6f).ToArray<Rgba32>();
        Assert.Equal(plain, explicitRounded);
        Assert.NotEqual(plain, back.Composite(over, SrcOverArithmetic.Shift, 3, -2, 0.6f).ToArray<Rgba32>());

        // The descriptor of a default composite does not mention the arithmetic.
        Assert.DoesNotContain(back.Composite(over).Root.Descriptor.Parameters, p => p.Name == "arithmetic");
        Assert.Contains(back.Composite(over, SrcOverArithmetic.Shift).Root.Descriptor.Parameters, p => p is { Name: "arithmetic", Value: "shift-256" });
    }

    [Fact]
    public void OtherBlendModesAndLinearLightKeepTheirArithmetic()
    {
        var rng = new Random(8);
        var a = new Rgba32[64 * 64];
        var b = new Rgba32[64 * 64];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = new Rgba32((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), 255);
            b[i] = new Rgba32((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        }

        Image back = Image.FromPixels<Rgba32>(a, 64, 64);
        Image over = Image.FromPixels<Rgba32>(b, 64, 64);
        Assert.Equal(
            back.Composite(over, 0, 0, 1f, false, BlendMode.Multiply).ToArray<Rgba32>(),
            back.Composite(over, SrcOverArithmetic.Shift, 0, 0, 1f, false, BlendMode.Multiply).ToArray<Rgba32>());
        Assert.Equal(
            back.Composite(over, 0, 0, 1f, true).ToArray<Rgba32>(),
            back.Composite(over, SrcOverArithmetic.Shift, 0, 0, 1f, true).ToArray<Rgba32>());
    }

    [Fact]
    public void UndefinedArithmeticIsRejected()
    {
        Image px = Image.FromPixels<Rgba32>([new Rgba32(1, 2, 3, 4)], 1, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => px.Composite(px, (SrcOverArithmetic)7));
    }

    private static byte[] Noise(int pixels, int seed, bool opaque)
    {
        var rng = new Random(seed);
        byte[] b = new byte[pixels * 4];
        rng.NextBytes(b);
        for (int i = 0; i < pixels; i++)
        {
            int pick = rng.Next(10);
            if (opaque || pick < 5)
            {
                b[(i * 4) + 3] = 255;
            }
            else if (pick == 5)
            {
                b[(i * 4) + 3] = 0;
            }
            else if (pick == 6)
            {
                b[(i * 4) + 3] = (byte)rng.Next(1, 4);
            }
        }

        return b;
    }

    [Fact]
    public void VectorKernelsEqualTheirScalarReferencesOnEveryWidthAndOpacity()
    {
        Console.WriteLine($"Vector512: {Vector512.IsHardwareAccelerated}, Vector256: {Vector256.IsHardwareAccelerated}, Vector128: {Vector128.IsHardwareAccelerated}, Avx2.IsSupported: {Avx2.IsSupported}");
        foreach (int width in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17, 31, 33, 127, 128, 257, 1000 })
        {
            foreach (uint opacity in new[] { 65536u, 32768u, 0u, 1234u, 65535u })
            {
                for (int seed = 0; seed < 6; seed++)
                {
                    bool opaqueBack = seed < 3; // runs of opaque backdrop take the vector lanes
                    byte[] back = Noise(width, seed + 10, opaqueBack);
                    byte[] over = Noise(width, seed + 40, false);
                    byte[] expected = new byte[width * 4];
                    byte[] got = new byte[width * 4];
                    ShiftOverKernel.StraightScalar(back, over, expected, width, opacity);
                    ShiftOverKernel.Straight(back, over, got, width, opacity);
                    Assert.Equal(expected, got);

                    // In place, as the layer compositor does it.
                    byte[] inPlace = (byte[])back.Clone();
                    ShiftOverKernel.Straight(inPlace, over, inPlace, width, opacity);
                    Assert.Equal(expected, inPlace);

                    ShiftOverKernel.PremultipliedScalar(back, over, expected, width, opacity);
                    ShiftOverKernel.Premultiplied(back, over, got, width, opacity);
                    Assert.Equal(expected, got);

                    byte[] back3 = new byte[(width * 3) + 4];
                    new Random(seed).NextBytes(back3);
                    byte[] e3 = new byte[(width * 3) + 4];
                    byte[] g3 = new byte[(width * 3) + 4];
                    ShiftOverKernel.OpaqueScalar(back3.AsSpan(0, width * 3), over, e3, width, opacity);
                    ShiftOverKernel.Opaque(back3.AsSpan(0, width * 3), over, g3, width, opacity);
                    Assert.Equal(e3.AsSpan(0, width * 3).ToArray(), g3.AsSpan(0, width * 3).ToArray());
                }
            }
        }
    }

    [Fact]
    public void PremultipliedKernelIsTheFormulaOnEveryChannel()
    {
        for (int a = 0; a < 256; a += 5)
        {
            for (int d = 0; d < 256; d += 3)
            {
                byte[] back = [(byte)d, (byte)d, (byte)d, (byte)d];
                byte[] over = [(byte)(a / 2), (byte)(a / 3), (byte)a, (byte)a];
                byte[] got = new byte[4];
                ShiftOverKernel.Premultiplied(back, over, got, 1, 65536u);
                Assert.Equal((byte)Math.Min(255, (a / 2) + ((d * (256 - a)) >> 8)), got[0]);
                Assert.Equal((byte)Math.Min(255, a + ((d * (256 - a)) >> 8)), got[3]);
            }
        }
    }

    [Fact]
    public void SemiTransparentBackdropIsPremultipliedComposedAndDivided()
    {
        // 50% black over a 50% white pixel: premultiplied white 255*128/255 = 128 -> 128*(256-128)>>8 = 64; alpha 128 + (128*128>>8 = 64) = 192; 64*255/192 = 85.
        byte[] got = new byte[4];
        ShiftOverKernel.Straight([255, 255, 255, 128], [0, 0, 0, 128], got, 1, 65536u);
        Assert.Equal(new byte[] { 85, 85, 85, 192 }, got);
    }

    [Fact]
    public void CanvasFillUsesTheArithmeticOfTheCanvas()
    {
        Rgba32 bg = new(200, 200, 200, 255);
        Path rect = Path.Rectangle(0, 0, 40, 40);
        Rgba32[] plain = Draw(SrcOverArithmetic.Rounded, bg, rect, PixelFormat.Rgba8);
        Rgba32[] shift = Draw(SrcOverArithmetic.Shift, bg, rect, PixelFormat.Rgba8);
        Assert.Equal(new Rgba32(198, 198, 198, 255), plain[5 * 40 + 5]);
        Assert.Equal(new Rgba32(197, 197, 197, 255), shift[5 * 40 + 5]);
        Assert.Equal(shift, Draw(SrcOverArithmetic.Shift, bg, rect, PixelFormat.Rgb8));
        Assert.Equal(shift, Draw(SrcOverArithmetic.Shift, bg, rect, PixelFormat.Rgba8Premultiplied));

        // A partly covered pixel uses sa = round(coverage * alpha); a covered pixel is the formula.
        Rgba32[] edge = Draw(SrcOverArithmetic.Shift, bg, Path.Rectangle(0, 0, 10.5f, 40), PixelFormat.Rgba8);
        int sa = (int)((0.5f * 3f) + 0.5f);
        Assert.Equal(Expected(0, sa, 200), edge[10].R);
    }

    private static Rgba32[] Draw(SrcOverArithmetic arithmetic, Rgba32 bg, Path path, PixelFormat format)
    {
        using var canvas = new Canvas(40, 40, format) { SrcOverArithmetic = arithmetic };
        canvas.Fill(bg);
        canvas.Fill(new Rgba32(0, 0, 0, 3), path);
        return canvas.Snapshot().ToArray<Rgba32>();
    }

    [Fact]
    public void ImageFillAndCanvasFillAgree()
    {
        Path tri = Path.ParseSvg("M2 2 L38 5 L20 37 Z");
        using var canvas = new Canvas(40, 40, PixelFormat.Rgba8) { SrcOverArithmetic = SrcOverArithmetic.Shift };
        canvas.Fill(new Rgba32(30, 90, 160, 255));
        canvas.Fill(new Rgba32(250, 10, 40, 90), tri);
        Image img = Image.FromPixels<Rgba32>(Enumerable.Repeat(new Rgba32(30, 90, 160, 255), 1600).ToArray(), 40, 40)
            .Fill(new Rgba32(250, 10, 40, 90), tri, SrcOverArithmetic.Shift);
        Assert.Equal(canvas.Snapshot().ToArray<Rgba32>(), img.ToArray<Rgba32>());
    }

    [Fact]
    public void DocumentLayersFollowTheArithmetic()
    {
        Rgba32 bg = new(200, 120, 40, 255);
        Rgba32[] layer = LayersNoise(64, 64);
        Image reference = Image.FromPixels<Rgba32>(Enumerable.Repeat(bg, 64 * 64).ToArray(), 64, 64);
        reference = reference.Composite(Image.FromPixels<Rgba32>(layer, 64, 64), SrcOverArithmetic.Shift, 0, 0, 0.75f);
        foreach (bool viaProperty in new[] { false, true })
        {
            using var doc = new Document(64, 64, new DocumentOptions { Background = bg, SrcOverArithmetic = viaProperty ? SrcOverArithmetic.Rounded : SrcOverArithmetic.Shift });
            PixelLayer l = doc.CreatePixelLayer("a", 64, 64, 0, 0);
            l.Pixels.CopyFrom<Rgba32>(layer, new ImageRect(0, 0, 64, 64));
            l.Opacity = 0.75f;
            doc.Root.Add(l);
            if (viaProperty)
            {
                doc.Render().ToArray<Rgba32>();
                doc.SrcOverArithmetic = SrcOverArithmetic.Shift; // changing it redraws
            }

            Assert.Equal(reference.ToArray<Rgba32>(), doc.Render().ToArray<Rgba32>());
        }
    }

    private static Rgba32[] LayersNoise(int w, int h)
    {
        var rng = new Random(77);
        var px = new Rgba32[w * h];
        for (int i = 0; i < px.Length; i++)
        {
            px[i] = new Rgba32((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        }

        return px;
    }
}
