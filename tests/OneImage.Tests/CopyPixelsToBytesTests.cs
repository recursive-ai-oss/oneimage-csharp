using System.Runtime.InteropServices;

namespace OneImage.Tests;

public class CopyPixelsToBytesTests
{
    private static byte[] Png(PixelFormat format, int width, int height)
    {
        using var canvas = new Canvas(width, height, PixelFormat.Rgba8);
        for (int y = 0; y < height; y += 7)
        {
            for (int x = 0; x < width; x += 3)
            {
                canvas[x, y] = new Rgba32((byte)x, (byte)y, (byte)(x + y), (byte)(x * y));
            }
        }

        var stream = new MemoryStream();
        canvas.Snapshot().ConvertTo(format).Save(stream, PngFormat.Instance);
        return stream.ToArray();
    }

    private static byte[] Typed(Image image, ImageRect rect)
    {
        var pixels = new Rgba32[rect.Width * rect.Height];
        image.CopyPixelsTo<Rgba32>(pixels, rect);
        return MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
    }

    [Fact]
    public void BytesAreTheRgbaPixelsOfAnyFormat()
    {
        foreach (PixelFormat format in new[] { PixelFormat.Rgba8, PixelFormat.Rgb8, PixelFormat.Gray8, PixelFormat.Rgba16 })
        {
            byte[] file = Png(format, 300, 270);
            foreach (ImageRect rect in new[] { new ImageRect(0, 0, 300, 270), new ImageRect(120, 100, 31, 33) })
            {
                byte[] expected = Typed(Image.Load(file), rect);
                byte[] bytes = new byte[expected.Length + 3];
                Image image = Image.Load(file);

                image.CopyPixelsTo(bytes, rect); // an array argument picks the byte form
                Assert.Equal(expected, bytes[..expected.Length]);
                Assert.Equal(new byte[3], bytes[expected.Length..]);

                Array.Clear(bytes);
                image.Frames[0].CopyPixelsTo(bytes.AsSpan(), rect, useRegionCache: false);
                Assert.Equal(expected, bytes[..expected.Length]);
            }
        }
    }

    [Fact]
    public void ADestinationOneByteShortIsRefused()
    {
        Image image = Image.Load(Png(PixelFormat.Rgba8, 20, 10));
        Assert.Throws<ArgumentException>("destination", () => image.CopyPixelsTo(new byte[799], new ImageRect(0, 0, 20, 10)));
        Assert.Throws<ArgumentException>("destination", () => image.Frames[0].CopyPixelsTo(new byte[799], new ImageRect(0, 0, 20, 10)));
    }

    [Fact]
    public void ReadingWhileOtherThreadsDecodeGivesTheSameBytes()
    {
        byte[] file = Png(PixelFormat.Rgba8, 400, 300);
        var rect = new ImageRect(3, 5, 350, 280);
        byte[] expected = Typed(Image.Load(file), rect);
        Image shared = Image.Load(file);
        Parallel.For(0, 32, i =>
        {
            byte[] bytes = new byte[expected.Length];
            (i % 2 == 0 ? shared : Image.Load(file)).CopyPixelsTo(bytes, rect);
            Assert.Equal(expected, bytes);
        });
    }
}
