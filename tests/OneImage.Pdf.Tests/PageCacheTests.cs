using System.Globalization;
using System.Text;
using OneImage.Pdf.Render;

namespace OneImage.Pdf.Tests;

/// <summary>
/// What the pages of a loaded document keep between draws: bounded by <see cref="PdfRenderLimits.MaxDocumentCacheBytes"/>, given back by
/// <c>ReleaseDecodedPixels</c>, and rebuilt to the same pixels. Whether a page was kept is seen from whether drawing it decodes its image
/// again; the decode count and the heap are process-wide, so these tests run alone.
/// </summary>
[Collection(LimitTests.CollectionName)]
public class PageCacheTests
{
    /// <summary>Pages of <paramref name="side"/> points, each filled by its own gray image of as many pixels (4 bytes a pixel once kept).</summary>
    private static byte[] Scans(int pages, int side, int extraBytes = 0)
    {
        var objects = new List<byte[]> { TestPdf.Ascii("<< /Type /Catalog /Pages 2 0 R >>"), null! };
        var kids = new StringBuilder();
        for (int i = 0; i < pages; i++)
        {
            int page = 3 + (i * 3);
            kids.Append(CultureInfo.InvariantCulture, $"{page} 0 R ");
            objects.Add(TestPdf.Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {side} {side}] /Contents {page + 1} 0 R /Resources << /XObject << /I {page + 2} 0 R >> >> >>"));
            objects.Add(TestPdf.Stream("", TestPdf.Ascii($"q {side} 0 0 {side} 0 0 cm /I Do Q")));
            var samples = new byte[side * side];
            for (int p = 0; p < samples.Length; p++)
            {
                samples[p] = (byte)((p / side) + (i * 37));
            }

            objects.Add(TestPdf.Deflated($"/Type /XObject /Subtype /Image /Width {side} /Height {side} /ColorSpace /DeviceGray /BitsPerComponent 8", samples));
        }

        if (extraBytes > 0)
        {
            objects.Add(TestPdf.Stream("", new byte[extraBytes]));
        }

        objects[1] = TestPdf.Ascii($"<< /Type /Pages /Kids [{kids}] /Count {pages} >>");
        return TestPdf.Build(objects);
    }

    private static PdfRenderOptions Keeping(long bytes) => new() { Dpi = 72, Limits = new PdfRenderLimits { MaxDocumentCacheBytes = bytes } };

    private static Rgba32[] Draw(Image image, int page) => image.Frames[page].ToImage().ToArray<Rgba32>();

    /// <summary>How many images drawing the page decodes: none when the page was kept.</summary>
    private static long Decodes(Image image, int page, Rgba32[] expected)
    {
        long before = PageRender.DecodeCount;
        Assert.Equal(expected, Draw(image, page));
        return PageRender.DecodeCount - before;
    }

    [Fact]
    public void OverTheLimitThePagesDrawnLongestAgoAreDropped()
    {
        // Pictures of 1 MB each: two pages fit in the 2.5 MB left beside the parsed objects' 4 MiB.
        Image image = RenderTests.Load(Scans(4, 512), Keeping((4 << 20) + 2_500_000));
        Rgba32[][] pixels = Enumerable.Range(0, 4).Select(i => Draw(image, i)).ToArray();

        Assert.Equal(0, Decodes(image, 3, pixels[3]));
        Assert.Equal(0, Decodes(image, 2, pixels[2]));
        Assert.Equal(1, Decodes(image, 0, pixels[0])); // Drops page 3, drawn before page 2.
        Assert.Equal(0, Decodes(image, 2, pixels[2]));
        Assert.Equal(1, Decodes(image, 3, pixels[3]));
    }

    [Fact]
    public void ThePageDrawnLastIsKeptEvenOverTheLimit()
    {
        Image image = RenderTests.Load(Scans(2, 512), Keeping(0));
        Rgba32[] first = Draw(image, 0);
        Assert.Equal(0, Decodes(image, 0, first));
        Draw(image, 1);
        Assert.Equal(1, Decodes(image, 0, first));
    }

