using System.Buffers.Binary;
using System.Diagnostics;
using OneImage.TestSupport;

namespace OneImage.Tests;

/// <summary>Truncated, mutated and crafted ICC and EXIF data must produce typed errors, never other exceptions, crashes or long stalls.</summary>
public class MetadataRobustnessTests
{
    private static byte[][] IccSeeds() =>
    [
        ColorProfile.Srgb.IccBytes.ToArray(),
        ColorProfile.GenericCmyk.IccBytes.ToArray(),
        ColorProfile.Gray.IccBytes.ToArray(),
        File.ReadAllBytes(ColorTestUtil.TestDataPath("icc/sRGB_v4_ICC_preference.icc")),
        File.ReadAllBytes(ColorTestUtil.TestDataPath("icc/sRGB2014.icc")),
    ];

    private static void Exercise(byte[] icc)
    {
        try
        {
            ColorProfile p = ColorProfile.FromIcc(icc);
            foreach (RenderingIntent intent in new[] { RenderingIntent.Perceptual, RenderingIntent.RelativeColorimetric })
            {
                try
                {
                    ColorTransform t = ColorTransform.Get(p, ColorProfile.Srgb, intent, true);
                    if (p.Model != ColorModel.Lab)
                    {
                        byte[] src = new byte[16 * (p.Model == ColorModel.Cmyk ? 4 : p.Model == ColorModel.Gray ? 1 : 3)];
                        byte[] dst = new byte[48];
                        t.ConvertRow(src, new PixelFormat(p.Model, SampleType.U8), dst, PixelFormat.Rgb8, 16);
                    }

                    _ = ColorTransform.Get(ColorProfile.Srgb, p, intent, false);
                }
                catch (ImageException)
                {
                    // Typed errors are the contract.
                }
            }
        }
        catch (ImageException)
        {
        }
    }

