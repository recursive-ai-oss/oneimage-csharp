using System.Buffers.Binary;

namespace OneImage.Text.Tests;

/// <summary>Fonts with no outline tables: only a plain file whose glyphs are color pictures or SVG documents loads.</summary>
public class OutlinelessFontTests
{
    private const string Cbdt = "NotoColorEmojiCBDT.subset.ttf";

    [Fact]
    public void APlainFontOfColorPicturesLoads() => Assert.Single(new FontCollection().AddCollection(TestFonts.Bytes(Cbdt)));

    [Theory]
    [InlineData("EBDT")] // monochrome bitmaps, which nothing here draws
    [InlineData("XXXX")] // no glyph data at all
    public void AFontWithNothingToDrawIsRefused(string tag)
    {
        byte[] font = TestFonts.Bytes(Cbdt);
        for (int i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4)); i++)
        {
            Span<byte> name = font.AsSpan(12 + (16 * i), 4);
            if (name.SequenceEqual("CBDT"u8))
            {
                System.Text.Encoding.ASCII.GetBytes(tag, name);
            }
        }

        var fonts = new FontCollection();
        Assert.Throws<FontFormatException>(() => fonts.Add(font));
        Assert.Empty(fonts);
    }

    [Fact]
    public void AWrappedFontOfColorPicturesIsRefused()
    {
        var fonts = new FontCollection();
        Assert.Throws<FontFormatException>(() => fonts.Add(Woff(TestFonts.Bytes(Cbdt))));
        Assert.Throws<FontFormatException>(() => fonts.Add(Collection(TestFonts.Bytes(Cbdt))));
        Assert.Empty(fonts);
    }

    // A WOFF 1.0 file with every table stored as it is.
    private static byte[] Woff(byte[] sfnt)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(sfnt.AsSpan(4));
        var data = new MemoryStream();
        byte[] head = new byte[44 + (20 * count)];
        "wOFF"u8.CopyTo(head);
        sfnt.AsSpan(0, 4).CopyTo(head.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(12), (ushort)count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> record = sfnt.AsSpan(12 + (16 * i), 16);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
            Span<byte> entry = head.AsSpan(44 + (20 * i), 20);
            record[..4].CopyTo(entry);
            BinaryPrimitives.WriteUInt32BigEndian(entry[4..], (uint)(head.Length + data.Length));
            BinaryPrimitives.WriteUInt32BigEndian(entry[8..], (uint)length);
            BinaryPrimitives.WriteUInt32BigEndian(entry[12..], (uint)length);
            data.Write(sfnt, offset, length);
            data.Write(new byte[(4 - (length & 3)) & 3]);
        }

        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), (uint)(head.Length + data.Length));
        return [.. head, .. data.ToArray()];
    }

    // A collection of one face: the header, then the font with its table offsets moved past it.
    private static byte[] Collection(byte[] sfnt)
    {
        const int Header = 16;
        byte[] file = new byte[Header + sfnt.Length];
        "ttcf"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(12), Header);
        sfnt.CopyTo(file, Header);
        for (int i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(sfnt.AsSpan(4)); i++)
        {
            Span<byte> offset = file.AsSpan(Header + 12 + (16 * i) + 8, 4);
            BinaryPrimitives.WriteUInt32BigEndian(offset, BinaryPrimitives.ReadUInt32BigEndian(offset) + Header);
        }

        return file;
    }
}
