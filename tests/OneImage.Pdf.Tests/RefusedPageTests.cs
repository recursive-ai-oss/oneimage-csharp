namespace OneImage.Pdf.Tests;

/// <summary>A page that is refused at load fails alone: the file loads, the other pages draw, and reading the refused page throws.</summary>
public class RefusedPageTests
{
    private const string HugePage = "/MediaBox [0 0 100 100] /UserUnit 75000";

    /// <summary>Pages with the given page entries, each filled red.</summary>
    private static byte[] Doc(params string[] pageEntries)
    {
        var objects = new List<byte[]> { TestPdf.Ascii("<< /Type /Catalog /Pages 2 0 R >>"), null!, TestPdf.Stream("", TestPdf.Ascii("1 0 0 rg 0 0 100 100 re f")) };
        var kids = new List<string>();
        foreach (string entries in pageEntries)
        {
            kids.Add($"{objects.Count + 1} 0 R");
            objects.Add(TestPdf.Ascii($"<< /Type /Page /Parent 2 0 R /Contents 3 0 R /Resources << >> {entries} >>"));
        }

        objects[1] = TestPdf.Ascii($"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {kids.Count} >>");
        return TestPdf.Build(objects);
    }

    private const string Good = "/MediaBox [0 0 100 100]";

    private static readonly PdfRenderOptions At72 = new() { Dpi = 72 };

    [Fact]
    public void OtherPagesDrawAndTheRefusedOneThrows()
    {
        Image image = RenderTests.Load(Doc(Good, HugePage, Good), At72);
        Assert.Equal(3, image.FrameCount);
        Assert.Null(image.Frames[0].Refusal);
        Assert.StartsWith("Page index 1: ", image.Frames[1].Refusal);
        Assert.Equal((1, 1), (image.Frames[1].Width, image.Frames[1].Height));
        foreach (int good in new[] { 0, 2 })
        {
            Rgba32[] pixels = image.Frames[good].ToImage().ToArray<Rgba32>();
            Assert.Equal(10_000, pixels.Length);
            Assert.All(pixels, p => Assert.Equal(new Rgba32(255, 0, 0, 255), p));
        }

        Assert.Throws<ImageLimitException>(() => image.Frames[1].ToImage().ToArray<Rgba32>());
        Assert.Throws<ImageLimitException>(() => image.Frames[1].ToImage().Resize(width: 300).ToArray<Rgba32>());
        Assert.NotNull(image.Frames[1].ToImage().Frames[0].Refusal);
    }

    [Theory]
    [InlineData("a.tiff")]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    [InlineData("a.png")]
    public void SavingEveryPageFails(string name)
    {
        // The refused page is last, after pages an encoder can already have written.
        Image image = RenderTests.Load(Doc(Good, Good, HugePage), At72);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + name);
        try
        {
            Assert.ThrowsAny<ImageException>(() => image.Save(path));
            Assert.ThrowsAny<ImageException>(() => image.Resize(width: 40).Save(path));
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void IdentifyAndValidateSayTheSame()
    {
        byte[] pdf = Doc(HugePage, Good);
        var load = new LoadOptions { Configuration = new ImageConfiguration().Add(new PdfFormat(At72)) };
        ImageInfo info = Image.Identify(pdf, load);
        Assert.NotNull(info.Frames[0].Refusal);
        Assert.Null(info.Frames[1].Refusal);
        Assert.Equal(100, info.Frames[1].Width);
        Assert.Throws<ImageLimitException>(() => Image.Load(pdf, new LoadOptions { Configuration = load.Configuration, Validate = true }));
    }

    [Fact]
    public void RefusedPagesDoNotCountAgainstTheTotalPixels()
    {
        var load = new LoadOptions { Configuration = new ImageConfiguration().Add(new PdfFormat(At72)), Limits = new ImageLimits { MaxTotalPixels = 10_001 } };
        Assert.Equal(2, Image.Load(Doc(HugePage, Good), load).FrameCount);
    }

    [Fact]
    public void AFileWithNoUsablePageFailsToLoad()
    {
        Assert.Throws<ImageLimitException>(() => RenderTests.Load(Doc(HugePage, HugePage), At72));
        var first = new PdfRenderOptions { Dpi = 72, PageCount = 1 };
        Assert.Throws<ImageLimitException>(() => RenderTests.Load(Doc(HugePage, Good), first));
    }
}
