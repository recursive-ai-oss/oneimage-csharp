using System.Buffers.Binary;
using System.IO.Compression;
using OneImage.Text.Fonts;

namespace OneImage.Text.Tests;

/// <summary>Small fonts that ask for far more work or memory than their size suggests.</summary>
public class TextCostTests
{
    private static byte[] Square()
    {
        // One contour of four on-curve points without instructions.
        return [0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 3, 0, 0, 1, 1, 1, 1, 0, 0, 1, 0, 0, 0, 255, 0, 0, 0, 0, 0, 1, 0, 0, 0];
    }

    [Fact]
    public void WholeZoneInstructionsCostTheirPoints()
    {
        // Function 0 interpolates the zone; the glyph calls it 30,000 times, 90,000 instructions on their own.
        byte[] fpgm = [0xB0, 0x00, 0x2C, 0x30, 0x2D];
        byte[] maxp = new byte[32];
        maxp[17] = 16;
        maxp[19] = 16;
        maxp[21] = 16;
        maxp[25] = 64;
        TrueTypeHinter h = TrueTypeHinter.Create(1000, 12, fpgm, Array.Empty<byte>(), new byte[8], maxp)!;
        float[] x = new float[8];
        float[] y = new float[8];
        byte[] program = [0xB9, 0x75, 0x30, 0x00, 0x00, 0x2A];
        var budget = new TrueTypeHinter.HintBudget();
        Assert.False(h.TryHint(x, y, new bool[8], 0, 8, [7], program, budget));
    }

    [Fact]
    public void ALayoutStopsHintingWhenItsWorkIsUsedUp()
    {
        // SCFS moves point 0 up one pixel, so a hinted glyph differs from its plain outline.
        byte[] move = [0x00, 0xB1, 0x00, 0x40, 0x48];
        byte[] glyph = [0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 3, 0, (byte)move.Length, .. move, 1, 1, 1, 1, 0, 0, 1, 0, 0, 0, 255, 0, 0, 0, 0, 0, 1, 0, 0, 0];
        FontFace face = FontFile.Parse(MiniFont.TrueTypeHinted([Square(), glyph, glyph], [0x00]))[0];
        var work = new HintWork { Left = 1 };

        float[] first = face.GetHintedOutline(1, 12f, work).Coords;
        Assert.NotEqual(face.GetOutline(1).Coords, first);
        Assert.Equal(face.GetOutline(2).Coords, face.GetHintedOutline(2, 12f, work).Coords);
        Assert.Equal(first, face.GetHintedOutline(1, 12f, work).Coords);
        Assert.NotEqual(face.GetOutline(2).Coords, face.GetHintedOutline(2, 12f, new HintWork()).Coords);
    }

    [Fact]
    public void FacesOfAWoff2CollectionShareTheirTables()
    {
        const int Faces = 100;
        byte[] font = Woff2Collection(MiniFont.TrueTypeHinted([Square()], [0x00]), Faces, 4 << 20);
        long before = GC.GetAllocatedBytesForCurrentThread();
        List<FontFace> faces = FontFile.Parse(font);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(Faces, faces.Count);
        Assert.True(allocated < 64 << 20, $"allocated {allocated} bytes for {Faces} faces sharing 4 MiB");
    }

    [Fact]
    public void OverlappingWoffTablesAreRefused()
    {
        byte[] woff = new byte[44 + 40 + 100];
        "wOFF"u8.CopyTo(woff);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(8), (uint)woff.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff.AsSpan(12), 2);
        for (int i = 0; i < 2; i++)
        {
            Span<byte> e = woff.AsSpan(44 + (20 * i), 20);
            BinaryPrimitives.WriteUInt32BigEndian(e, (uint)(0x61616161 + i));
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], 0);
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], 100);
            BinaryPrimitives.WriteUInt32BigEndian(e[12..], 100);
        }

        FontFormatException error = Assert.Throws<FontFormatException>(() => FontFile.Parse(woff));
        Assert.Contains("overlap", error.Message);
    }

    // A WOFF2 collection whose faces all name the same tables, one of them padding that compresses well.
    private static byte[] Woff2Collection(byte[] sfnt, int faces, int padding)
    {
        var directory = new MemoryStream();
        var data = new MemoryStream();
        int tables = BinaryPrimitives.ReadUInt16BigEndian(sfnt.AsSpan(4));
        void Add(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> table)
        {
            // Flags 63: the tag follows. glyf and loca take version 3, which means they are stored as they are.
            bool outlines = tag.SequenceEqual("glyf"u8) || tag.SequenceEqual("loca"u8);
            directory.WriteByte((byte)(outlines ? 0xFF : 63));
            directory.Write(tag);
            for (int shift = 28; shift >= 0; shift -= 7)
            {
                if (shift == 0 || table.Length >> shift != 0)
                {
                    directory.WriteByte((byte)(((table.Length >> shift) & 0x7F) | (shift == 0 ? 0 : 0x80)));
                }
            }

            data.Write(table);
        }

        for (int i = 0; i < tables; i++)
        {
            ReadOnlySpan<byte> record = sfnt.AsSpan(12 + (16 * i), 16);
            Add(record[..4], sfnt.AsSpan((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..])));
        }

        byte[] pad = new byte[padding];
        var random = new Random(1);
        for (int i = 0; i < padding; i += 700)
        {
            pad[i] = (byte)random.Next(256);
        }

        Add("ZZZZ"u8, pad);
        directory.Write([0, 1, 0, 0, (byte)faces]);
        for (int f = 0; f < faces; f++)
        {
            directory.WriteByte((byte)(tables + 1));
            directory.Write([0, 1, 0, 0]);
            for (int i = 0; i <= tables; i++)
            {
                directory.WriteByte((byte)i);
            }
        }

        byte[] compressed = new byte[BrotliEncoder.GetMaxCompressedLength((int)data.Length)];
        Assert.True(BrotliEncoder.TryCompress(data.ToArray(), compressed, out int length, 5, 22));
        byte[] file = new byte[48 + (int)directory.Length + length];
        "wOF2"u8.CopyTo(file);
        "ttcf"u8.CopyTo(file.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), (uint)file.Length);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(12), (ushort)(tables + 1));
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(20), (uint)length);
        directory.ToArray().CopyTo(file, 48);
        compressed.AsSpan(0, length).CopyTo(file.AsSpan(48 + (int)directory.Length));
        return file;
    }
}
