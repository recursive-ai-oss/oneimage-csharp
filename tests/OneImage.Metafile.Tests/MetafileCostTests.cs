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
}
