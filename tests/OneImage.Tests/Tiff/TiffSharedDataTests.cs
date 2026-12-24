using System.Buffers.Binary;
using System.IO.Compression;

namespace OneImage.Tests.Tiff;

/// <summary>Small files whose pages, strips, tiles or directory pointers reuse the same bytes to multiply the work of reading them.</summary>
[Collection("TiffJpegSeam")]
public sealed class TiffSharedDataTests
{
    private const int Short = 3;
    private const int Long = 4;

    [Fact]
    public void StripsSharingOneLargeStreamAreRefused()
    {
        // 300 one-row strips, each the same 300 KB of PackBits no-ops followed by the row: 90 MB of reading from a 300 KB file.
        byte[] row = [.. Enumerable.Repeat((byte)0x80, 300_000), 0xF1, 0x07];
        byte[] file = SharedStrips(16, 300, 32773, row, pages: 1);
        Assert.Throws<ImageLimitException>(() => TiffTestUtil.Info(file));

        var open = new ImageLimits { MaxExpansionRatio = double.PositiveInfinity };
        Assert.All(TiffTestUtil.Decode(file, limits: open), v => Assert.Equal(7, v));
    }

    [Fact]
    public void ModestSharingStillDecodes()
    {
        byte[] file = SharedStrips(16, 100, 32773, [0xF1, 0x07], pages: 3);
        Assert.All(TiffTestUtil.Decode(file, frame: 2), v => Assert.Equal(7, v));
    }

    [Fact]
    public void UncompressedStripsReadOnlyTheirOwnRows()
    {
        // Every strip claims the whole 100 KB blob although it holds one 16-byte row.
        byte[] file = SharedStrips(16, 200, 1, new byte[100_000], pages: 1);
        using var stream = new CountingStream(file);
        ImageInfo info = TiffFormat.Instance.Decoder!.ReadInfo(stream, ImageLimits.Default);
        var sink = new CollectSink(16, 200, info.Frames[0].Format);
        stream.BytesRead = 0;
        TiffFormat.Instance.Decoder!.DecodeFrame(stream, info, 0, new DecodeRequest(new ImageRect(0, 0, 16, 200)), sink, ImageLimits.Default, default);
        Assert.Equal(16 * 200, stream.BytesRead);
    }

    [Fact]
    public void RepeatedExifPointersReadTheirDirectoryOnce()
    {
        using var t = new Writer();
        uint pixels = t.Blob(new byte[16]);
        var sub = new (int, int, uint, uint)[5000];
        Array.Fill(sub, (1, 99, 1u, 0u));
        uint subIfd = t.Directory(sub);
        var tags = Page(16, 1, 1, pixels, 16).ToList();
        tags.AddRange(Enumerable.Repeat((34665, Long, 1u, subIfd), 5000));
        t.Page([.. tags]);

        using var stream = new CountingStream(t.ToArray());
        TiffFormat.Instance.Decoder!.ReadInfo(stream, ImageLimits.Default);
        Assert.True(stream.BytesRead < 3 * stream.Length, $"read {stream.BytesRead} bytes of a {stream.Length} byte file");
    }

