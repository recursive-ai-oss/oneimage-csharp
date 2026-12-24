using System.Numerics;

namespace OneImage.Metafile.Tests;

public sealed class MetafileCostTests
{
    private static byte[] Ellipses(int count)
    {
        var emf = new EmfBuilder().CreateBrush(1, 0, EmfBuilder.Rgb(255, 0, 0)).Select(1);
        for (int i = 0; i < count; i++)
        {
            emf.Ellipse(0, 0, 99, 99);
        }

        return emf.Build();
    }

    private static double Cost(byte[] emf, int size, MetafileLimits limits)
    {
        MetafileDocument doc = MetafileDocument.Parse(emf, new MetafileReadOptions { Limits = limits });
        RectD pic = doc.Info.PictureRectangle;
        Matrix3x2 whole = Matrix3x2.CreateTranslation((float)-pic.Left, (float)-pic.Top) * Matrix3x2.CreateScale((float)(size / pic.Width), (float)(size / pic.Height));
        return MetafilePaintCost.Check(doc, whole, size, size, new FontResolver(new MetafileFontOptions()), limits, default);
    }

    [Fact]
    public void PaintingTheSamePlaceAgainAndAgainIsRefusedBeforeDrawing()
    {
        var config = new ImageConfiguration().Add(new MetafileFormat());
        Image img = Image.Load(Ellipses(4000), new LoadOptions { Configuration = config }).Resize(width: 4000);
        ImageLimitException ex = Assert.Throws<ImageLimitException>(() => img.ToArray<Rgba32>());
        Assert.Contains("MaxPaintPasses", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PaintCostGrowsWithEveryShapeAndCanBeAllowed()
    {
        double one = Cost(Ellipses(1), 1000, MetafileLimits.Default);
        double ten = Cost(Ellipses(10), 1000, MetafileLimits.Default);
        Assert.InRange(ten, 9.9 * one, 10.1 * one);
        Assert.Throws<ImageLimitException>(() => Cost(Ellipses(2000), 1000, MetafileLimits.Default));
        Assert.True(Cost(Ellipses(2000), 1000, new MetafileLimits { MaxPaintPasses = 10_000 }) > 1e9);
    }

    [Fact]
    public void LineBreakingGivesTheSameLinesAsMeasuringEveryPrefix()
    {
        var fonts = new FontResolver(MetafileRenderTests.TestFonts());
        var spec = new FontSpec("Noto Sans", -12);
        OneImage.Text.Font font = fonts.CreateFont(spec, fonts.EmSize(spec))!;
        string[] pieces = ["a", "W", "i", " ", " ", "\n", "\uD83D\uDE00", ".", "mm"];
        var random = new Random(1);
        for (int run = 0; run < 3000; run++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(1, 40)).Select(_ => pieces[random.Next(pieces.Length)]));
            double avail = random.Next(-5, 120);
            Assert.Equal(Reference(text, font, avail), MetafileRenderer.BreakLines(text, font, avail));
        }
    }

    [Fact]
    public void LineBreakingOfOneLongWordAndOfOneLongLineFinishes()
    {
        var fonts = new FontResolver(MetafileRenderTests.TestFonts());
        var spec = new FontSpec("Noto Sans", -12);
        OneImage.Text.Font font = fonts.CreateFont(spec, fonts.EmSize(spec))!;
        Assert.True(MetafileRenderer.BreakLines(new string('a', 200_000), font, 100).Count > 1000);
        Assert.Single(MetafileRenderer.BreakLines(string.Concat(Enumerable.Repeat("a ", 200_000)), font, 1e12));
    }

    // The plain rule, which measures each candidate from its start.
    private static List<(string Text, double Width)> Reference(string text, OneImage.Text.Font font, double avail)
    {
        double Adv(string s)
        {
            double w = 0;
            for (int i = 0; i < s.Length; i++)
            {
                int cp = s[i];
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    cp = char.ConvertToUtf32(s[i], s[i + 1]);
                    i++;
                }

                w += font.GetAdvance(cp);
            }

            return w;
        }

