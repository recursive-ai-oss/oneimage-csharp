namespace OneImage.Text.Tests;

public class SharedFontBytesTests
{
    // Trailing bytes that no table points at: a font file large enough that a copy of it cannot be missed.
    private const int Padded = 8 << 20;

    private static byte[] Large(string file)
    {
        byte[] data = new byte[Padded];
        TestFonts.Bytes(file).CopyTo(data, 0);
        return data;
    }

    [Fact]
    public void TheArrayIsSharedWithOneFontAndNothingLargeIsAllocated()
    {
        byte[] data = Large(TestFonts.Regular);
        global::OneFont.FontFace theirs = global::OneFont.FontFace.Load(data);
        new FontCollection().AddWithoutCopy(data); // first use of the types

        var fonts = new FontCollection();
        long before = GC.GetAllocatedBytesForCurrentThread();
        FontFamily family = fonts.AddWithoutCopy(data);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 256 * 1024, $"{allocated} bytes");
        Font font = family.CreateFont(20);
        Assert.True(font.Face.Data.Inner.GetTable("glyf").Span.Overlaps(theirs.GetTable("glyf").Span));
        Assert.Equal(TextMeasurer.MeasureBounds("Shared bytes", new TextOptions(TestFonts.Noto(20))), TextMeasurer.MeasureBounds("Shared bytes", new TextOptions(font)));

        before = GC.GetAllocatedBytesForCurrentThread();
        new FontCollection().Add(data);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before >= Padded, "Add copies");
    }

    [Theory]
    [InlineData(TestFonts.Woff)]
    [InlineData(TestFonts.Collection)]
    public void OtherContainersGiveWhatAddGives(string file)
    {
        byte[] data = TestFonts.Bytes(file);
        Assert.Equal(new FontCollection().Add(data).Name, new FontCollection().AddWithoutCopy(data).Name);
    }

    [Fact]
    public void ErrorsAreThoseOfAdd()
    {
        var fonts = new FontCollection();
        Assert.Throws<ArgumentNullException>(() => fonts.AddWithoutCopy(null!));
        Assert.Throws<FontFormatException>(() => fonts.AddWithoutCopy([]));
        Assert.Throws<FontFormatException>(() => fonts.AddWithoutCopy(new byte[64]));
        Assert.Empty(fonts);
    }
}