    [Fact]
    public void ReleaseDecodedPixelsDropsThePage()
    {
        Image image = RenderTests.Load(Scans(2, 256), new PdfRenderOptions { Dpi = 72 });
        Rgba32[] first = Draw(image, 0), second = Draw(image, 1);

        image.Frames[0].ReleaseDecodedPixels();
        Assert.Equal(1, Decodes(image, 0, first));
        Assert.Equal(0, Decodes(image, 1, second));

        // Through an image made from the frame, drawn at another size.
        Image small = image.Frames[0].ToImage().Resize(width: 100);
        small.ToArray<Rgba32>();
        small.ReleaseDecodedPixels();
        Assert.Equal(1, Decodes(image, 0, first));

        image.ReleaseDecodedPixels();
        Assert.Equal(1, Decodes(image, 0, first));
        Assert.Equal(1, Decodes(image, 1, second));
    }

    [Fact]
    public void ADroppedPageDoesNotReportTheSameImageAgain()
    {
        var log = new PdfOmittedContentLog();
        var options = new PdfRenderOptions { Dpi = 72, OmittedContent = log, Limits = new PdfRenderLimits { MaxImagePixels = 100 } };
        Image image = RenderTests.Load(Scans(1, 64), options);
        Draw(image, 0);
        image.ReleaseDecodedPixels();
        Draw(image, 0);
        Assert.Single(log.Items);
    }

    [Fact]
    public void DrawsRunningWhilePagesAreDroppedGiveTheSamePixels()
    {
        byte[] pdf = Scans(5, 300);
        Image reference = RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72 });
        Rgba32[][] pixels = Enumerable.Range(0, 5).Select(i => Draw(reference, i)).ToArray();
        Image image = RenderTests.Load(pdf, Keeping((4 << 20) + 400_000));

        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            int page = (i * 7) % 5;
            if (i % 3 == 0)
            {
                image.Frames[(i / 3) % 5].ReleaseDecodedPixels();
            }

            Assert.Equal(pixels[page], Draw(image, page));
        });
    }

    [Fact]
    public void PagingThroughADocumentDoesNotGrowTheHeap()
    {
        const int Pages = 24;
        // Each page keeps a picture of 4 MB: 96 MB in all without a limit.
        Image image = RenderTests.Load(Scans(Pages, 1000), Keeping(14_000_000));
        Draw(image, 0);
        image.ReleaseDecodedPixels();
        long start = Survivors();

        for (int i = 0; i < Pages; i++)
        {
            Draw(image, i);
        }

        long kept = Survivors() - start;
        image.ReleaseDecodedPixels();
        long released = Survivors() - start;
        GC.KeepAlive(image);

        Assert.True(kept < 24_000_000, $"{kept} bytes kept after {Pages} pages, {released} after releasing them");
        Assert.True(released < kept - 6_000_000, $"{kept} bytes kept, {released} after releasing");
    }

    [Fact]
    public void LoadingFromMemoryDoesNotCopyTheFile()
    {
        byte[] pdf = Scans(1, 64, extraBytes: 20 << 20);
        RenderTests.Load(Scans(1, 64), new PdfRenderOptions()).ToArray<Rgba32>();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Image image = RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72 });
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        image.ToArray<Rgba32>();
        Assert.True(allocated < 4 << 20, $"{allocated} bytes allocated by loading a file of {pdf.Length}");
    }

    [Fact]
    public void APageIsDrawnFromAStreamThatIsGone()
    {
        byte[] pdf = Scans(1, 128, extraBytes: 1 << 20);
        var load = new LoadOptions { Configuration = new ImageConfiguration().Add(new PdfFormat(new PdfRenderOptions { Dpi = 72 })) };
        Rgba32[] expected = RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72 }).ToArray<Rgba32>();
        Image image = Image.Load(new MemoryStream(pdf), load);
        Survivors();

        // A buffer given back to the pool too early would be rented, and overwritten, by these loads of another file of its size.
        byte[] other = Scans(2, 128, extraBytes: 1 << 20);
        for (int i = 0; i < 4; i++)
        {
            Image.Load(new MemoryStream(other), load);
        }

        Assert.Equal(expected, image.ToArray<Rgba32>());
    }

    private static long Survivors()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        return GC.GetGCMemoryInfo(GCKind.FullBlocking).PromotedBytes;
    }
}
