using System.Buffers.Binary;
using System.Text;
using OneImage.Text;
using static OneImage.Metafile.Tests.EmfPlusBuilder;

namespace OneImage.Metafile.Tests;

/// <summary>Behaviour set by [MS-EMF] and [MS-EMFPLUS] and by the package's own documentation, one case each.</summary>
public sealed class MetafileConformanceTests
{
    private static MetafileDocument Parse(byte[] emf, MetafileLimits? limits = null) =>
        MetafileDocument.Parse(emf, limits is null ? null : new MetafileReadOptions { Limits = limits });

    [Fact]
    public void RestoreDcBeyondTheSavedStatesChangesNothingAndLeavesSavesOpen()
    {
        byte[] emf = new EmfBuilder().SaveDc().RestoreDc(-3).Rectangle(1, 1, 4, 4).Build();
        MetafileDocument doc = Parse(emf);
        string[] names = [.. doc.Commands.Select(c => c.Name)];
        Assert.Equal(1, names.Count(n => n == "save"));
        Assert.DoesNotContain("restore", names);
        Assert.Contains(doc.Diagnostics, d => d.Message.Contains("RestoreDC", StringComparison.Ordinal));
        Assert.Contains("fill-path", names);
    }

    [Fact]
    public void GlyphIndexAndVerticalAdvanceTextEachGiveADiagnostic()
    {
        byte[] glyphs = new EmfBuilder().ExtTextOutW("ab", 5, 5, options: 0x10).Build();
        Assert.Contains(Parse(glyphs).Diagnostics, d => d.Message.Contains("glyph-index", StringComparison.Ordinal));
        byte[] pdy = new EmfBuilder().ExtTextOutW("a", 5, 5, options: 0x2000, dx: [6, 0]).Build();
        Assert.Contains(Parse(pdy).Diagnostics, d => d.Message.Contains("PDY", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PolyTextOutReadsItsStringsAfterTheHeaderOfThirtyTwoBytes(bool wide)
    {
        string text = "Hi";
        byte[] chars = wide ? Encoding.Unicode.GetBytes(text) : Encoding.ASCII.GetBytes(text);
        // Bounds(16) iGraphicsMode exScale eyScale cStrings | EMRTEXT: Reference(8) Chars offString Options Rectangle(16) offDx | string
        int at = 8 + 32 + 40;
        var body = new byte[at - 8 + chars.Length];
        void W(int pos, int v) => BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(pos - 8), v);
        W(24, 1);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(28 - 8), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(32 - 8), 1f);
        W(36, 1);
        W(40, 12);
        W(44, 34);
        W(48, text.Length);
        W(52, at);
        chars.CopyTo(body, at - 8);
        MetafileDocument doc = Parse(new EmfBuilder().Raw(wide ? 97u : 96u, body).Build());
        DrawTextCommand t = Assert.Single(doc.Commands.OfType<DrawTextCommand>());
        Assert.Equal(text, t.Text);
        Assert.Equal(12f, t.Origin.X);
        Assert.Equal(34f, t.Origin.Y);
    }

    [Fact]
    public void SmallTextOutWithEtoOpaqueFillsItsBounds()
    {
        string text = "Hi";
        byte[] chars = Encoding.Unicode.GetBytes(text);
        // x y cChars fuOptions iGraphicsMode exScale eyScale Bounds(16) string
        var body = new byte[52 - 8 + chars.Length];
        void W(int pos, int v) => BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(pos - 8), v);
        W(8, 10);
        W(12, 20);
        W(16, text.Length);
        W(20, 2);
        W(24, 1);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(28 - 8), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(32 - 8), 1f);
        W(36, 5);
        W(40, 6);
        W(44, 50);
        W(48, 40);
        chars.CopyTo(body, 52 - 8);
        MetafileDocument doc = Parse(new EmfBuilder().Raw(108, body).Build());
        DrawTextCommand t = Assert.Single(doc.Commands.OfType<DrawTextCommand>());
        Assert.Equal(text, t.Text);
        Assert.Equal(new RectD(5, 6, 50, 40), t.OpaqueRectangle);
        Assert.Null(t.ClipRectangle);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void PixelOffsetModeNumbersFollowTheSpecification(int mode, bool half)
    {
        // [MS-EMFPLUS] 2.1.1.25: Default 0, HighSpeed 1, HighQuality 2, None 3, Half 4; only HighQuality and Half put integers on pixel corners.
        byte[] emf = new EmfPlusBuilder().Record(0x4022, (ushort)mode, new Data()).Build();
        RenderingHintsCommand hints = Parse(emf).Commands.OfType<RenderingHintsCommand>().Last();
        Assert.Equal(half, hints.PixelOffsetHalf);
    }

    [Fact]
    public void AnObjectInASingleRecordIsHeldToTheObjectSizeLimit()
    {
        byte[] body = new byte[1600];
        byte[] emf = new EmfPlusBuilder().Record(0x4008, (ushort)((5 << 8) | 1), body).Build();
        MetafileDocument over = Parse(emf, new MetafileLimits { MaxPlusObjectBytes = 1000 });
        Assert.Contains(over.Diagnostics, d => d.Message.Contains("more than the limit", StringComparison.Ordinal));
        MetafileDocument under = Parse(emf);
        Assert.DoesNotContain(under.Diagnostics, d => d.Message.Contains("more than the limit", StringComparison.Ordinal));
    }

    [Fact]
    public void SubstitutionFaceNamesIgnoreCaseForEmfAndEmfPlusText()
    {
        var fc = new FontCollection();
        // A family none of the built-in fallbacks names, so only a matching substitution can reach it.
        fc.Add(Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", "NotoSansCJK-Subset.otf"));
        string family = fc.First().Name;
        MetafileFontOptions Options(string key) => new()
        {
            Fonts = fc,
            UseSystemFonts = false,
            Substitutions = new Dictionary<string, IReadOnlyList<string>> { [key] = [family] },
        };

        byte[] emf = new EmfBuilder().CreateFont(1, -30, "Zz Missing Face").Select(1).SetBkMode(1).ExtTextOutW("HH", 10, 10).Build();
        static int InkOf((Rgba32[] P, int W, int H) r) => r.P.Count(p => p.A > 0);
        int same = InkOf(MetafileRenderTests.Render(emf, fonts: Options("Zz Missing Face")));
        int upper = InkOf(MetafileRenderTests.Render(emf, fonts: Options("ZZ MISSING FACE")));
        int lower = InkOf(MetafileRenderTests.Render(emf, fonts: Options("zz missing face")));
        int other = InkOf(MetafileRenderTests.Render(emf, fonts: Options("another face")));
        Assert.True(same > 0);
        Assert.Equal(same, upper);
        Assert.Equal(same, lower);
        Assert.Equal(0, other);
    }
}