        var lines = new List<(string, double)>();
        foreach (string para in text.Split('\n'))
        {
            string line = string.Empty;
            foreach (string word in System.Text.RegularExpressions.Regex.Matches(para, "[^ ]* |[^ ]+$").Select(m => m.Value))
            {
                string candidate = line + word;
                if (line.Length > 0 && Adv(candidate.TrimEnd(' ')) > avail)
                {
                    lines.Add((line.TrimEnd(' '), Adv(line.TrimEnd(' '))));
                    line = word.TrimStart(' ');
                }
                else
                {
                    line = candidate;
                }

                while (Adv(line) > avail && line.Length > 1)
                {
                    int n = line.Length - 1;
                    while (n > 1 && Adv(line[..n]) > avail)
                    {
                        n--;
                    }

                    lines.Add((line[..n], Adv(line[..n])));
                    line = line[n..];
                }
            }

            lines.Add((line.TrimEnd(' '), Adv(line.TrimEnd(' '))));
        }

        return lines;
    }

    [Fact]
    public void WhatEveryTileRepeatsIsCountedForEveryTile()
    {
        var emf = new EmfBuilder();
        for (int i = 0; i < 100; i++)
        {
            emf.ExtTextOutW("abcdefghij", 5, 5);
        }

        byte[] text = emf.Build();

        // Four times the side is sixteen times the tiles, and each glyph is laid out again for every one of them.
        Assert.True(Cost(text, 4096, MetafileLimits.Default) > 10 * Cost(text, 1024, MetafileLimits.Default));
    }

    [Fact]
    public void ALargeBitmapDrawsTheSamePixelsFromTheKeptSource()
    {
        // Over 2^20 source pixels, so each tile takes only its own part of one kept source.
        byte[] emf = new EmfBuilder().StretchDibits(0, 0, 100, 100, 1100, 1000, (x, y) => ((byte)(x / 100 * 20), (byte)(y / 100 * 20), 0)).Build();
        var r = MetafileRenderTests.Render(emf, width: 400);
        foreach ((int x, int y) in new[] { (5, 5), (130, 130), (201, 301), (390, 390) })
        {
            Rgba32 p = r.Pixels[(y * r.Width) + x];
            Assert.InRange(p.R - ((x + 0.5) * 1100 / r.Width / 100 * 20), -20, 1);
            Assert.InRange(p.G - ((y + 0.5) * 1000 / r.Height / 100 * 20), -20, 1);
        }
    }

    [Fact]
    public void AClipBuiltOfManyHolesIsCountedWithAllItsHoles()
    {
        byte[] Holes(int count)
        {
            var emf = new EmfBuilder();
            for (int i = 0; i < count; i++)
            {
                emf.ExcludeClipRect(i % 50 * 2, i / 50 * 2, (i % 50 * 2) + 1, (i / 50 * 2) + 1);
            }

            return emf.Rectangle(0, 0, 99, 99).Build();
        }

        Assert.True(Cost(Holes(20), 1000, MetafileLimits.Default) < 1e8);
        Assert.Throws<ImageLimitException>(() => Cost(Holes(2000), 1000, MetafileLimits.Default));
    }

    [Fact]
    public void ALargeBitmapThatCannotBeKeptIsCountedForEveryTile()
    {
        // Two run-length bitmaps of 2^26 pixels in a few bytes, each drawn over the whole picture; only one of them can be kept.
        byte[] Blits(int count)
        {
            var emf = new EmfBuilder();
            for (int i = 0; i < count; i++)
            {
                var body = new byte[72 + 40 + 1024 + 4];
                void W(int at, int v) => System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(at), v);
                W(40 - 0, 80);
                int[] head = [0, 0, 99, 99, 0, 0, 0, 0, 8192, 8192, 80, 40 + 1024, 80 + 40 + 1024, 2, 0, 0x00CC0020, 100, 100];
                for (int k = 0; k < head.Length; k++)
                {
                    W(k * 4, head[k]);
                }

                int[] info = [40, 8192, 8192, 1 | (8 << 16), 1, 2, 0, 0, 256, 0];
                for (int k = 0; k < info.Length; k++)
                {
                    W(72 + (k * 4), info[k]);
                }

                body[^3] = 1;
                emf.Raw(81, body);
            }

            return emf.Build();
        }

        double one = Cost(Blits(1), 1000, MetafileLimits.Default);
        Assert.InRange(one, 1L << 26, 1.2 * (1L << 26));
        Assert.Throws<ImageLimitException>(() => Cost(Blits(2), 1000, MetafileLimits.Default));
    }
}
