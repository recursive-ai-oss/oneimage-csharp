using System.Buffers.Binary;
using Xunit;

namespace OneImage.Tests.Jpeg;

public sealed class JpegScanBoundTests
{
    // A progressive arithmetic gray image whose AC scans carry no data at all: each one still visits every block.
    private static byte[] RepeatedScans(int size, int scans)
    {
        var file = new List<byte> { 0xFF, 0xD8 };
        void Segment(byte marker, params byte[] body)
        {
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(body.Length + 2));
            file.AddRange([0xFF, marker, .. length, .. body]);
        }

        byte[] quant = new byte[65];
        quant.AsSpan(1).Fill(16);
        Segment(0xDB, quant);
        Segment(0xCA, 8, (byte)(size >> 8), (byte)size, (byte)(size >> 8), (byte)size, 1, 1, 0x11, 0);
        for (int i = 0; i < scans; i++)
        {
            Segment(0xDA, 1, 1, 0, 1, 63, 0);
        }

        file.AddRange([0xFF, 0xD9]);
        return [.. file];
    }

    private static LoadOptions Passes(int passes) => new() { Limits = new ImageLimits { MaxJpegScanPasses = passes } };

    private static int Decode(byte[] file, LoadOptions? options = null) => Image.Load(file, options).ToArray<Gray8>().Length;

    // 2048 x 2048 gray is 65536 blocks, so 100 passes are above the 2^22 blocks that are never refused.
    [Fact]
    public void ScansUpToTheBoundDecode() => Assert.Equal(2048 * 2048, Decode(RepeatedScans(2048, 100), Passes(100)));

    [Fact]
    public void TooManyScansAreRefused() =>
        Assert.Throws<ImageLimitException>(() => Decode(RepeatedScans(2048, 101), Passes(100)));

    [Fact]
    public void TheDefaultIsOneHundredPasses()
    {
        Assert.Equal(100, ImageLimits.Default.MaxJpegScanPasses);
        Assert.Equal(2048 * 2048, Decode(RepeatedScans(2048, 100)));
        Assert.Throws<ImageLimitException>(() => Decode(RepeatedScans(2048, 101)));
        Assert.Equal(2048 * 2048, Decode(RepeatedScans(2048, 101), Passes(101)));
    }

    [Fact]
    public void SmallImagesMayHaveManyScans() => Assert.Equal(64 * 64, Decode(RepeatedScans(64, 2000), Passes(1)));

    [Fact]
    public void UnrestrictedLimitsLiftTheBound() =>
        Assert.Equal(2048 * 2048, Decode(RepeatedScans(2048, 101), new LoadOptions { Limits = ImageLimits.Unrestricted }));

    // Files written by libjpeg with its own scan scripts, against a baseline transcoding of the same coefficients:
    // one coefficient per scan with successive approximation (the most scans a sensible script can have), and flat
    // images whose end-of-band runs cross block rows and restart intervals.
    [Theory]
    [InlineData("prog-704-passes", "prog-704-passes-baseline")]
    [InlineData("prog-2112-scans", "prog-2112-scans-baseline")]
    [InlineData("prog-arith-192-passes", "prog-arith-192-passes-baseline")]
    [InlineData("prog-eobrun", "prog-eobrun-baseline")]
    [InlineData("prog-eobrun-restart", "prog-eobrun-baseline")]
    public void ManyScanFilesDecodeAsTheirBaselineForm(string progressive, string baseline)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "testdata", "jpeg");
        Rgba32[] expected = Image.Load(Path.Combine(dir, baseline + ".jpg")).ToArray<Rgba32>();
        Assert.Equal(expected, Image.Load(Path.Combine(dir, progressive + ".jpg")).ToArray<Rgba32>());
    }
}
