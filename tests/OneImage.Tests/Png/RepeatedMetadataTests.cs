using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace OneImage.Tests.Png;

/// <summary>Compressed metadata that a file can make a reader inflate again and again.</summary>
public sealed class RepeatedMetadataTests
{
    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] chunk = new byte[data.Length + 12];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        System.Text.Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        uint crc = uint.MaxValue;
        foreach (byte b in chunk.AsSpan(4, data.Length + 4))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0 - (crc & 1)));
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(data.Length + 8), ~crc);
        return chunk;
    }

    private static byte[] Deflated(byte[] data)
    {
        var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            z.Write(data);
        }

        return compressed.ToArray();
    }

    // A 1 x 1 gray PNG with the given chunks before its data.
    private static byte[] Png(params byte[][] chunks) =>
    [
        0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10,
        .. Chunk("IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 0, 0, 0, 0]),
        .. chunks.SelectMany(c => c),
        .. Chunk("IDAT", Deflated([0, 0])),
        .. Chunk("IEND", []),
    ];

    private static long Allocated(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static readonly byte[] Profile = Deflated(new byte[8_000_000]);

    [Fact]
    public void IconEntriesSharingAPictureReadNoneOfItsMetadata()
    {
        byte[] png = Png(Chunk("iCCP", [(byte)'x', 0, 0, .. Profile]));
        const int Entries = 1000;
        byte[] ico = new byte[6 + (16 * Entries) + png.Length];
        ico[2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), Entries);
        for (int i = 0; i < Entries; i++)
        {
            Span<byte> entry = ico.AsSpan(6 + (16 * i), 16);
            entry[0] = entry[1] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], png.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], 6 + (16 * Entries));
        }

        png.CopyTo(ico, 6 + (16 * Entries));
        ImageInfo? info = null;
        Assert.True(Allocated(() => info = Image.Identify(ico)) < 4_000_000);
        Assert.Equal(Entries, info!.Frames.Count);
        Assert.Equal(new Rgba32(0, 0, 0, 255), Image.Load(ico).Frames[Entries - 1].ToArray<Rgba32>()[0]);
    }

    // A damaged profile or packet is dropped; the ones after it are not tried.
    [Theory]
    [InlineData("iCCP")]
    [InlineData("iTXt")]
    public void OnlyTheFirstDamagedProfileOrPacketIsInflated(string type)
    {
        byte[] truncated = Profile[..^20];
        byte[] head = type == "iCCP" ? [(byte)'x', 0, 0] : [.. "XML:com.adobe.xmp"u8, 0, 1, 0, 0, 0];
        byte[] file = Png([.. Enumerable.Repeat(Chunk(type, [.. head, .. truncated]), 40)]);
        Assert.True(Allocated(() => Image.Identify(file)) < 60_000_000);
    }
}