    // Same work as an untouched profile, but a different byte string, so the transform cache cannot answer it: the profile ID
    // field (header bytes 84..99) is not interpreted, so changing it leaves what the parser and transform builder do unchanged.
    private static byte[] Uncached(byte[] seed, int variant)
    {
        byte[] copy = (byte[])seed.Clone();
        BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(84), 0x5EED0000 + variant);
        return copy;
    }

    [Fact]
    public void MutatedAndTruncatedIccGivesOnlyTypedErrors()
    {
        // No case may cost more than a large multiple of what the heaviest intact profile costs in this same process.
        // That is what a hang or a superlinear blow-up in the parser or the transform builder looks like, and it does not
        // depend on how fast the machine is. The whole-test wall clock is only a backstop against a case that never returns.
        byte[][] seeds = IccSeeds();
        double baseline = 0;
        for (int s = 0; s < seeds.Length; s++)
        {
            Exercise(Uncached(seeds[s], 0)); // warm-up: JIT and first-use costs
            double best = double.MaxValue;
            for (int variant = 1; variant <= 2; variant++)
            {
                byte[] intact = Uncached(seeds[s], variant);
                long t0 = Stopwatch.GetTimestamp();
                Exercise(intact);
                best = Math.Min(best, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            }

            baseline = Math.Max(baseline, best);
        }

        // 50x the heaviest intact profile, plus a second for scheduler stalls and garbage collections on a busy machine.
        double caseLimitMs = (50 * baseline) + 1000;
        double slowest = 0;
        var rnd = new Random(12345);
        var total = Stopwatch.StartNew();
        int cases = 0;

        void Run(byte[] data)
        {
            long t0 = Stopwatch.GetTimestamp();
            Exercise(data);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            slowest = Math.Max(slowest, ms);
            cases++;
            Assert.True(ms <= caseLimitMs, $"case {cases} ({data.Length} bytes) took {ms:F0} ms; an intact profile takes {baseline:F0} ms, limit {caseLimitMs:F0} ms");
        }

        foreach (byte[] seed in seeds)
        {
            for (int len = 0; len < Math.Min(seed.Length, 400); len += 7)
            {
                Run(seed.AsSpan(0, len).ToArray());
            }

            for (int i = 0; i < 25; i++)
            {
                Run(seed.AsSpan(0, rnd.Next(seed.Length)).ToArray());
            }

            // Byte flips: the header and tag table get a third of the damage, the rest is spread over the data.
            for (int i = 0; i < 120; i++)
            {
                byte[] m = (byte[])seed.Clone();
                int flips = 1 + rnd.Next(4);
                for (int f = 0; f < flips; f++)
                {
                    int pos = rnd.Next(3) == 0 ? rnd.Next(Math.Min(m.Length, 400)) : rnd.Next(m.Length);
                    m[pos] = (byte)rnd.Next(256);
                }

                Run(m);
            }
        }

        TestContext.Current.SendDiagnosticMessage($"icc mutation: {cases} cases, intact profile {baseline:F1} ms, slowest case {slowest:F1} ms, total {total.Elapsed.TotalSeconds:F1} s");
        Assert.True(total.Elapsed < TimeBudget.Backstop, $"{cases} cases took {total.Elapsed}");
    }

    [Fact]
    public void GarbageIccIsRejected()
    {
        Assert.Throws<ImageFormatException>(() => ColorProfile.FromIcc(new byte[10]));
        Assert.Throws<ImageFormatException>(() => ColorProfile.FromIcc(new byte[200]));
        var rnd = new Random(1);
        byte[] junk = new byte[4096];
        rnd.NextBytes(junk);
        Assert.Throws<ImageFormatException>(() => ColorProfile.FromIcc(junk));
        Assert.False(ColorProfile.TryFromIcc(junk, out _));
    }

    [Fact]
    public void CraftedHeadersDoNotOverAllocate()
    {
        // A lookup table with 255 grid points on 4 inputs would need 4 billion entries: rejected from the header, before any allocation.
        byte[] p = ColorProfile.GenericCmyk.IccBytes.ToArray();
        int a2b = FindTag(p, "A2B0");
        p[a2b + 10] = 255;
        Assert.Throws<ImageLimitException>(() => ColorProfile.FromIcc(p));

        // A tag count that cannot fit the data.
        byte[] q = ColorProfile.Srgb.IccBytes.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(q.AsSpan(128), uint.MaxValue);
        Assert.Throws<ImageFormatException>(() => ColorProfile.FromIcc(q));

        // A curve claiming 2^32-1 entries.
        byte[] g = ColorProfile.Gray.IccBytes.ToArray();
        int ktrc = FindTag(g, "kTRC");
        Span<byte> t = g.AsSpan(ktrc);
        t[0] = (byte)'c';
        t[1] = (byte)'u';
        t[2] = (byte)'r';
        t[3] = (byte)'v';
        BinaryPrimitives.WriteUInt32BigEndian(t[8..], uint.MaxValue);
        Assert.Throws<ImageFormatException>(() => ColorProfile.FromIcc(g));

        // A profile whose size field exceeds the data.
        byte[] s = ColorProfile.Srgb.IccBytes.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(s, (uint)s.Length + 100);
        Assert.Throws<ImageFormatException>(() => ColorProfile.FromIcc(s));
    }

    private static int FindTag(byte[] p, string sig)
    {
        uint n = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(128));
        for (int i = 0; i < n; i++)
        {
            int e = 132 + (i * 12);
            if (BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(e)) == IccData.Sig(sig))
            {
                return (int)BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(e + 4));
            }
        }

        throw new InvalidOperationException(sig);
    }

    [Fact]
    public void MutatedAndTruncatedExifGivesOnlyTypedErrors()
    {
        var rnd = new Random(777);
        var sw = Stopwatch.StartNew();
        foreach (bool le in new[] { true, false })
        {
            byte[] seed = MetadataTests.BuildExif(le, 6, prefix: le);
            for (int len = 0; len <= seed.Length; len++)
            {
                ExerciseExif(seed.AsSpan(0, len).ToArray());
            }

            for (int i = 0; i < 3000; i++)
            {
                byte[] m = (byte[])seed.Clone();
                int flips = 1 + rnd.Next(5);
                for (int f = 0; f < flips; f++)
                {
                    m[rnd.Next(m.Length)] = (byte)rnd.Next(256);
                }

                ExerciseExif(m);
            }
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), sw.Elapsed.ToString());
    }

    private static void ExerciseExif(byte[] blob)
    {
        try
        {
            _ = ExifData.Parse(blob);
        }
        catch (ImageFormatException)
        {
            // Typed errors are the contract.
        }

        try
        {
            _ = ExifWriter.Patch(blob, 100, 50, 1);
            _ = ExifWriter.Patch(blob, 100, 50, 6);
        }
        catch (ImageFormatException)
        {
        }
    }

    [Fact]
    public void ExifLoopsAndHugeCountsAreHandled()
    {
        // The Exif pointer of IFD0 points back at IFD0, and an entry claims 4 billion values.
        byte[] b = MetadataTests.BuildExif(true, 1);
        int ifd0 = 8;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(ifd0 + 2 + (4 * 12) + 8), (uint)ifd0);
        _ = ExifData.Parse(b);

        byte[] h = MetadataTests.BuildExif(true, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(ifd0 + 2 + 4), uint.MaxValue);
        Assert.Throws<ImageFormatException>(() => ExifData.Parse(h));

        byte[] t = MetadataTests.BuildExif(true, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(ifd0), 65535);
        Assert.Throws<ImageFormatException>(() => ExifData.Parse(t));
        Assert.Throws<ImageFormatException>(() => ExifData.Parse(new byte[] { 1, 2, 3 }));
        Assert.False(new ImageMetadata { Exif = new byte[] { 1, 2, 3 } }.TryReadExif(out _));
    }
}
