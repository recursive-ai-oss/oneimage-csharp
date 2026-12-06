using System.Buffers.Binary;
using System.Text;

namespace OneImage.Svg.Tests;

/// <summary>
/// <c>baseline-shift</c> keywords and line-height percentages, rebuilt from the public CSS Inline 3 reftests
/// (baseline-shift-{top,bottom,center,length-percentage}-svg): an em-square font whose glyph is a full box makes the
/// expected pixels exact.
/// </summary>
[Collection(SvgSerial.Name)]
public class SvgBaselineShiftTests
{
    private const string Ns = SvgRenderTests.Ns;

    // A TrueType font with units-per-em 1000, ascent 800, descent 200, a space and an 'X' that fills its whole 1000 x 1000 cell.
    private static byte[] SquareFont()
    {
        static byte[] Be(params int[] v)
        {
            var b = new byte[v.Length * 2];
            for (int i = 0; i < v.Length; i++)
            {
                BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(i * 2), (short)v[i]);
            }

            return b;
        }

        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(12), 0x5F0F3CF5);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(36), -200);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(40), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(42), 800);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1);
        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteUInt32BigEndian(hhea, 0x00010000);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(10), 1000);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), 3);
        byte[] maxp = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(maxp, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4), 3);
        byte[] hmtx = [.. Be(1000, 0, 1000, 0, 1000, 0)];
        byte[] cmap = new byte[12 + 10 + (2 * 57)];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), 12);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12), 6);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(14), (ushort)(10 + (2 * 57)));
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(18), 0x20);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(20), 57);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(22), 2); // space
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(22 + (2 * (0x58 - 0x20))), 1); // X

        // One closed contour: (0,-200) (1000,-200) (1000,800) (0,800) as 16-bit deltas.
        byte[] glyf = [.. Be(1, 0, -200, 1000, 800, 3, 0), 1, 1, 1, 1, .. Be(0, 1000, 0, -1000), .. Be(-200, 0, 1000, 0)];
        byte[] loca = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(12), (uint)glyf.Length);
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4), 0);
        // Glyph 0 empty, glyph 1 = glyf, glyph 2 empty.
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(8), (uint)glyf.Length);

        var name = new List<byte>();
        string[] strings = ["Ahem", "Regular", "Ahem", "Ahem"];
        int[] ids = [1, 2, 4, 6];
        var data = new List<byte>();
        var records = new List<byte>();
        for (int i = 0; i < 4; i++)
        {
            byte[] s = Encoding.BigEndianUnicode.GetBytes(strings[i]);
            records.AddRange(Be(3, 1, 0x409, ids[i], s.Length, data.Count));
            data.AddRange(s);
        }

        name.AddRange(Be(0, 4, 6 + (12 * 4)));
        name.AddRange(records);
        name.AddRange(data);

        (string, byte[])[] tables =
        [
            ("cmap", cmap), ("glyf", glyf), ("head", head), ("hhea", hhea), ("hmtx", hmtx), ("loca", loca), ("maxp", maxp), ("name", [.. name]),
        ];
        var ms = new MemoryStream();
        var w = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(w, 0x00010000);
        ms.Write(w);
        BinaryPrimitives.WriteUInt16BigEndian(w, (ushort)tables.Length);
        ms.Write(w, 0, 2);
        ms.Write(new byte[6]);
        int offset = 12 + (16 * tables.Length);
        foreach ((string tag, byte[] d) in tables)
        {
            ms.Write(Encoding.ASCII.GetBytes(tag));
            ms.Write(new byte[4]);
            BinaryPrimitives.WriteUInt32BigEndian(w, (uint)offset);
            ms.Write(w);
            BinaryPrimitives.WriteUInt32BigEndian(w, (uint)d.Length);
            ms.Write(w);
            offset += (d.Length + 3) & ~3;
        }

        foreach ((_, byte[] d) in tables)
        {
            ms.Write(d);
            ms.Write(new byte[((d.Length + 3) & ~3) - d.Length]);
        }

        return ms.ToArray();
    }

    private static Rgba32[] Render(string body, int w, int h)
    {
        var fonts = new SvgFontOptions { UseSystemFonts = false };
        fonts.AddFont(SquareFont());
        var config = new ImageConfiguration().Add(new SvgFormat(fonts: fonts));
        string svg = $"<svg {Ns} width='{w}' height='{h}' viewBox='0 0 {w} {h}'>{body}</svg>";
        return Image.Load(Encoding.UTF8.GetBytes(svg), new LoadOptions { Configuration = config }).ToArray<Rgba32>();
    }

    // The inclusive bounds of the opaque pixels that satisfy the color test.
    private static (int X0, int Y0, int X1, int Y1) Box(Rgba32[] px, int w, Func<Rgba32, bool> color)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
        for (int i = 0; i < px.Length; i++)
        {
            if (px[i].A == 255 && color(px[i]))
            {
                x0 = Math.Min(x0, i % w);
                x1 = Math.Max(x1, i % w);
                y0 = Math.Min(y0, i / w);
                y1 = Math.Max(y1, i / w);
            }
        }

        return (x0, y0, x1, y1);
    }

    private static bool Black(Rgba32 p) => p.R < 64 && p.G < 64 && p.B < 64;

    private static bool Green(Rgba32 p) => p.G > 100 && p.R < 64;

    // Black pixels split by column range: the 100 px box, the 20 px box beyond x = 200.
    private static (int X0, int Y0, int X1, int Y1) BlackBetween(Rgba32[] px, int w, int xFrom, int xTo)
    {
        var copy = (Rgba32[])px.Clone();
        for (int i = 0; i < copy.Length; i++)
        {
            int x = i % w;
            if (x < xFrom || x >= xTo)
            {
                copy[i] = default;
            }
        }

        return Box(copy, w, Black);
    }

    private static string Spans(string keyword) =>
        $"<text y='80' style=\"font: 20px/1 'Ahem';\"><tspan baseline-shift='{keyword}' font-size='100' fill='black'>X</tspan> " +
        $"<tspan baseline-shift='{keyword}' font-size='60' fill='green'>X</tspan> <tspan baseline-shift='{keyword}' font-size='20' fill='black'>X</tspan></text>";

    [Theory]
    [InlineData("top", 0, 0, 0)]
    [InlineData("bottom", 0, 40, 80)]
    [InlineData("center", 0, 20, 40)]
    public void KeywordsAlignTheBoxesToTheLineBox(string keyword, int top100, int top60, int top20)
    {
        Rgba32[] px = Render(Spans(keyword), 240, 120);
        Assert.Equal((0, top100, 99, top100 + 99), BlackBetween(px, 240, 0, 110));
        Assert.Equal((120, top60, 179, top60 + 59), Box(px, 240, Green));
        Assert.Equal((200, top20, 219, top20 + 19), BlackBetween(px, 240, 190, 240));
    }

    [Fact]
    public void LengthsEmAndPercentagesOfLineHeightMoveTheBaseline()
    {
        const string body = "<rect width='60' height='60' fill='green'/><text x='80' y='56' style=\"font: 20px/2 'Ahem';\">" +
            "<tspan baseline-shift='0' fill='black'>X</tspan> <tspan baseline-shift='1em' fill='black'>X</tspan> <tspan baseline-shift='-100%' fill='black'>X</tspan></text>";
        Rgba32[] px = Render(body, 200, 120);
        Assert.Equal((80, 40, 99, 59), BlackBetween(px, 200, 80, 110));
        Assert.Equal((120, 20, 139, 39), BlackBetween(px, 200, 110, 150));
        Assert.Equal((160, 80, 179, 99), BlackBetween(px, 200, 150, 200));
    }

    [Fact]
    public void ANestedSpanFollowsItsKeywordParentAndShiftsAccumulate()
    {
        // The 60 px parent sits on the bottom (baseline 88); its child shifts a further 10 px up.
        const string body = "<text y='80' style=\"font: 20px/1 'Ahem';\"><tspan font-size='100' fill='black'>X</tspan> " +
            "<tspan baseline-shift='bottom' font-size='60' fill='black'>X<tspan baseline-shift='10' fill='green'>X</tspan></tspan></text>";
        Rgba32[] px = Render(body, 300, 120);
        // The child inherits 60 px: its baseline is 88 - 10 = 78 and its box spans 30..89 at x = 180 (100 + space + 60).
        Assert.Equal((180, 30, 239, 89), Box(px, 300, Green));
    }
}
