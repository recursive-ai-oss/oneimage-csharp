using System.IO.Compression;
using System.Text;

namespace OneImage.Pdf.Tests;

/// <summary>
/// Images a page leaves out, or draws incompletely, are recorded in <see cref="PdfOmittedContentLog"/> and, on request, stop the render.
/// Without either option the picture is the same as with a log.
/// </summary>
public class OmittedContentTests
{
    private static string Latin(byte[] b) => Encoding.Latin1.GetString(b);

    private static string XObject(string entries, byte[] data) =>
        $"<< /Type /XObject /Subtype /Image {entries} /Length {data.Length} >>\nstream\n{Latin(data)}\nendstream";

    private static string Gray(int w, int h, string filter = "") => $"/Width {w} /Height {h} /ColorSpace /DeviceGray /BitsPerComponent 8 {filter}";

    /// <summary>A 40 x 40 point page filled by one image; objects in <paramref name="more"/> are numbered from 6.</summary>
    private static byte[] Page(string image, params string[] more) =>
        TestPdf.Page("q 40 0 0 40 0 0 cm /Im Do Q", "/XObject << /Im 5 0 R >>", 40, 40, [image, .. more]);

    private static byte[] Zlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return ms.ToArray();
    }

    private static byte[] Noise(int n)
    {
        var data = new byte[n];
        new Random(7).NextBytes(data);
        return data;
    }

    private static byte[] Jpeg(int w, int h)
    {
        var canvas = new Canvas(w, h, PixelFormat.Gray8);
        canvas.CopyFrom<Gray8>(Noise(w * h).Select(v => new Gray8(v)).ToArray(), new ImageRect(0, 0, w, h));
        using var ms = new MemoryStream();
        canvas.Snapshot().Save(ms, JpegFormat.Instance);
        canvas.Dispose();
        return ms.ToArray();
    }

    private static byte[] Committed(params string[] path) => File.ReadAllBytes(Path.Combine([TestPaths.RepoRoot, .. path]));

    private static (Rgba32[] Pixels, PdfOmittedContentLog Log) Draw(byte[] pdf, PdfRenderOptions? options = null)
    {
        var log = new PdfOmittedContentLog();
        PdfRenderOptions o = options ?? new PdfRenderOptions { Dpi = 72 };
        Image image = RenderTests.Load(pdf, With(o, log, false));
        Assert.False(log.HasItems); // nothing is known before pixels are drawn
        return (image.ToArray<Rgba32>(), log);
    }

    private static PdfRenderOptions With(PdfRenderOptions o, PdfOmittedContentLog? log, bool throws) => new()
    {
        Dpi = o.Dpi,
        Limits = o.Limits,
        DocumentLimits = o.DocumentLimits,
        OmittedContent = log,
        ThrowOnOmittedContent = throws,
    };

    /// <summary>
    /// Draws with defaults, with a log and with the throw switch: one entry of the expected kind, the same pixels with and without the log,
    /// and the typed exception (again on a second render) unless the image was drawn.
    /// </summary>
    private static PdfOmittedContent Check(byte[] pdf, PdfOmittedReason reason, string filter, int width, int height, int objectNumber, PdfRenderOptions? options = null)
    {
        options ??= new PdfRenderOptions { Dpi = 72 };
        Rgba32[] plain = RenderTests.Load(pdf, options).ToArray<Rgba32>();
        (Rgba32[] logged, PdfOmittedContentLog log) = Draw(pdf, options);
        Assert.Equal(plain, logged);

        PdfOmittedContent item = Assert.Single(log.Items);
        Assert.Equal((0, reason, filter, width, height, objectNumber), (item.PageIndex, item.Reason, item.Filter, item.Width, item.Height, item.ObjectNumber));
        Assert.NotEmpty(item.Message);

        Image strict = RenderTests.Load(pdf, With(options, null, true));
        if (reason == PdfOmittedReason.PartiallyDecoded)
        {
            Assert.Equal(plain, strict.ToArray<Rgba32>());
            return item;
        }

        Type expected = reason == PdfOmittedReason.OverImageLimit ? typeof(ImageLimitException) : typeof(ImageFormatException);
        for (int i = 0; i < 2; i++)
        {
            Exception ex = Assert.Throws(expected, () => strict.ToArray<Rgba32>());
            Assert.Contains("Page index 0", ex.Message);
            Assert.Contains($"{width}x{height}", ex.Message);
            Assert.Contains(reason.ToString(), ex.Message);
        }

        using var sink = new MemoryStream();
        Assert.Throws(expected, () => RenderTests.Load(pdf, With(options, null, true)).Save(sink, PngFormat.Instance));
        return item;
    }

    [Fact]
    public void AnImageOverThePixelLimitIsReported()
    {
        byte[] pdf = Page(XObject(Gray(8500, 8000, "/Filter /FlateDecode"), Zlib(new byte[16])));
        Check(pdf, PdfOmittedReason.OverImageLimit, "FlateDecode", 8500, 8000, 5);
        Assert.All(Draw(pdf).Pixels, p => Assert.Equal(new Rgba32(255, 255, 255, 255), p));
    }

    [Fact]
    public void AnImageOverADocumentLimitIsReported() =>
        Check(
            Page(XObject(Gray(100, 100), new byte[10000])),
            PdfOmittedReason.OverImageLimit, "", 100, 100, 5,
            new PdfRenderOptions { Dpi = 72, DocumentLimits = OnePdf.PdfLimits.Default with { MaxImagePixels = 1000 } });

    [Fact]
    public void AJpegLargerThanTheDecoderAllowsIsOverTheLimit()
    {
        byte[] jpeg = Jpeg(32, 32);
        int sof = jpeg.AsSpan().IndexOf(new byte[] { 0xFF, 0xC0 });
        jpeg.AsSpan(sof + 5, 4).Fill(0xEA); // 60138 x 60138, over 2^28 pixels
        Check(Page(XObject(Gray(32, 32, "/Filter /DCTDecode"), jpeg)), PdfOmittedReason.OverImageLimit, "DCTDecode", 32, 32, 5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADamagedJpegIsReported(bool truncated)
    {
        byte[] jpeg = Jpeg(64, 64);
        byte[] data = truncated ? jpeg[..(jpeg.Length * 2 / 3)] : Noise(200);
        Check(Page(XObject(Gray(64, 64, "/Filter /DCTDecode"), data)), PdfOmittedReason.Damaged, "DCTDecode", 64, 64, 5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DamagedJpeg2000IsReported(bool truncated)
    {
        byte[] good = Committed("testdata", "jpx", "gen", "rgb-default.j2k");
        byte[] data = truncated ? good[..(good.Length / 3)] : Noise(200);
        string entries = "/Width 97 /Height 61 /Filter /JPXDecode";
        Check(Page(XObject(entries, data)), PdfOmittedReason.Damaged, "JPXDecode", 97, 61, 5);
    }

    [Fact]
    public void DamagedJbig2IsReported()
    {
        byte[] good = Committed("tests", "testdata", "jbig2", "annex-h.jb2");
        string entries = "/Width 64 /Height 56 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode";
        Check(Page(XObject(entries, good[..20])), PdfOmittedReason.Damaged, "JBIG2Decode", 64, 56, 5);
    }

    [Fact]
    public void AFilterWithoutADecoderIsReported() =>
        Check(Page(XObject(Gray(10, 10, "/Filter /MadeUpDecode"), Noise(50))), PdfOmittedReason.NoDecoder, "MadeUpDecode", 10, 10, 5);

    [Fact]
    public void AnImageWithoutASizeIsDamaged() =>
        Check(Page(XObject("/ColorSpace /DeviceGray /BitsPerComponent 8", Noise(50))), PdfOmittedReason.Damaged, "", 0, 0, 5);

    public static TheoryData<string, byte[]> Partial()
    {
        byte[] noise = Noise(64 * 64);
        byte[] flate = Zlib(noise);
        const string G4 = "/Width 64 /Height 64 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 64 /Rows 64 >>";
        return new TheoryData<string, byte[]>
        {
            { Gray(64, 64, "/Filter /FlateDecode"), flate[..(flate.Length / 2)] },
            { Gray(64, 64, "/Filter /FlateDecode"), Noise(100) }, // nothing at all can be read
            { Gray(64, 64, "/Filter /FlateDecode"), Zlib(noise[..1000]) }, // sound stream, too few samples
            { Gray(64, 64, "/Filter /LZWDecode"), Noise(100) },
            { G4, Noise(100) },
            { G4, [0xFF, 0xFF] },
        };
    }

    [Theory]
    [MemberData(nameof(Partial))]
    public void APartlyDecodedStreamIsReported(string entries, byte[] data)
    {
        string filter = entries[(entries.IndexOf("/Filter /", StringComparison.Ordinal) + 9)..].Split(' ')[0];
        Check(Page(XObject(entries, data)), PdfOmittedReason.PartiallyDecoded, filter, 64, 64, 5);
    }

    /// <summary>
    /// The reader reports damage only as text. Each wording that counts as loss gets a stream that makes the reader write it, so a change
    /// of wording in a later reader version fails here instead of going unreported.
    /// </summary>
    public static TheoryData<string, string, byte[]> Wordings()
    {
        const string Fax = "/Width 64 /Height 64 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms ";
        const string Eol = "000000000001";
        const string White = Eol + "11011" + "00110101"; // one white Group 3 row of 64 pixels
        byte[] flate = Zlib(Noise(64 * 64));
        static string Predicted(string parms) => Gray(64, 64, $"/Filter /FlateDecode /DecodeParms << {parms} >>");
        return new TheoryData<string, string, byte[]>
        {
            { "Flate: stream is truncated", Gray(64, 64, "/Filter /FlateDecode"), flate[..(flate.Length / 2)] },
            { " (after ", Gray(64, 64, "/Filter /FlateDecode"), [0x78, 0x9C, 0x07, 0x00] }, // reserved block type
            { "LZW: ", Gray(64, 64, "/Filter /LZWDecode"), [0x80, 0x7F, 0xFF, 0xFF] }, // a code far past the table
            { "CCITT data ends inside a row", Fax + "<< /K 0 /Columns 64 /Rows 64 >>", Bits("11011") },
            { "CCITT data had damaged rows", Fax + "<< /K 0 /Columns 64 /Rows 3 /EndOfLine true /DamagedRowsBeforeError 2 >>", Bits(White + Eol + "0000000011111111" + White) },
            { "CCITT data holds ", Fax + "<< /K -1 /Columns 64 /Rows 64 >>", Bits("11111111" + Eol + Eol) },
            { "CCITTFaxDecode /Columns", Fax + "<< /K -1 /Columns 0 >>", [0xFF] },
            { "CCITT Group 4 data is invalid in row ", Fax + "<< /K -1 /Columns 64 /Rows 64 >>", Noise(100) },
            { "RunLength: literal run is cut short", Gray(64, 64, "/Filter /RunLengthDecode"), [5, 1, 2] },
            { "RunLength: repeat run has no byte", Gray(64, 64, "/Filter /RunLengthDecode"), [200] },
            { "ASCIIHex: characters that are not", Gray(2, 2, "/Filter /ASCIIHexDecode"), "00zz112233>"u8.ToArray() },
            { "ASCII85: invalid characters", Gray(2, 2, "/Filter /ASCII85Decode"), "!!{{!!!~>"u8.ToArray() },
            { "Predictor: ", Predicted("/Predictor 7 /Columns 64"), flate },
            { "Predictor: unknown PNG row filter", Predicted("/Predictor 12 /Columns 64"), Zlib(Enumerable.Repeat((byte)9, 65 * 64).ToArray()) },
            { "Predictor: last row is incomplete", Predicted("/Predictor 12 /Columns 64"), Zlib(new byte[(65 * 63) + 10]) },
            { "Image data holds ", Gray(64, 64, "/Filter /FlateDecode"), Zlib(Noise(1000)) },
        };
    }

    [Theory]
    [MemberData(nameof(Wordings))]
    public void EachKindOfDamageTheReaderReportsIsRecorded(string wording, string entries, byte[] data)
    {
        int width = entries.StartsWith("/Width 2 ", StringComparison.Ordinal) ? 2 : 64;
        int at = entries.IndexOf("/Filter /", StringComparison.Ordinal) + 9;
        string filter = entries[at..].Split(' ')[0];
        PdfOmittedContent item = Check(Page(XObject(entries, data)), PdfOmittedReason.PartiallyDecoded, filter, width, width, 5);
        Assert.Contains(wording, item.Message);
    }

    /// <summary>A string of 0 and 1 as bytes, first bit highest, the last byte padded with zeros.</summary>
    private static byte[] Bits(string bits)
    {
        var bytes = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++)
        {
            bytes[i / 8] |= (byte)((bits[i] - '0') << (7 - (i % 8)));
        }

        return bytes;
    }

    [Fact]
    public void AStreamThatDecryptsBadlyIsRecorded()
    {
        byte[] plain = Page(XObject(Gray(16, 16), new byte[256]));
        using OnePdf.PdfDocument document = OnePdf.PdfDocument.Open(plain, new OnePdf.PdfOpenOptions { AllowEditing = true });
        using var saved = new MemoryStream();
        document.Save(saved, new OnePdf.PdfSaveOptions
        {
            Encryption = OnePdf.PdfEncryptionAction.Set,
            NewEncryption = new OnePdf.PdfEncryptionOptions(),
        });
        byte[] pdf = saved.ToArray();

        // The last byte of the image's ciphertext holds its padding: changing it leaves the samples readable and the padding wrong.
        string text = Latin(pdf);
        int image = text.IndexOf("/Image", StringComparison.Ordinal);
        int end = text.IndexOf("endstream", image, StringComparison.Ordinal);
        while (pdf[end - 1] is (byte)'\n' or (byte)'\r')
        {
            end--;
        }

        pdf[end - 1] ^= 0x5A;

        (_, PdfOmittedContentLog log) = Draw(pdf);
        PdfOmittedContent item = Assert.Single(log.Items);
        Assert.Equal(PdfOmittedReason.PartiallyDecoded, item.Reason);
        Assert.Contains("could not be decrypted cleanly", item.Message);
    }

    [Fact]
    public void AnExplicitMaskThatCannotBeDecodedMakesItsImagePartial()
    {
        byte[] pdf = Page(
            XObject(Gray(16, 16, "/Mask 6 0 R"), new byte[256]),
            XObject(Gray(16, 16), new byte[256])); // not a stencil mask
        PdfOmittedContent item = Check(pdf, PdfOmittedReason.PartiallyDecoded, "", 16, 16, 5);
        Assert.Contains("An explicit /Mask is not a decodable", item.Message);
    }

    [Fact]
    public void BytesAfterTheLastCcittRowAreNotDamage()
    {
        // 64 white Group 4 rows (one bit each), then bytes that are no row, as at the end of many scans that declare no /Rows.
        byte[] data = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x55, 0x55];
        static string G4(int height) => $"/Width 64 /Height {height} /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 64 >>";
        (_, PdfOmittedContentLog log) = Draw(Page(XObject(G4(64), data)));
        Assert.Empty(log.Items);

        // The same bytes under a taller image are short of it, which shows the reader does stop at them.
        PdfOmittedContent item = Check(Page(XObject(G4(128), data)), PdfOmittedReason.PartiallyDecoded, "CCITTFaxDecode", 64, 128, 5);
        Assert.Contains("row 65", item.Message);
    }

    [Fact]
    public void ADamagedSoftMaskMakesItsImagePartial()
    {
        byte[] pdf = Page(
            XObject(Gray(16, 16, "/SMask 6 0 R"), new byte[256]),
            XObject(Gray(16, 16, "/Filter /DCTDecode"), Noise(100)));
        Assert.Contains("A soft mask could not be decoded", Check(pdf, PdfOmittedReason.PartiallyDecoded, "", 16, 16, 5).Message);
    }

    private static byte[] InlinePage(string image, int draws = 1) =>
        TestPdf.Page(string.Concat(Enumerable.Repeat($"q 40 0 0 40 0 0 cm\n{image}\nQ\n", draws)), "", 40, 40);

    [Fact]
    public void AnInlineImageHasNoObjectNumberAndIsRecordedOnce()
    {
        byte[] flate = Zlib(Noise(64 * 64));
        string partial = "BI /W 64 /H 64 /CS /G /BPC 8 /F /Fl ID\n" + Latin(flate[..(flate.Length / 2)]) + "\nEI";
        Check(InlinePage(partial, 3), PdfOmittedReason.PartiallyDecoded, "FlateDecode", 64, 64, 0);
        Check(InlinePage("BI /W 8 /H 8 /CS /G /BPC 8 /F /DCT ID\nnot a jpeg\nEI", 3), PdfOmittedReason.Damaged, "DCTDecode", 8, 8, 0);
    }

    [Fact]
    public void AnImageInAPatternIsRecordedOnce()
    {
        string bad = XObject(Gray(10, 10, "/Filter /DCTDecode"), Noise(100));
        string content = "q 10 0 0 10 0 0 cm /Im Do Q";
        string pattern = $"<< /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << /XObject << /Im 6 0 R >> >> /Length {content.Length} >>\nstream\n{content}\nendstream";
        byte[] pdf = TestPdf.Page("/Pattern cs /P scn 0 0 400 400 re f", "/Pattern << /P 5 0 R >>", 400, 400, [pattern, bad]);
        Check(pdf, PdfOmittedReason.Damaged, "DCTDecode", 10, 10, 6);
    }

    [Fact]
    public void RegionsAndWholeRendersRecordEachImageOncePerPage()
    {
        // Two pages of many cells each, sharing one broken image, drawn twice on the first.
        string page = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 600] /Contents 5 0 R /Resources << /XObject << /Im 6 0 R >> >> >>";
        byte[] pdf = TestPdf.Build(
        [
            TestPdf.Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            TestPdf.Ascii("<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>"),
            TestPdf.Ascii(page),
            TestPdf.Ascii(page),
            TestPdf.Stream("", TestPdf.Ascii("q 600 0 0 600 0 0 cm /Im Do Q q 300 0 0 300 0 0 cm /Im Do Q")),
            TestPdf.Ascii(XObject(Gray(10, 10, "/Filter /DCTDecode"), Noise(100))),
        ]);
        var log = new PdfOmittedContentLog();
        Image image = RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72, OmittedContent = log });
        var region = new Rgba32[300 * 300];

        image.Frames[1].CopyPixelsTo<Rgba32>(region, new ImageRect(100, 100, 300, 300));
        PdfOmittedContent second = Assert.Single(log.Items);
        Assert.Equal(1, second.PageIndex);
        image.Frames[1].ToImage().ToArray<Rgba32>();
        Assert.Single(log.Items);

        image.Frames[0].ToImage().ToArray<Rgba32>();
        image.Frames[0].CopyPixelsTo<Rgba32>(region, new ImageRect(0, 0, 300, 300));
        Assert.Equal([0, 1], log.Items.Select(i => i.PageIndex));
        Assert.Equal(second, Assert.Single(log.ForPage(1)));
        Assert.Empty(log.ForPage(2));

        // The index is the one in the document, not in the selected range.
        var later = new PdfOmittedContentLog();
        RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72, FirstPage = 1, OmittedContent = later }).ToArray<Rgba32>();
        Assert.Equal(1, Assert.Single(later.Items).PageIndex);
    }

    [Fact]
    public void ACleanPageRecordsNothing()
    {
        byte[] jpeg = Jpeg(32, 32);
        byte[] flate = Zlib(Noise(32 * 32));
        byte[] noChecksum = flate[..^4]; // loses nothing, so it is not reported
        byte[] pdf = TestPdf.Page(
            "q 20 0 0 20 0 0 cm /A Do Q q 20 0 0 20 20 0 cm /B Do Q q 20 0 0 20 0 20 cm /C Do Q q 20 0 0 20 20 20 cm BI /W 2 /H 2 /CS /G /BPC 8 ID\nabcd\nEI Q",
            "/XObject << /A 5 0 R /B 6 0 R /C 7 0 R >>",
            40,
            40,
            [XObject(Gray(32, 32, "/Filter /DCTDecode"), jpeg), XObject(Gray(32, 32, "/Filter /FlateDecode"), flate), XObject(Gray(32, 32, "/Filter /FlateDecode"), noChecksum)]);
        Rgba32[] plain = RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72 }).ToArray<Rgba32>();
        (Rgba32[] logged, PdfOmittedContentLog log) = Draw(pdf);
        Assert.Empty(log.Items);
        Assert.False(log.HasItems);
        Assert.Equal(plain, logged);
        Assert.Equal(plain, RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 72, ThrowOnOmittedContent = true }).ToArray<Rgba32>());
    }
}
