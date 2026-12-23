namespace OneImage.Codecs.Avif;

/// <summary>A run of bytes of an item's data: an offset from the start of the file, or into the <c>idat</c> box. Length 0 means up to the end.</summary>
internal readonly record struct AvifExtent(long Offset, long Length);

/// <summary>Where the coded bytes of one item are.</summary>
/// <param name="ConstructionMethod">0: file offsets. 1: offsets into the <c>idat</c> box. Anything else cannot be read.</param>
/// <param name="External">The data is in another file.</param>
/// <param name="Extents">The runs, in order.</param>
internal sealed record AvifLocation(int ConstructionMethod, bool External, AvifExtent[] Extents);

/// <summary>Colour description by code points (ITU-T H.273), needed to turn YUV into RGB.</summary>
internal readonly record struct AvifNclx(int Primaries, int Transfer, int Matrix, bool FullRange);

/// <summary>The crop, turn and mirror to apply to the decoded picture, in this order.</summary>
/// <param name="CropWidth">Width kept from the top-left corner, or 0 for no crop.</param>
/// <param name="CropHeight">Height kept from the top-left corner, or 0 for no crop.</param>
/// <param name="QuarterTurns">Anticlockwise quarter turns, 0..3.</param>
/// <param name="MirrorAxis">-1: none. 0: top and bottom are exchanged. 1: left and right are exchanged.</param>
internal readonly record struct AvifTransform(int CropWidth, int CropHeight, int QuarterTurns, int MirrorAxis)
{
    public static AvifTransform None => new(0, 0, 0, -1);
}

/// <summary>One image item: a coded AV1 image, or a grid assembled from tiles.</summary>
internal sealed class AvifImage
{
    /// <summary>Gets the item ID; 0 for the alpha "grid" that exists only as one alpha image per tile.</summary>
    public uint ItemId { get; init; }

    /// <summary>Gets the spatial extent before any transform: the coded size, or a grid's output size.</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Gets the body of the <c>av1C</c> box; for a grid, that of its first tile.</summary>
    public ReadOnlyMemory<byte> Av1Config { get; init; }

    public int BitDepth { get; init; }

    public bool Monochrome { get; init; }

    /// <summary>Gets the operating point to decode (<c>a1op</c>), or -1 when the file names none.</summary>
    public int OperatingPoint { get; init; } = -1;

    /// <summary>Gets the spatial layer to show (<c>lsel</c>), or -1 when the file names none.</summary>
    public int Layer { get; init; } = -1;

    public AvifNclx? Nclx { get; init; }

    public ReadOnlyMemory<byte> Icc { get; init; }

    public AvifTransform Transform { get; init; } = AvifTransform.None;

    /// <summary>Gets where the item's bytes are (the coded picture, or the grid description); null when there is no item of its own.</summary>
    public AvifLocation? Location { get; init; }

    /// <summary>Gets the tiles in row-major order, or null for a coded image.</summary>
    public AvifImage[]? Tiles { get; init; }
}

/// <summary>What the boxes of an AVIF file say. This is what a picture decoder starts from.</summary>
internal sealed class AvifFile
{
    /// <summary>Gets the size as displayed.</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    public PixelFormat Format { get; init; }

    public ReadOnlyMemory<byte> Icc { get; init; }

    public int FrameCount { get; init; } = 1;

    /// <summary>Gets one delay per frame of a sequence, or null for a still image.</summary>
    public TimeSpan[]? Delays { get; init; }

    public int LoopCount { get; init; }

    /// <summary>Gets the primary image item; null when a sequence file describes none. It is the first picture, not the sequence.</summary>
    public AvifImage? Primary { get; init; }

    /// <summary>Gets the alpha image of <see cref="Primary"/>, if any.</summary>
    public AvifImage? Alpha { get; init; }

    /// <summary>Gets whether colour values are already multiplied by alpha.</summary>
    public bool Premultiplied { get; init; }

    /// <summary>Gets the content of the <c>idat</c> box.</summary>
    public ReadOnlyMemory<byte> ItemData { get; init; }

    /// <summary>
    /// Gathers the bytes of an image's item from the file it was parsed from. Picture data is not needed for parsing, so this is
    /// where a file that was cut short fails.
    /// </summary>
    /// <exception cref="ImageFormatException">The data is missing, external or addressed in an unsupported way.</exception>
    public byte[] ReadData(Stream source, AvifImage image)
    {
        if (image.Location is not { External: false, ConstructionMethod: 0 or 1 } location)
        {
            throw new ImageFormatException("AVIF item data is missing, in another file or addressed in an unsupported way.");
        }

        bool inline = location.ConstructionMethod == 1;
        long available = inline ? ItemData.Length : source.Length;

        // Extents may overlap, so their sum is bounded as well as each one: an item is never larger than what holds it.
        long total = 0;
        foreach (AvifExtent e in location.Extents)
        {
            long length = e.Length == 0 ? available - e.Offset : e.Length;
            if (e.Offset > available || length <= 0 || length > available - e.Offset || length > available - total)
            {
                throw new ImageFormatException("AVIF item data lies outside the file.");
            }

            total += length;
        }

        if (total == 0 || total > Array.MaxLength)
        {
            throw new ImageFormatException("AVIF item data is empty or too large.");
        }

        byte[] data = new byte[total];
        int done = 0;
        foreach (AvifExtent e in location.Extents)
        {
            int length = (int)(e.Length == 0 ? available - e.Offset : e.Length);
            if (inline)
            {
                ItemData.Span.Slice((int)e.Offset, length).CopyTo(data.AsSpan(done));
            }
            else
            {
                source.Position = e.Offset;
                if (source.ReadAtLeast(data.AsSpan(done, length), length, throwOnEndOfStream: false) < length)
                {
                    throw new ImageFormatException("AVIF item data is cut off.");
                }
            }

            done += length;
        }

        return data;
    }

    /// <summary>Reads a grid's description and checks it against the tiles the file lists.</summary>
    /// <exception cref="ImageFormatException">The description is missing or does not match.</exception>
    public (int Rows, int Columns, int Width, int Height) ReadGrid(Stream source, AvifImage grid)
    {
        ReadOnlySpan<byte> data = ReadData(source, grid);
        var r = new FieldReader(data);
        int version = r.U8();
        int size = (r.U8() & 1) != 0 ? 4 : 2;
        int rows = r.U8() + 1;
        int columns = r.U8() + 1;
        ulong width = r.UInt(size);
        ulong height = r.UInt(size);
        if (version != 0 || grid.Tiles is null || rows * columns != grid.Tiles.Length || width is 0 or > int.MaxValue || height is 0 or > int.MaxValue)
        {
            throw new ImageFormatException("AVIF grid description does not match its tiles.");
        }

        return (rows, columns, (int)width, (int)height);
    }
}
