using OneImage.Text.Fonts;

namespace OneImage.Text.Tests;

/// <summary>Color bitmap (CBDT, sbix) and OpenType SVG glyph tables, picture-only fonts and variable fonts.</summary>
public class PictureGlyphTests
{
    private static byte[] Bytes(string file) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", file));

    private static FontFace Face(string file) => FontFile.Parse(Bytes(file))[0];

    [Fact]
    public void AFontOfOnlyBitmapsLoadsAndFindsItsPicture()
    {
        FontFace face = Face("NotoColorEmojiCBDT.subset.ttf");
        int glyph = face.GetGlyphIndex(0x1F600);
        Assert.NotEqual(0, glyph);
        Assert.True(face.Bitmaps!.TryGet(glyph, out BitmapGlyph picture));
        Assert.True(picture.AnchorIsTop);
        Assert.Equal(0x89, picture.Data.Span[0]);
        Assert.Equal((byte)'P', picture.Data.Span[1]);
        Assert.True(face.GetOutline(glyph).IsEmpty);
    }

    [Fact]
    public void SbixPicturesComeFromTheLargestStrike()
    {
        FontFace face = Face("CFF-and-SBIX.otf");
        Assert.True(face.Bitmaps!.TryGet(face.GetGlyphIndex('A'), out BitmapGlyph picture));
        Assert.Equal(512, picture.PixelsPerEm);
        Assert.True(picture.BoundsRelative);
    }

    [Fact]
    public void OpenTypeSvgDocumentsAreFoundByGlyph()
    {
        FontFace face = Face("TwitterColorEmoji.subset.ttf");
        int glyph = face.GetGlyphIndex(0x1F600);
        Assert.True(face.SvgGlyphs!.TryGet(glyph, out ReadOnlyMemory<byte> document, out _));
        Assert.Contains("id=\"glyph" + glyph, System.Text.Encoding.UTF8.GetString(document.Span), StringComparison.Ordinal);
        Assert.False(face.SvgGlyphs.TryGet(60000, out _, out _));
    }

    [Theory]
    [InlineData("CBLC")]
    [InlineData("CBDT")]
    [InlineData("sbix")]
    [InlineData("SVG ")]
    public void DamagedPictureTablesNeverThrow(string table)
    {
        string file = table switch { "sbix" => "CFF-and-SBIX.otf", "SVG " => "TwitterColorEmoji.subset.ttf", _ => "NotoColorEmojiCBDT.subset.ttf" };
        FontFace face = Face(file);
        byte[] original = face.Inner.GetTable(table).ToArray();
        Assert.NotEmpty(original);
        var random = new Random(7);
        for (int round = 0; round < 400; round++)
        {
            byte[] t = round % 4 == 0 ? original[..random.Next(original.Length)] : (byte[])original.Clone();
            for (int k = round % 4 == 0 ? 0 : 1 + random.Next(6); k > 0; k--)
            {
                t[random.Next(t.Length)] = (byte)random.Next(256);
            }

            ReadOnlyMemory<byte> cblc = table == "CBLC" ? t : face.Inner.GetTable("CBLC");
            ReadOnlyMemory<byte> cbdt = table == "CBDT" ? t : face.Inner.GetTable("CBDT");
            ReadOnlyMemory<byte> sbix = table == "sbix" ? t : face.Inner.GetTable("sbix");
            BitmapGlyphs? bitmaps = BitmapGlyphs.TryCreate(cblc, cbdt, sbix, face.NumGlyphs);
            OpenTypeSvgGlyphs? svg = table == "SVG " ? OpenTypeSvgGlyphs.TryCreate(t) : null;
            for (int g = -1; g < face.NumGlyphs + 2; g++)
            {
                _ = bitmaps?.TryGet(g, out _);
                _ = svg?.TryGet(g, out _, out _);
            }
        }
    }

    [Fact]
    public void VariationsApplyToOutlinesAndAdvances()
    {
        var collection = new FontCollection();
        FontFamily family = collection.Add(Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", "RobotoFlex.subset.ttf"));
        Font regular = family.CreateFont(40);
        Assert.True(regular.IsVariable);
        Assert.True(regular.HasVariationAxis("wght"));
        Assert.False(regular.HasVariationAxis("zzzz"));
        Font bold = regular.WithVariations([("wght", 900f), ("wdth", 120f)]);
        Assert.NotSame(regular, bold);
        Assert.True(bold.GetAdvance('W') > regular.GetAdvance('W'));
        Assert.NotEqual(regular.GetGlyphPath('W').Bounds, bold.GetGlyphPath('W').Bounds);

        // The size changes, the axes stay.
        Assert.Equal(bold.GetAdvance('W') * 2, bold.WithSize(80).GetAdvance('W'), 0.01);
    }
}
