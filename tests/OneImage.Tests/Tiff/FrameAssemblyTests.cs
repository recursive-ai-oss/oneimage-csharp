namespace OneImage.Tests.Tiff;

/// <summary>Assembling, selecting and saving multi-frame images.</summary>
public sealed class FrameAssemblyTests
{
    private static Image Gen(int w, int h, int seed)
    {
        var px = new Rgb24[w * h];
        var rnd = new Random(seed);
        for (int i = 0; i < px.Length; i++)
        {
            px[i] = new Rgb24((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256));
        }

        return Image.FromPixels<Rgb24>(px, w, h);
    }

    private static Image GenGray(int w, int h)
    {
        var px = new Gray8[w * h];
        for (int i = 0; i < px.Length; i++)
        {
            px[i] = new Gray8((byte)(i * 7));
        }

        return Image.FromPixels<Gray8>(px, w, h);
    }

    private static Image GenRgba(int w, int h)
    {
        var px = new Rgba32[w * h];
        for (int i = 0; i < px.Length; i++)
        {
            px[i] = new Rgba32((byte)i, (byte)(i * 3), (byte)(i * 5), (byte)(255 - (i % 200)));
        }

        return Image.FromPixels<Rgba32>(px, w, h);
    }

    private static byte[] Save(Image img, IImageFormat format)
    {
        using var ms = new MemoryStream();
        img.Save(ms, format);
        return ms.ToArray();
    }

    private static byte[] Raw(ImageFrame f) => System.Runtime.InteropServices.MemoryMarshal.AsBytes(f.ToArray<Rgba32>().AsSpan()).ToArray();

    private static void AssertSame(ImageFrame expected, ImageFrame actual)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        Assert.Equal(Raw(expected), Raw(actual));
    }

    private static Image ThreePageTiff(out Image[] sources)
    {
        sources = [Gen(30, 20, 1), GenGray(11, 40), GenRgba(64, 9)];
        return Image.Load(Save(Image.FromFrames(sources), TiffFormat.Instance));
    }

    [Fact]
    public void DropPageTwoOfThreePageTiff()
    {
        Image doc = ThreePageTiff(out Image[] src);
        Assert.Equal(3, doc.FrameCount);
        Assert.Equal(PixelFormat.Gray8, doc.Frames[1].Format);

        Image two = Image.Load(Save(doc.RemoveFrame(1), TiffFormat.Instance));
        Assert.Equal(2, two.FrameCount);
        AssertSame(src[0].Frames[0], two.Frames[0]);
        AssertSame(src[2].Frames[0], two.Frames[1]);
        Assert.Equal(PixelFormat.Rgba8, two.Frames[1].Format);
        Assert.Equal(1, two.Frames[1].Index);
    }

    [Fact]
    public void AssemblingSeparatelyLoadedImages()
    {
        Image png = Image.Load(Save(Gen(40, 25, 5), PngFormat.Instance));
        Image jpg = Image.Load(Save(Gen(33, 17, 6), JpegFormat.Instance));
        Image gen = GenRgba(12, 50);
        Image book = Image.FromFrames([png, jpg, gen]);
        Assert.Equal(3, book.FrameCount);
        Assert.Null(book.SourceFormat);

        Image back = Image.Load(Save(book, TiffFormat.Instance));
        Assert.Equal(3, back.FrameCount);
        AssertSame(png.Frames[0], back.Frames[0]);
        AssertSame(jpg.Frames[0], back.Frames[1]);
        AssertSame(gen.Frames[0], back.Frames[2]);
    }

    [Fact]
    public void SelectAndReorder()
    {
        Image doc = ThreePageTiff(out Image[] src);
        Image sel = doc.SelectFrames(2, 0, 2);
        Assert.Equal(3, sel.FrameCount);
        Image back = Image.Load(Save(sel, TiffFormat.Instance));
        AssertSame(src[2].Frames[0], back.Frames[0]);
        AssertSame(src[0].Frames[0], back.Frames[1]);
        AssertSame(src[2].Frames[0], back.Frames[2]);

        Image fromFrames = Image.FromFrames(doc.Frames.Reverse());
        Assert.Equal([30, 11, 64], fromFrames.Frames.Select(f => f.Width).Reverse().ToArray());
        Assert.Equal([0, 1, 2], fromFrames.Frames.Select(f => f.Index).ToArray());
    }

    [Fact]
    public void ErrorsAreTyped()
    {
        Image doc = ThreePageTiff(out _);
        Assert.Throws<ArgumentException>(() => Image.FromFrames(Array.Empty<Image>()));
        Assert.Throws<ArgumentException>(() => Image.FromFrames(Array.Empty<ImageFrame>()));
        Assert.Throws<ArgumentNullException>(() => Image.FromFrames((IEnumerable<Image>)null!));
        Assert.Throws<ArgumentNullException>(() => Image.FromFrames(new Image[] { null! }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Image.FromFrames([doc], loopCount: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.RemoveFrame(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.RemoveFrame(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.SelectFrames(0, 3));
        Assert.Throws<ArgumentException>(() => doc.SelectFrames());
        Assert.Throws<ImageOperationException>(() => doc.Frames[0].ToImage().RemoveFrame(0));
    }

    [Fact]
    public void DelaysAndLoopCountAreKeptAndRoundTripThroughGif()
    {
        Image Solid(byte r, byte g, byte b)
        {
            var px = new Rgba32[16 * 16];
            Array.Fill(px, new Rgba32(r, g, b, 255));
            return Image.FromPixels<Rgba32>(px, 16, 16);
        }

        Image a = Solid(255, 0, 0);
        Image b = Solid(0, 255, 0);
        Image c = Solid(0, 0, 255);
        ImageFrame[] frames = [a.Frames[0], b.Frames[0], c.Frames[0]];
        Assert.All(frames, f => Assert.Equal(TimeSpan.Zero, f.Delay));

        // Delays come from a decoded animation, then survive selection.
        Image anim = Image.Load(Save(Image.FromFrames(frames, loopCount: 3), GifFormat.Instance));
        Assert.Equal(3, anim.FrameCount);
        Assert.Equal(3, anim.LoopCount);

        Image picked = anim.SelectFrames(2, 1);
        Assert.Equal(3, picked.LoopCount);
        Image again = Image.Load(Save(Image.FromFrames(picked.Frames, 5), GifFormat.Instance));
        Assert.Equal(2, again.FrameCount);
        Assert.Equal(5, again.LoopCount);
        Assert.Equal(anim.Frames[2].Delay, again.Frames[0].Delay);
        Assert.Equal(anim.Frames[1].Delay, again.Frames[1].Delay);
        AssertSame(anim.Frames[2], again.Frames[0]);
        AssertSame(anim.Frames[1], again.Frames[1]);
    }

    [Fact]
    public void WebPAnimationKeepsFramesAndRefusesDifferentSizes()
    {
        Image a = GenRgba(20, 20);
        Image b = Gen(20, 20, 9);
        var opts = new SaveOptions { EncoderOptions = new WebPEncoderOptions { Lossless = true } };
        using var ms = new MemoryStream();
        Image.FromFrames([a, b], loopCount: 2).Save(ms, WebPFormat.Instance, opts);
        Image back = Image.Load(ms.ToArray());
        Assert.Equal(2, back.FrameCount);
        Assert.Equal(2, back.LoopCount);
        AssertSame(a.Frames[0], back.Frames[0]);
        AssertSame(b.Frames[0], back.Frames[1]);

        Assert.Throws<ImageOperationException>(() => Image.FromFrames([a, GenRgba(10, 20)]).Save(new MemoryStream(), WebPFormat.Instance, opts));
    }
}
