namespace OneImage.Pdf.Tests;

/// <summary>Regressions for image codec registration, ICC-based colour, huge resolutions, function limits and nested transparency groups.</summary>
[Collection(PatchRegressionTests.CollectionName)]
public class PatchRegressionTests
{
    public const string CollectionName = "Process-wide PDF image codecs";

    private static byte[] File(string name) => System.IO.File.ReadAllBytes(System.IO.Path.Combine(TestPaths.RepoRoot, "testdata", "pdf", name));

    private static Rgba32[] Draw(string name, PdfRenderOptions? options = null) =>
        RenderTests.Load(File(name), options ?? new PdfRenderOptions { Dpi = 72 }).ToArray<Rgba32>();

    private static bool AllWhite(Rgba32[] px) => px.All(p => p.R == 255 && p.G == 255 && p.B == 255);

    private static void Near(Rgba32 expected, Rgba32 actual, int tolerance)
    {
        Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance && Math.Abs(expected.B - actual.B) <= tolerance,
            $"expected {expected} but got {actual}");
    }

    [Theory]
    [InlineData("jbig2-image.pdf", true)]
    [InlineData("jpx-image.pdf", false)]
    public void RemovedImageDecoderDrawsNothingEvenAfterAnotherFormatRegisteredIt(string name, bool jbig2)
    {
        _ = new PdfFormat(); // a program that already opened a PDF
        Assert.False(AllWhite(Draw(name)), "the image is drawn while its decoder is installed");

        OnePdf.IPdfImageDecoder? saved = jbig2 ? PdfImageCodecs.Jbig2 : PdfImageCodecs.Jpx;
        try
        {
            if (jbig2)
            {
                PdfImageCodecs.Jbig2 = null;
            }
            else
            {
                PdfImageCodecs.Jpx = null;
            }

            Assert.True(AllWhite(Draw(name)), "the image must not be drawn without its decoder");
        }
        finally
        {
            if (jbig2)
            {
                PdfImageCodecs.Jbig2 = saved;
            }
            else
            {
                PdfImageCodecs.Jpx = saved;
            }
        }

        Assert.False(AllWhite(Draw(name)), "a format created after the decoder is back draws the image again");
    }

    [Fact]
    public void RegisterDefaultsFillsTheSharedRegistryWithoutReplacingAnything()
    {
        var shared = OnePdf.PdfImageDecoderRegistry.Default;
        PdfImageCodecs.RegisterDefaults();
        Assert.True(shared.TryGet("DCTDecode", out _));
        Assert.True(shared.TryGet("JPXDecode", out OnePdf.IPdfImageDecoder? jpx));
        Assert.True(shared.TryGet("JBIG2Decode", out OnePdf.IPdfImageDecoder? jbig2));

        // A second call changes nothing, and a format made afterwards still draws with its own copy.
        PdfImageCodecs.RegisterDefaults();
        Assert.True(shared.TryGet("JPXDecode", out OnePdf.IPdfImageDecoder? again));
        Assert.Same(jpx, again);
        Assert.NotNull(jbig2);
        Assert.False(AllWhite(Draw("jbig2-image.pdf")));
    }

    [Fact]
    public void MatrixProfileWithSampledCurveIsConvertedThroughTheProfile()
    {
        Rgba32[] px = Draw("icc-rgb-matrix-v2-curv-table.pdf");
        Near(new Rgba32(0, 156, 236, 255), px[(4 * 64) + 52], 3); // (0.2, 0.6, 0.9)
        Near(new Rgba32(239, 176, 0, 255), px[(4 * 64) + 60], 3); // (0.9, 0.7, 0.1)
    }

    [Fact]
    public void LinearProfileWithSrgbColorantsIsNotTakenForSrgb()
    {
        Rgba32[] px = Draw("icc-rgb-linear-srgb.pdf");
        Near(new Rgba32(188, 188, 188, 255), px[(4 * 64) + 44], 3); // linear 0.5 encoded with the sRGB curve
        Near(new Rgba32(124, 203, 243, 255), px[(4 * 64) + 52], 3);
    }

    [Fact]
    public void HugeFiniteDpiFailsWithTheLimitException()
    {
        byte[] pdf = TestPdf.Page("0 g 0 0 10 10 re f");
        Assert.Throws<ImageLimitException>(() => RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 1_000_000 }).ToArray<Rgba32>());
        Assert.Throws<ImageLimitException>(() => RenderTests.Load(pdf, new PdfRenderOptions { Dpi = 1e300 }).ToArray<Rgba32>());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfFormat(new PdfRenderOptions { Dpi = double.PositiveInfinity }));
    }

    [Fact]
    public void Type4FunctionOperationLimitIsEnforced()
    {
        var options = new PdfRenderOptions { Dpi = 72, DocumentLimits = new OnePdf.PdfLimits { MaxType4Operations = 10 } };
        try
        {
            Rgba32[] px = Draw("type4-operations-past.pdf", options);
            Assert.True(AllWhite(px), "a shading whose function runs past the limit is left out");
        }
        catch (ImageLimitException)
        {
            // Refusing the page is the other acceptable outcome.
        }

        Rgba32[] normal = Draw("type4-operations-past.pdf");
        Assert.False(AllWhite(normal), "within the default limit the shading is drawn");
    }

    [Theory]
    [InlineData("group-nested-non-isolated-2.pdf", 0.25)]
    [InlineData("group-nested-non-isolated-3.pdf", 0.125)]
    public void NestedNonIsolatedGroupsCompositeOncePerLevel(string name, double coverage)
    {
        Rgba32[] px = Draw(name);
        int expected = (int)Math.Round(255 * (1 - coverage));
        Near(new Rgba32(255, (byte)expected, (byte)expected, 255), px[(8 * 16) + 8], 2);
    }

    [Fact]
    public void SoftMaskTransferFunctionIsApplied()
    {
        Rgba32[] px = Draw("softmask-tr.pdf");
        // Inside the mask's square the luminosity is 0.75, and the inverting transfer makes it 0.25 of the paint; outside it is 0 -> 1.
        Near(new Rgba32(198, 217, 242, 255), px[(100 * 240) + 120], 3);
        Near(new Rgba32(26, 102, 204, 255), px[(170 * 240) + 30], 3);
    }

    [Fact]
    public void ShadingPatternExtGStateAlphaIsApplied()
    {
        Rgba32[] px = Draw("pattern-extgstate.pdf");
        // The gradient is (0.5, 0, 0.5) at x = 120, half transparent over the 0.9 grey it is painted on.
        Near(new Rgba32(179, 115, 179, 255), px[(100 * 240) + 120], 3);
    }
}

/// <summary>Tests that change the process-wide codec settings run alone, so no other test renders while a decoder is switched off.</summary>
[CollectionDefinition(PatchRegressionTests.CollectionName, DisableParallelization = true)]
public sealed class ProcessWideCodecGroup;
