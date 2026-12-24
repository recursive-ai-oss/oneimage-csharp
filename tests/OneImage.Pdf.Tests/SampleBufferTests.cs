using System.Globalization;
using System.Text;
using OneImage.Pdf.Render;

namespace OneImage.Pdf.Tests;

/// <summary>JPEG sample buffers are reused from one decode to the next; the pixels do not depend on what a buffer held before.</summary>
[Collection(LimitTests.CollectionName)]
public class SampleBufferTests
{
    [Fact]
    public void AReturnedBufferIsRentedAgain()
    {
        byte[] first = SampleBuffers.Rent(5 << 20);
        SampleBuffers.Return(first);
        Assert.Same(first, SampleBuffers.Rent(4 << 20));
        Assert.NotSame(first, SampleBuffers.Rent(4 << 20));
        GC.KeepAlive(first);
    }

    /// <summary>One page for each JPEG, each a different size and shade.</summary>
    private static byte[] Scans(params (int Side, byte Shade)[] images)
    {
        var objects = new List<byte[]> { TestPdf.Ascii("<< /Type /Catalog /Pages 2 0 R >>"), null! };
        var kids = new StringBuilder();
        foreach ((int side, byte shade) in images)
        {
            int page = objects.Count + 1;
            kids.Append(CultureInfo.InvariantCulture, $"{page} 0 R ");
            objects.Add(TestPdf.Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents {page + 1} 0 R /Resources << /XObject << /I {page + 2} 0 R >> >> >>"));
            objects.Add(TestPdf.Stream("", TestPdf.Ascii("q 200 0 0 200 0 0 cm /I Do Q")));
            var pixels = new Rgb24[side * side];
            for (int p = 0; p < pixels.Length; p++)
            {
                pixels[p] = new Rgb24(shade, (byte)(p / side), (byte)(p % side));
            }

            using var canvas = new Canvas(side, side, PixelFormat.Rgb8);
            canvas.CopyFrom<Rgb24>(pixels, new ImageRect(0, 0, side, side));
            var jpeg = new MemoryStream();
            canvas.Snapshot().Save(jpeg, JpegFormat.Instance);
            objects.Add(TestPdf.Stream($"/Type /XObject /Subtype /Image /Width {side} /Height {side} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", jpeg.ToArray()));
        }

        objects[1] = TestPdf.Ascii($"<< /Type /Pages /Kids [{kids}] /Count {images.Length} >>");
        return TestPdf.Build(objects);
    }

    [Fact]
    public void PagesDrawnThroughReusedBuffersMatchPagesDrawnAlone()
    {
        (int, byte)[] images = [(900, 30), (700, 200), (900, 120), (1100, 60)];
        var options = new PdfRenderOptions { Dpi = 72 };
        Rgba32[][] alone = images.Select(i => RenderTests.Load(Scans(i), options).ToArray<Rgba32>()).ToArray();
        Image image = RenderTests.Load(Scans(images), options);

        for (int i = 0; i < 12; i++)
        {
            image.ReleaseDecodedPixels();
            Assert.Equal(alone[i % 4], image.Frames[i % 4].ToImage().ToArray<Rgba32>());
        }

        Parallel.For(0, 48, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            image.Frames[i % 4].ReleaseDecodedPixels();
            Assert.Equal(alone[(i + 1) % 4], image.Frames[(i + 1) % 4].ToImage().ToArray<Rgba32>());
        });
    }
}