    [Fact]
    public void OverlappingDirectoriesAreRefused()
    {
        // Three directories of 65000 entries each, shifted by one entry: 800 KB of file for 195000 entries.
        const int Count = 65000;
        const int Base = 34000;
        byte[] file = new byte[Base + 2 + (12 * (Count + 5)) + 8];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), Base);
        for (int i = 0; i < Count + 3; i++)
        {
            Span<byte> entry = file.AsSpan(Base + 2 + (12 * i), 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, 65000);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], Short);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 1);
        }

        (ushort Id, ushort Value)[] tags = [(256, 1), (257, 1), (258, 8), (259, 1), (262, 1), (273, 8), (277, 1), (279, 1)];
        for (int i = 0; i < tags.Length; i++)
        {
            Span<byte> entry = file.AsSpan(Base + 2 + (12 * (Count - 10 + i)), 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, tags[i].Id);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[8..], tags[i].Value);
        }

        for (int page = 0; page < 3; page++)
        {
            int at = Base + (12 * page);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at), Count);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at + 2 + (12 * Count)), page < 2 ? (uint)(at + 12) : 0);
        }

        ImageFormatException e = Assert.Throws<ImageFormatException>(() => TiffTestUtil.Info(file));
        Assert.Contains("overlap", e.Message);
    }

    [Fact]
    public void TooManyStripsOverAllPagesAreRefused()
    {
        // Each page is under the per-page bound; together they name more than 2^22 strips through one shared table.
        const int Strips = 60_000;
        using var t = new Writer();
        uint pixels = t.Blob(new byte[16]);
        uint offsets = t.Longs(Enumerable.Repeat(pixels, Strips));
        uint counts = t.Longs(Enumerable.Repeat(16u, Strips));
        for (int i = 0; i < 80; i++)
        {
            t.Page((256, Long, 1, 16), (257, Long, 1, Strips), (258, Short, 1, 8), (259, Short, 1, 1), (262, Short, 1, 1), (273, Long, Strips, offsets), (278, Long, 1, 1), (279, Long, Strips, counts));
        }

        ImageLimitException e = Assert.Throws<ImageLimitException>(() => TiffTestUtil.Info(t.ToArray()));
        Assert.Contains("strips or tiles", e.Message);
    }

    [Theory]
    [InlineData(1, 1 << 19, 1024)] // one tile of 512 MiB behind a single pixel
    [InlineData(100, 4096, 4096)] // small pages that each decode 16 MiB
    public void TilesFarLargerThanTheImageAreRefused(int pages, int tileWidth, int tileHeight)
    {
        using var t = new Writer();
        uint data = t.Blob(new byte[1000]);
        for (int i = 0; i < pages; i++)
        {
            t.Page((256, Long, 1, 1), (257, Long, 1, 1), (258, Short, 1, 8), (259, Short, 1, 8), (262, Short, 1, 1), (322, Long, 1, (uint)tileWidth), (323, Long, 1, (uint)tileHeight), (324, Long, 1, data), (325, Long, 1, 1000));
        }

        ImageLimitException e = Assert.Throws<ImageLimitException>(() => TiffTestUtil.Info(t.ToArray()));
        Assert.Contains("tiles", e.Message);
    }

    [Fact]
    public void JpegStripsKeepTheCallersScanLimit()
    {
        // A 16x8 progressive strip whose last scan is repeated 150 times: cheap once, but a file can hold any number of strips.
        using var encoded = new MemoryStream();
        using (var canvas = new Canvas(16, 8, PixelFormat.Gray8))
        {
            canvas.Snapshot().Save(encoded, JpegFormat.Instance, new SaveOptions { EncoderOptions = new JpegEncoderOptions { Progressive = true } });
        }

        byte[] jpeg = encoded.ToArray();
        int last = jpeg.AsSpan().LastIndexOf([(byte)0xFF, (byte)0xDA]);
        byte[] scan = jpeg[last..^2];
        byte[] repeated = [.. jpeg[..^2], .. Enumerable.Repeat(scan, 150).SelectMany(s => s), 0xFF, 0xD9];

        byte[] file = SharedStrips(16, 8, 7, repeated, pages: 1, rowsPerStrip: 8);
        ImageLimitException e = Assert.Throws<ImageLimitException>(() => TiffTestUtil.Decode(file));
        Assert.Contains("scans", e.Message);
        Assert.Equal(16 * 8, TiffTestUtil.Decode(file, limits: new ImageLimits { MaxJpegScanPasses = 1000 }).Length);
    }

    private static (int, int, uint, uint)[] Page(int width, int height, int compression, uint offset, uint count) =>
    [
        (256, Long, 1, (uint)width), (257, Long, 1, (uint)height), (258, Short, 1, 8), (259, Short, 1, (uint)compression), (262, Short, 1, 1),
        (273, Long, 1, offset), (279, Long, 1, count),
    ];

    private static byte[] SharedStrips(int width, int height, int compression, byte[] data, int pages, int rowsPerStrip = 1)
    {
        using var t = new Writer();
        uint at = t.Blob(data);
        int strips = height / rowsPerStrip;
        uint offsets = strips == 1 ? at : t.Longs(Enumerable.Repeat(at, strips));
        uint counts = strips == 1 ? (uint)data.Length : t.Longs(Enumerable.Repeat((uint)data.Length, strips));
        for (int i = 0; i < pages; i++)
        {
            t.Page((256, Long, 1, (uint)width), (257, Long, 1, (uint)height), (258, Short, 1, 8), (259, Short, 1, (uint)compression), (262, Short, 1, 1), (273, Long, (uint)strips, offsets), (278, Long, 1, (uint)rowsPerStrip), (279, Long, (uint)strips, counts));
        }

        return t.ToArray();
    }

    /// <summary>A little-endian classic TIFF written by hand, so that offsets can be shared.</summary>
    private sealed class Writer : IDisposable
    {
        private readonly MemoryStream _bytes = new();
        private long _link = 4;

        public void Dispose() => _bytes.Dispose();

        public Writer() => _bytes.Write("II*\0\0\0\0\0"u8);

        public uint Blob(ReadOnlySpan<byte> data)
        {
            uint at = (uint)_bytes.Length;
            _bytes.Position = at;
            _bytes.Write(data);
            return at;
        }

        public uint Longs(IEnumerable<uint> values)
        {
            byte[] b = [.. values.SelectMany(BitConverter.GetBytes)];
            return Blob(b);
        }

        public uint Directory((int Tag, int Type, uint Count, uint Value)[] entries)
        {
            byte[] b = new byte[2 + (entries.Length * 12) + 4];
            BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                Span<byte> e = b.AsSpan(2 + (i * 12), 12);
                BinaryPrimitives.WriteUInt16LittleEndian(e, (ushort)entries[i].Tag);
                BinaryPrimitives.WriteUInt16LittleEndian(e[2..], (ushort)entries[i].Type);
                BinaryPrimitives.WriteUInt32LittleEndian(e[4..], entries[i].Count);
                BinaryPrimitives.WriteUInt32LittleEndian(e[8..], entries[i].Value);
            }

            return Blob(b);
        }

        /// <summary>Appends a directory to the page chain.</summary>
        public void Page(params (int Tag, int Type, uint Count, uint Value)[] entries)
        {
            uint at = Directory(entries);
            _bytes.Position = _link;
            _bytes.Write(BitConverter.GetBytes(at));
            _link = _bytes.Length - 4;
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = base.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }
    }
}
