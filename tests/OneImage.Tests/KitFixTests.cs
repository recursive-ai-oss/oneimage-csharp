using System.Buffers.Binary;
using OneImage.Tests.Png;

namespace OneImage.Tests;

/// <summary>Behaviors pinned by the oneimage-kit conformance suite: EXIF orientation carry-through, 16-bit gray+alpha, and malformed containers.</summary>
public class KitFixTests
{
    private static byte[] Data(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "kitfix", name));

    private static byte[] ExifWithOrientation(ushort type, int orientation)
    {
        // A big-endian TIFF structure with one IFD0 entry: Orientation.
        byte[] e = new byte[8 + 2 + 12 + 4];
        "MM"u8.CopyTo(e);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(10), 0x0112);
        BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(12), type);
        BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(14), 1);
        if (type == 3)
        {
            BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(18), (ushort)orientation);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(18), (uint)orientation);
        }

        return e;
    }

    private static byte[] PngWithExif(byte[] exif)
    {
        byte[] ihdr = MiniPng.Ihdr(4, 2);
        byte[] raw = MiniPng.RawRgba(MiniPng.Rgba(4, 2, 10, 20, 30, 255), 4, 2);
        return MiniPng.Concat(MiniPng.Signature, MiniPng.Chunk("IHDR", ihdr), MiniPng.Chunk("eXIf", exif), MiniPng.Chunk("IDAT", MiniPng.Zlib(raw)), MiniPng.Chunk("IEND", []));
    }

    private static readonly LoadOptions KeepPixels = new() { AutoOrient = false };

    [Fact]
    public void PngExifOrientationIsReportedWhenAutoOrientIsOff()
    {
        Image img = Image.Load(PngWithExif(ExifWithOrientation(3, 6)), KeepPixels);
        Assert.Equal(6, img.Metadata.Orientation);
        Assert.Equal(4, img.Width);
        // With auto-orient on the pixels are turned upright and the tag reset.
        Image upright = Image.Load(PngWithExif(ExifWithOrientation(3, 6)));
        Assert.Equal(1, upright.Metadata.Orientation);
        Assert.Equal(2, upright.Width);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpg")]
    [InlineData("webp")]
    [InlineData("tif")]
    public void StoredOrientationSurvivesSavingToEveryFormat(string ext)
    {
        Image src = Image.Load(PngWithExif(ExifWithOrientation(3, 6)), KeepPixels);
        using var ms = new MemoryStream();
        IImageFormat format = ImageConfiguration.Default.FindByExtension("." + ext)!;
        src.Save(ms, format);
        Image back = Image.Load(ms.ToArray(), KeepPixels);
        Assert.Equal(6, back.Metadata.Orientation);
        Assert.Equal(src.Width, back.Width);

        // Through a second hop (saved file to another format) the tag still describes the same stored pixels.
        using var ms2 = new MemoryStream();
        back.Save(ms2, ImageConfiguration.Default.FindByExtension(".png")!);
        Assert.Equal(6, Image.Load(ms2.ToArray(), KeepPixels).Metadata.Orientation);
    }

    [Fact]
    public void ExifTagsOfTheWrongTypeReadAsNull()
    {
        Assert.Equal(6, ExifData.Parse(ExifWithOrientation(3, 6)).Orientation);
        Assert.Null(ExifData.Parse(ExifWithOrientation(4, 6)).Orientation);
    }

    [Fact]
    public void GrayAlpha16RoundTripsThroughPngAndTiff()
    {
        var px = new GrayAlpha16[6 * 3];
        for (int i = 0; i < px.Length; i++)
        {
            px[i] = new GrayAlpha16((ushort)((i * 3571) + 1), (ushort)(65535 - (i * 2911)));
        }

        Image img = Image.FromPixels<GrayAlpha16>(px, 6, 3);
        Assert.Equal(PixelFormat.GrayAlpha16, img.Format);
        foreach (string ext in new[] { ".png", ".tif" })
        {
            using var ms = new MemoryStream();
            img.Save(ms, ImageConfiguration.Default.FindByExtension(ext)!);
            Image back = Image.Load(ms.ToArray());
            Assert.Equal(PixelFormat.GrayAlpha16, back.Format);
            Assert.Equal(px, back.ToArray<GrayAlpha16>());
            Assert.Equal(img.ToArray<Rgba64>(), back.ToArray<Rgba64>());
        }

        using var png = new MemoryStream();
        img.Save(png, PngFormat.Instance);
        byte[] file = png.ToArray();
        Assert.Equal(4, file[25]);
        Assert.Equal(16, file[24]);
    }

    [Fact]
    public void GrayAlpha16ConvertsAndResizes()
    {
        var px = new GrayAlpha16[8 * 8];
        Array.Fill(px, new GrayAlpha16(40000, 32768));
        Image img = Image.FromPixels<GrayAlpha16>(px, 8, 8);
        Rgba32 p = img.ConvertTo(PixelFormat.Rgba8).ToArray<Rgba32>()[0];
        Assert.Equal(156, p.R);
        Assert.InRange(p.A, 127, 129);
        Image small = img.Resize(width: 4, height: 4);
        Assert.Equal(PixelFormat.GrayAlpha16, small.Format);
        GrayAlpha16 q = small.ToArray<GrayAlpha16>()[5];
        Assert.InRange(q.V, 39990, 40010);
        Assert.InRange(q.A, 32760, 32776);
    }

    [Theory]
    [InlineData("associated")]
    [InlineData("unassociated")]
    public void GrayAlpha16TiffDecodesAndIdentifies(string kind)
    {
        byte[] tif = Data($"gray-alpha16-{kind}.tif");
        ImageInfo info = Image.Identify(tif);
        Assert.Equal(41, info.Width);
        Image img = Image.Load(tif);
        Assert.Equal(PixelFormat.GrayAlpha16, img.Format);
        Image expected = Image.Load(Data($"gray-alpha16-{kind}.expected.png"));
        Assert.Equal(expected.ToArray<Rgba64>(), img.ToArray<Rgba64>());
    }

    [Fact]
    public void OutOfOrderApngSequenceIsAnError()
    {
        Assert.Throws<ImageFormatException>(() => Image.Load(Data("bad-apng-fdat-sequence.png")));
    }

    [Fact]
    public void WebPAnimationFlagWithoutAnimChunkIsAnError()
    {
        Assert.Throws<ImageFormatException>(() => Image.Load(Data("anim-chunk-missing.webp")));
    }

    [Fact]
    public void Bmp56ByteHeaderAppliesTheAlphaMask()
    {
        Image img = Image.Load(Data("bitfields-56-header.bmp"));
        Assert.True(img.Format.HasAlpha);
        Assert.Equal(Image.Load(Data("bitfields-56-header.expected.png")).ToArray<Rgba32>(), img.ToArray<Rgba32>());
    }

    [Fact]
    public void IcoEntryRunningPastTheEndIsRefused()
    {
        Assert.Throws<ImageFormatException>(() => Image.Load(Data("ico-entry-past-end.ico")));
    }
}
