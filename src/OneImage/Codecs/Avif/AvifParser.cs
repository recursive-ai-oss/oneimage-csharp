using System.Buffers.Binary;

namespace OneImage.Codecs.Avif;

/// <summary>
/// Reads the boxes that describe an AVIF file (ISO base media file format; AV1 Image File Format). Picture data is never read.
/// Nothing here recurses: every box is reached by a fixed path, and every count is checked against the bytes that back it
/// and against a fixed bound before anything is allocated for it.
/// </summary>
internal static class AvifParser
{
    /// <summary>The largest <c>meta</c> or <c>moov</c> box read into memory.</summary>
    internal const int MaxDescriptionBytes = 16 << 20;

    internal const int MaxTopLevelBoxes = 4096;
    internal const int MaxItems = 1 << 17;
    internal const int MaxProperties = 0x7FFF; // What a 15-bit index can name.
    internal const int MaxAssociations = 1 << 20;
    internal const int MaxExtents = 1 << 18;
    internal const int MaxReferences = 1 << 18;
    internal const int MaxTiles = 256 * 256; // A grid has at most 256 rows and columns.
    internal const int MaxTracks = 256;
    internal const int MaxSequenceFrames = 1 << 20;

    private static readonly uint Meta = Code("meta"u8);
    private static readonly uint Moov = Code("moov"u8);
    private static readonly uint Av01 = Code("av01"u8);
    private static readonly uint Grid = Code("grid"u8);
    private static readonly uint Ispe = Code("ispe"u8);
    private static readonly uint Av1C = Code("av1C"u8);
    private static readonly uint Colr = Code("colr"u8);
    private static readonly uint AuxC = Code("auxC"u8);
    private static readonly uint Clap = Code("clap"u8);
    private static readonly uint Irot = Code("irot"u8);
    private static readonly uint Imir = Code("imir"u8);
    private static readonly uint A1op = Code("a1op"u8);
    private static readonly uint Lsel = Code("lsel"u8);

    // Properties a file may mark essential: a reader must refuse an item that needs one it does not know.
    private static readonly HashSet<uint> s_known =
    [
        Ispe, Av1C, Colr, AuxC, Clap, Irot, Imir, A1op, Lsel,
        Code("pixi"u8), Code("pasp"u8), Code("a1lx"u8), Code("clli"u8), Code("mdcv"u8), Code("cclv"u8), Code("amve"u8),
    ];

    // The file chooses its item IDs, and a number hashes to itself: IDs picked to share a bucket would make every
    // insert walk all the earlier ones. HashCode.Combine is seeded per process.
    internal static readonly IEqualityComparer<uint> ItemIds = EqualityComparer<uint>.Create(static (a, b) => a == b, static id => HashCode.Combine(id));

    private static uint Code(ReadOnlySpan<byte> fourcc) => BinaryPrimitives.ReadUInt32BigEndian(fourcc);

    private static ImageFormatException Bad(string what) => new("Invalid AVIF file: " + what + ".");

    public static AvifFile Parse(Stream source, ImageLimits limits)
    {
        long length = source.Length;
        long position = 0;
        bool sequence = false;
        byte[]? meta = null;
        byte[]? moov = null;
        Span<byte> header = stackalloc byte[16];
        for (int count = 0; length - position >= 8; count++)
        {
            if (count == MaxTopLevelBoxes)
            {
                throw Bad("too many boxes");
            }

            source.Position = position;
            ReadExactly(source, header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            int headerSize = 8;
            if (size == 1)
            {
                ReadExactly(source, header[8..]);
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                size = large <= long.MaxValue ? (long)large : throw Bad("box size is out of range");
                headerSize = 16;
            }

            bool description = type == Meta || type == Moov;
            if (size == 0 && !description)
            {
                size = length - position; // The last box.
            }

            if (size < headerSize)
            {
                throw Bad("box size is out of range");
            }

            bool cut = size > length - position;
            if (count == 0)
            {
                Span<byte> major = header[..4];
                if (type != Code("ftyp"u8) || cut || size < headerSize + 8)
                {
                    throw Bad("the file type box is missing or cut off");
                }

                ReadExactly(source, major);
                sequence = major.SequenceEqual("avis"u8);
            }
            else if (description)
            {
                if (cut)
                {
                    throw Bad("the image description is cut off");
                }

                if (size - headerSize > MaxDescriptionBytes)
                {
                    throw new ImageLimitException($"AVIF image description of {size} bytes is larger than {MaxDescriptionBytes}.");
                }

                byte[]? already = type == Meta ? meta : moov;
                if (already is null)
                {
                    byte[] body = new byte[size - headerSize];
                    ReadExactly(source, body);
                    if (type == Meta)
                    {
                        meta = body;
                    }
                    else
                    {
                        moov = body;
                    }
                }
            }

            if (cut || (sequence ? moov : meta) is not null)
            {
                break;
            }

            position += size;
        }

        // The major brand says which of the two descriptions is the picture: the tracks of a sequence, or else the primary item.
        if (sequence && moov is null)
        {
            throw Bad("the sequence description is missing or cut off");
        }

        ItemSet? items = meta is null ? null : ItemSet.Read(meta);
        if (moov is not null && (sequence || items is null))
        {
            return ReadMovie(moov, items, limits);
        }

        return items is null ? throw Bad("the image description is missing or cut off") : ReadStill(items, limits);
    }

    private static void ReadExactly(Stream source, Span<byte> destination)
    {
        if (source.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false) < destination.Length)
        {
            throw Bad("the data ends inside a box");
        }
    }

    // Takes the next box off the front of a box body.
    private static bool Next(ref ReadOnlyMemory<byte> rest, out uint type, out ReadOnlyMemory<byte> body)
    {
        if (rest.IsEmpty)
        {
            type = 0;
            body = default;
            return false;
        }

        var r = new FieldReader(rest.Span);
        ulong size = r.U32();
        type = r.U32();
        int headerSize = 8;
        if (size == 1)
        {
            size = r.U64();
            headerSize = 16;
        }
        else if (size == 0)
        {
            size = (ulong)rest.Length;
        }

        if (size < (ulong)headerSize || size > (ulong)rest.Length)
        {
            throw Bad("box size is out of range");
        }

        body = rest.Slice(headerSize, (int)size - headerSize);
        rest = rest[(int)size..];
        return true;
    }

    private static ReadOnlyMemory<byte>? Find(ReadOnlyMemory<byte> parent, uint wanted)
    {
        while (Next(ref parent, out uint type, out ReadOnlyMemory<byte> body))
        {
            if (type == wanted)
            {
                return body;
            }
        }

        return null;
    }

    private static ReadOnlyMemory<byte> Require(ReadOnlyMemory<byte> parent, ReadOnlySpan<byte> fourcc) =>
        Find(parent, Code(fourcc)) ?? throw Bad($"the '{System.Text.Encoding.ASCII.GetString(fourcc)}' box is missing");

    // ---- Still images ----

    private static AvifFile ReadStill(ItemSet items, ImageLimits limits)
    {
        long tilePixels = 0;
        AvifImage primary = ReadImage(items, items.Primary, limits, ref tilePixels);
        AvifImage? alpha = ReadAlpha(items, primary, limits, ref tilePixels);
        (int width, int height) = Displayed(primary.Width, primary.Height, primary.Transform);
        ReadOnlyMemory<byte> icc = primary.Icc.IsEmpty && primary.Tiles is { } tiles ? tiles[0].Icc : primary.Icc;
        return new AvifFile
        {
            Width = width,
            Height = height,
            Format = FormatFor(primary.BitDepth, primary.Monochrome, alpha is not null),
            Icc = icc.ToArray(),
            Primary = primary,
            Alpha = alpha,
            Premultiplied = alpha is not null && items.Refers("prem"u8, items.Primary, alpha.ItemId),
            ItemData = items.Data,
        };
    }

    private static AvifImage ReadImage(ItemSet items, uint id, ImageLimits limits, ref long tilePixels)
    {
        uint type = items.TypeOf(id);
        if (type != Av01 && type != Grid)
        {
            throw Bad("an image item is missing or is not AV1");
        }

        Properties p = ReadProperties(items, id);
        if (p.UnknownEssential)
        {
            throw Bad("an image needs a property this reader does not know");
        }

        limits.CheckFrame(p.Width, p.Height);
        AvifImage[]? tiles = null;
        if (type == Grid)
        {
            uint[] ids = items.TargetsOf("dimg"u8, id);
            if (ids.Length is 0 or > MaxTiles)
            {
                throw Bad("the grid's tile count is out of range");
            }

            tiles = new AvifImage[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                // Tiles are coded images, never grids, so this goes one level deep and no further.
                if (items.TypeOf(ids[i]) != Av01)
                {
                    throw Bad("a grid tile is missing or is not AV1");
                }

                tiles[i] = ReadImage(items, ids[i], limits, ref tilePixels);
                tilePixels += (long)tiles[i].Width * tiles[i].Height;
                if (tilePixels > limits.MaxTotalPixels)
                {
                    throw new ImageLimitException($"AVIF grid tiles exceed the limit of {limits.MaxTotalPixels} total pixels.");
                }

                if (tiles[i].BitDepth != tiles[0].BitDepth || tiles[i].Monochrome != tiles[0].Monochrome)
                {
                    throw Bad("grid tiles differ in bit depth or channels");
                }
            }
        }
        else if (p.Config.IsEmpty)
        {
            throw Bad("an AV1 image has no configuration (av1C)");
        }

        return new AvifImage
        {
            ItemId = id,
            Width = p.Width,
            Height = p.Height,
            Av1Config = tiles is null ? p.Config : tiles[0].Av1Config,
            BitDepth = tiles is null ? p.BitDepth : tiles[0].BitDepth,
            Monochrome = tiles is null ? p.Monochrome : tiles[0].Monochrome,
            OperatingPoint = p.OperatingPoint,
            Layer = p.Layer,
            Nclx = p.Nclx,
            Icc = p.Icc,
            Transform = p.Transform,
            Location = items.LocationOf(id),
            Tiles = tiles,
        };
    }

    private static AvifImage? ReadAlpha(ItemSet items, AvifImage primary, ImageLimits limits, ref long tilePixels)
    {
        // Which alpha image each item has: "auxl" points from the auxiliary image to the one it belongs to.
        var alphaOf = new Dictionary<uint, uint>(ItemIds);
        var isAlpha = new Dictionary<uint, bool>(ItemIds); // One look at each item, however many references it makes.
        foreach (Reference reference in items.References)
        {
            if (reference.Type != Code("auxl"u8) || (items.TypeOf(reference.From) != Av01 && items.TypeOf(reference.From) != Grid))
            {
                continue;
            }

            if (!isAlpha.TryGetValue(reference.From, out bool usable))
            {
                Properties p = ReadProperties(items, reference.From);
                isAlpha.Add(reference.From, usable = p.IsAlpha && !p.UnknownEssential);
            }

            if (usable)
            {
                foreach (uint to in reference.To)
                {
                    alphaOf.TryAdd(to, reference.From);
                }
            }
        }

        if (alphaOf.TryGetValue(primary.ItemId, out uint whole))
        {
            return ReadImage(items, whole, limits, ref tilePixels);
        }

        // Some grids carry one alpha image per tile instead of an alpha grid.
        if (primary.Tiles is not { } tiles || !Array.TrueForAll(tiles, t => alphaOf.TryGetValue(t.ItemId, out uint a) && items.TypeOf(a) == Av01))
        {
            return null;
        }

        var alpha = new AvifImage[tiles.Length];
        for (int i = 0; i < tiles.Length; i++)
        {
            alpha[i] = ReadImage(items, alphaOf[tiles[i].ItemId], limits, ref tilePixels);
            tilePixels += (long)alpha[i].Width * alpha[i].Height;
            if (tilePixels > limits.MaxTotalPixels)
            {
                throw new ImageLimitException($"AVIF grid tiles exceed the limit of {limits.MaxTotalPixels} total pixels.");
            }
        }

        return new AvifImage
        {
            Width = primary.Width,
            Height = primary.Height,
            Av1Config = alpha[0].Av1Config,
            BitDepth = alpha[0].BitDepth,
            Monochrome = alpha[0].Monochrome,
            Tiles = alpha,
        };
    }

    private sealed class Properties
    {
        public int Width;
        public int Height;
        public ReadOnlyMemory<byte> Config;
        public int BitDepth;
        public bool Monochrome;
        public AvifNclx? Nclx;
        public ReadOnlyMemory<byte> Icc;
        public bool IsAlpha;
        public bool UnknownEssential;
        public int OperatingPoint = -1;
        public int Layer = -1;
        public AvifTransform Transform = AvifTransform.None;
    }

    private static Properties ReadProperties(ItemSet items, uint id)
    {
        var p = new Properties();
        ReadOnlyMemory<byte> clap = default;
        bool turned = false;
        foreach ((int index, bool essential) in items.AssociationsOf(id))
        {
            if (index == 0)
            {
                continue;
            }

            (uint type, ReadOnlyMemory<byte> body) = items.Property(index);
            if (essential && !s_known.Contains(type))
            {
                p.UnknownEssential = true;
            }

            var r = new FieldReader(body.Span);
            if (type == Clap || type == Irot || type == Imir)
            {
                // Readers that do not crop, turn or mirror must not show the image, so a file has to insist.
                if (!essential)
                {
                    throw Bad("a crop, rotation or mirror property is not marked essential");
                }
            }

            // Where a property is repeated, the first one counts.
            if (type == Ispe && p.Width == 0)
            {
                r.FullBox();
                uint width = r.U32();
                uint height = r.U32();
                if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue)
                {
                    throw Bad("the image size is out of range");
                }

                (p.Width, p.Height) = ((int)width, (int)height);
            }
            else if (type == Av1C && p.Config.IsEmpty)
            {
                (p.BitDepth, p.Monochrome) = ReadConfig(body.Span);
                p.Config = body;
            }
            else if (type == Colr)
            {
                ReadColour(body, ref p.Nclx, ref p.Icc);
            }
            else if (type == AuxC)
            {
                r.FullBox();
                p.IsAlpha |= IsAlphaUrn(r.Rest);
            }
            else if (type == Clap && clap.IsEmpty)
            {
                r.Skip(32);
                clap = body;
            }
            else if (type == Irot && !turned)
            {
                int turns = r.U8();
                p.Transform = p.Transform with { QuarterTurns = turns <= 3 ? turns : throw Bad("the rotation is invalid") };
                turned = true;
            }
            else if (type == Imir && p.Transform.MirrorAxis < 0)
            {
                int axis = r.U8();
                p.Transform = p.Transform with { MirrorAxis = axis <= 1 ? axis : throw Bad("the mirror axis is invalid") };
            }
            else if (type == A1op)
            {
                p.OperatingPoint = r.U8();
            }
            else if (type == Lsel)
            {
                p.Layer = r.U16();
            }
        }

        if (p.Width == 0 && !p.UnknownEssential)
        {
            throw Bad("an image has no size (ispe)");
        }

        // The crop applies to the coded picture whatever its place in the list, because the specification's order is crop, turn, mirror.
        if (!clap.IsEmpty)
        {
            p.Transform = Cropped(p.Transform, clap.Span, p.Width, p.Height);
        }

        return p;
    }

    // Clean aperture: width, height and the offset of its centre from the picture's centre, each as a fraction. Only a whole
    // rectangle anchored at the top-left corner is applied; anything else is ignored, as web browsers do.
    private static AvifTransform Cropped(AvifTransform transform, ReadOnlySpan<byte> clap, int width, int height)
    {
        var r = new FieldReader(clap);
        uint widthN = r.U32(), widthD = r.U32(), heightN = r.U32(), heightD = r.U32();
        int leftN = unchecked((int)r.U32());
        uint leftD = r.U32();
        int topN = unchecked((int)r.U32());
        uint topD = r.U32();
        if (widthD == 0 || heightD == 0 || leftD == 0 || topD == 0 || widthN % widthD != 0 || heightN % heightD != 0)
        {
            return transform;
        }

        long cropWidth = widthN / widthD;
        long cropHeight = heightN / heightD;
        if (cropWidth < 1 || cropWidth > width || cropHeight < 1 || cropHeight > height)
        {
            return transform;
        }

        // left = offset + (width - cropWidth) / 2 must be 0, so 2 * offsetN == (cropWidth - width) * offsetD. Both fit a long.
        return 2L * leftN == (cropWidth - width) * leftD && 2L * topN == (cropHeight - height) * topD
            ? transform with { CropWidth = (int)cropWidth, CropHeight = (int)cropHeight }
            : transform;
    }

    private static (int Width, int Height) Displayed(int width, int height, AvifTransform t)
    {
        if (t.CropWidth > 0)
        {
            (width, height) = (t.CropWidth, t.CropHeight);
        }

        return (t.QuarterTurns & 1) != 0 ? (height, width) : (width, height);
    }

    private static (int BitDepth, bool Monochrome) ReadConfig(ReadOnlySpan<byte> config)
    {
        // AV1 codec configuration record: marker and version, profile and level, then tier, high_bitdepth, twelve_bit, monochrome.
        if (config.Length < 4 || config[0] != 0x81)
        {
            throw Bad("the AV1 configuration (av1C) is invalid");
        }

        int bits = config[2];
        int depth = (bits & 0x40) == 0 ? 8 : (bits & 0x20) != 0 ? 12 : 10;
        return (depth, (bits & 0x10) != 0);
    }

    private static void ReadColour(ReadOnlyMemory<byte> body, ref AvifNclx? nclx, ref ReadOnlyMemory<byte> icc)
    {
        var r = new FieldReader(body.Span);
        ReadOnlySpan<byte> kind = r.Bytes(4);
        if (kind.SequenceEqual("nclx"u8))
        {
            nclx ??= new AvifNclx(r.U16(), r.U16(), r.U16(), (r.U8() & 0x80) != 0);
        }
        else if ((kind.SequenceEqual("prof"u8) || kind.SequenceEqual("rICC"u8)) && icc.IsEmpty)
        {
            icc = body[4..];
        }
    }

    // The URN ends at a NUL or at the end of the box. Only that much is read: every item and every tile may name the
    // same property again, so searching a long box for its NUL would repeat the search without bound.
    private static bool IsAlphaUrn(ReadOnlySpan<byte> auxType) =>
        Is(auxType, "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha"u8) || Is(auxType, "urn:mpeg:hevc:2015:auxid:1"u8);

    private static bool Is(ReadOnlySpan<byte> auxType, ReadOnlySpan<byte> urn) =>
        auxType.StartsWith(urn) && (auxType.Length == urn.Length || auxType[urn.Length] == 0);

    private static PixelFormat FormatFor(int depth, bool gray, bool alpha) => (depth > 8, gray, alpha) switch
    {
        (false, false, false) => PixelFormat.Rgb8,
        (false, false, true) => PixelFormat.Rgba8,
        (false, true, false) => PixelFormat.Gray8,
        (false, true, true) => PixelFormat.GrayAlpha8,
        (true, false, false) => PixelFormat.Rgb16,
        (true, false, true) => PixelFormat.Rgba16,
        (true, true, false) => PixelFormat.Gray16,
        (true, true, true) => PixelFormat.GrayAlpha16,
    };

    // ---- The items of a meta box ----

    private readonly record struct Reference(uint Type, uint From, uint[] To);

    private sealed class ItemSet
    {
        private readonly Dictionary<uint, uint> _types = new(ItemIds);
        private readonly Dictionary<uint, AvifLocation> _locations = new(ItemIds);
        private readonly Dictionary<uint, List<(int Index, bool Essential)>> _associations = new(ItemIds);
        private readonly List<(uint Type, ReadOnlyMemory<byte> Body)> _properties = [];
        private readonly Dictionary<(uint Type, uint From), uint[]> _targets = [];

        public List<Reference> References { get; } = [];

        public uint Primary { get; private set; }

        public ReadOnlyMemory<byte> Data { get; private set; }

        public uint TypeOf(uint id) => _types.GetValueOrDefault(id);

        public AvifLocation? LocationOf(uint id) => _locations.GetValueOrDefault(id) ?? throw Bad("an image item has no location (iloc)");

        public List<(int Index, bool Essential)> AssociationsOf(uint id) =>
            _associations.TryGetValue(id, out List<(int, bool)>? list) ? list : [];

        public (uint Type, ReadOnlyMemory<byte> Body) Property(int index) =>
            index <= _properties.Count ? _properties[index - 1] : throw Bad("a property index is out of range");

        public uint[] TargetsOf(ReadOnlySpan<byte> type, uint from) => _targets.GetValueOrDefault((Code(type), from)) ?? [];

        public bool Refers(ReadOnlySpan<byte> type, uint from, uint to) => Array.IndexOf(TargetsOf(type, from), to) >= 0;

        public static ItemSet Read(ReadOnlyMemory<byte> meta)
        {
            var version = new FieldReader(meta.Span);
            if (version.FullBox().Version != 0)
            {
                throw Bad("the meta box version is unknown");
            }

            ReadOnlyMemory<byte>? handler = null, primary = null, locations = null, infos = null, references = null, properties = null, data = null;
            ReadOnlyMemory<byte> rest = meta[4..];
            while (Next(ref rest, out uint type, out ReadOnlyMemory<byte> body))
            {
                if (type == Code("hdlr"u8))
                {
                    Set(ref handler, body);
                }
                else if (type == Code("pitm"u8))
                {
                    Set(ref primary, body);
                }
                else if (type == Code("iloc"u8))
                {
                    Set(ref locations, body);
                }
                else if (type == Code("iinf"u8))
                {
                    Set(ref infos, body);
                }
                else if (type == Code("iref"u8))
                {
                    Set(ref references, body);
                }
                else if (type == Code("iprp"u8))
                {
                    Set(ref properties, body);
                }
                else if (type == Code("idat"u8))
                {
                    Set(ref data, body);
                }
            }

            if (handler is null || primary is null || locations is null || infos is null || properties is null)
            {
                throw Bad("the meta box is incomplete");
            }

            var h = new FieldReader(handler.Value.Span);
            h.Skip(8);
            if (h.U32() != Code("pict"u8))
            {
                throw Bad("the meta box does not describe pictures");
            }

            var items = new ItemSet { Data = data ?? default };
            var p = new FieldReader(primary.Value.Span);
            items.Primary = p.FullBox().Version == 0 ? p.U16() : p.U32();
            items.ReadInfos(infos.Value);
            items.ReadLocations(locations.Value.Span);
            items.ReadPropertyBoxes(properties.Value);
            if (references is { } r)
            {
                items.ReadReferences(r);
            }

            return items;
        }

        private static void Set(ref ReadOnlyMemory<byte>? box, ReadOnlyMemory<byte> body)
        {
            if (box is not null)
            {
                throw Bad("a box appears twice");
            }

            box = body;
        }

        private void ReadInfos(ReadOnlyMemory<byte> infos)
        {
            var r = new FieldReader(infos.Span);
            int countSize = r.FullBox().Version == 0 ? 2 : 4;
            r.UInt(countSize); // The boxes themselves are counted as they are read.
            ReadOnlyMemory<byte> rest = infos[(4 + countSize)..];
            int count = 0;
            while (Next(ref rest, out uint type, out ReadOnlyMemory<byte> body))
            {
                if (type != Code("infe"u8))
                {
                    continue;
                }

                if (++count > MaxItems)
                {
                    throw Bad("too many items");
                }

                var e = new FieldReader(body.Span);
                int version = e.FullBox().Version;
                if (version is not (2 or 3))
                {
                    continue; // Older entries name no item type, so they are never pictures.
                }

                uint id = version == 2 ? e.U16() : e.U32();
                e.Skip(2); // Protection index.
                if (!_types.TryAdd(id, e.U32()))
                {
                    throw Bad("an item ID appears twice");
                }
            }
        }

        private void ReadLocations(ReadOnlySpan<byte> locations)
        {
            var r = new FieldReader(locations);
            int version = r.FullBox().Version;
            if (version > 2)
            {
                throw Bad("the item location box version is unknown");
            }

            int sizes = r.U8();
            int more = r.U8();
            int offsetSize = sizes >> 4, lengthSize = sizes & 15, baseSize = more >> 4, indexSize = version == 0 ? 0 : more & 15;
            if (offsetSize is not (0 or 4 or 8) || lengthSize is not (0 or 4 or 8) || baseSize is not (0 or 4 or 8) || indexSize is not (0 or 4 or 8))
            {
                throw Bad("the item location field sizes are invalid");
            }

            ulong items = version < 2 ? r.U16() : r.U32();
            if (items > MaxItems)
            {
                throw Bad("too many item locations");
            }

            int extents = 0;
            for (ulong i = 0; i < items; i++)
            {
                uint id = version < 2 ? r.U16() : r.U32();
                int method = version == 0 ? 0 : r.U16() & 15;
                bool external = r.U16() != 0;
                ulong origin = r.UInt(baseSize);
                int count = r.U16();
                extents += count;

                // Every extent takes at least this many bytes; without any, one extent per item is all that means something.
                int extentBytes = indexSize + offsetSize + lengthSize;
                if (extents > MaxExtents || (extentBytes == 0 ? count > 1 : count > r.Remaining / extentBytes))
                {
                    throw Bad("too many item extents");
                }

                var list = new AvifExtent[count];
                for (int e = 0; e < count; e++)
                {
                    r.Skip(indexSize);
                    ulong offset = r.UInt(offsetSize);
                    ulong length = r.UInt(lengthSize);
                    if (origin > long.MaxValue || offset > long.MaxValue - origin || length > long.MaxValue)
                    {
                        throw Bad("an item offset is out of range");
                    }

                    list[e] = new AvifExtent((long)(origin + offset), (long)length);
                }

                if (!_locations.TryAdd(id, new AvifLocation(method, external, list)))
                {
                    throw Bad("an item is located twice");
                }
            }
        }

        private void ReadPropertyBoxes(ReadOnlyMemory<byte> iprp)
        {
            ReadOnlyMemory<byte> container = Require(iprp, "ipco"u8);
            while (Next(ref container, out uint type, out ReadOnlyMemory<byte> body))
            {
                if (_properties.Count == MaxProperties)
                {
                    throw Bad("too many properties");
                }

                _properties.Add((type, body));
            }

            int total = 0;
            ReadOnlyMemory<byte> rest = iprp;
            while (Next(ref rest, out uint type, out ReadOnlyMemory<byte> body))
            {
                if (type != Code("ipma"u8))
                {
                    continue;
                }

                var r = new FieldReader(body.Span);
                (int version, int flags) = r.FullBox();
                uint entries = r.U32();
                if (entries > MaxItems)
                {
                    throw Bad("too many property associations");
                }

                for (uint i = 0; i < entries; i++)
                {
                    uint id = version == 0 ? r.U16() : r.U32();
                    int count = r.U8();
                    total += count + 1;
                    if (total > MaxAssociations)
                    {
                        throw Bad("too many property associations");
                    }

                    var list = new List<(int, bool)>(count);
                    for (int a = 0; a < count; a++)
                    {
                        int value = (flags & 1) != 0 ? r.U16() : r.U8();
                        int top = (flags & 1) != 0 ? 0x8000 : 0x80;
                        list.Add((value & (top - 1), (value & top) != 0));
                    }

                    if (!_associations.TryAdd(id, list))
                    {
                        throw Bad("an item's properties are listed twice");
                    }
                }
            }
        }

        private void ReadReferences(ReadOnlyMemory<byte> iref)
        {
            var version = new FieldReader(iref.Span);
            bool large = version.FullBox().Version != 0;
            ReadOnlyMemory<byte> rest = iref[4..];
            int total = 0;
            while (Next(ref rest, out uint type, out ReadOnlyMemory<byte> body))
            {
                var r = new FieldReader(body.Span);
                uint from = large ? r.U32() : r.U16();
                int count = r.U16();
                total += count + 1;
                if (total > MaxReferences || count > r.Remaining / (large ? 4 : 2))
                {
                    throw Bad("too many item references");
                }

                var to = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    to[i] = large ? r.U32() : r.U16();
                }

                References.Add(new Reference(type, from, to));
                _targets.TryAdd((type, from), to);
            }
        }
    }

    // ---- Image sequences ----

    private sealed class Track
    {
        public uint Id;
        public int Width;
        public int Height;
        public ulong Duration;
        public bool DurationKnown;
        public uint Handler;
        public uint[] AuxiliaryOf = [];
        public ReadOnlyMemory<byte> Entry; // The av01 sample entry's child boxes.
        public int CodedWidth;
        public int CodedHeight;
        public ReadOnlyMemory<byte> Media;
        public ReadOnlyMemory<byte> Samples;
        public ReadOnlyMemory<byte> Edits;
    }

    private static AvifFile ReadMovie(ReadOnlyMemory<byte> moov, ItemSet? items, ImageLimits limits)
    {
        var tracks = new List<Track>();
        int seen = 0;
        ReadOnlyMemory<byte> rest = moov;
        while (Next(ref rest, out uint type, out ReadOnlyMemory<byte> body))
        {
            if (type != Code("trak"u8))
            {
                continue;
            }

            if (++seen > MaxTracks)
            {
                throw Bad("too many tracks");
            }

            if (ReadTrack(body) is { } track)
            {
                tracks.Add(track);
            }
        }

        // The colour track is the first AV1 track that is not an auxiliary of another one.
        Track color = tracks.Find(t => t.AuxiliaryOf.Length == 0 && t.Handler != Code("auxv"u8)) ?? throw Bad("there is no AV1 picture track");
        bool alpha = tracks.Exists(t => Array.IndexOf(t.AuxiliaryOf, color.Id) >= 0 && IsAlphaTrack(t));

        limits.CheckFrame(color.CodedWidth, color.CodedHeight);
        limits.CheckFrame(color.Width, color.Height);
        ReadOnlyMemory<byte> config = default, icc = default, clap = default;
        AvifNclx? nclx = null;
        AvifTransform transform = AvifTransform.None;
        bool turned = false;
        ReadOnlyMemory<byte> entry = color.Entry;
        while (Next(ref entry, out uint type, out ReadOnlyMemory<byte> body))
        {
            var r = new FieldReader(body.Span);
            if (type == Av1C && config.IsEmpty)
            {
                config = body;
            }
            else if (type == Colr)
            {
                ReadColour(body, ref nclx, ref icc);
            }
            else if (type == Clap && clap.IsEmpty)
            {
                r.Skip(32);
                clap = body;
            }
            else if (type == Irot && !turned)
            {
                int turns = r.U8();
                transform = transform with { QuarterTurns = turns <= 3 ? turns : throw Bad("the rotation is invalid") };
                turned = true;
            }
            else if (type == Imir && transform.MirrorAxis < 0)
            {
                int axis = r.U8();
                transform = transform with { MirrorAxis = axis <= 1 ? axis : throw Bad("the mirror axis is invalid") };
            }
        }

        if (!clap.IsEmpty)
        {
            transform = Cropped(transform, clap.Span, color.Width, color.Height);
        }

        (int depth, bool gray) = ReadConfig(config.Span);
        TimeSpan[] delays = ReadDelays(color, limits);
        (int width, int height) = Displayed(color.Width, color.Height, transform);

        AvifImage? primary = null, primaryAlpha = null;
        bool premultiplied = false;
        if (items is not null)
        {
            long tilePixels = 0;
            primary = ReadImage(items, items.Primary, limits, ref tilePixels);
            primaryAlpha = ReadAlpha(items, primary, limits, ref tilePixels);
            premultiplied = primaryAlpha is not null && items.Refers("prem"u8, items.Primary, primaryAlpha.ItemId);
        }

        return new AvifFile
        {
            Width = width,
            Height = height,
            Format = FormatFor(depth, gray, alpha),
            Icc = icc.ToArray(),
            FrameCount = delays.Length,
            Delays = delays,
            LoopCount = ReadLoopCount(color),
            Primary = primary,
            Alpha = primaryAlpha,
            Premultiplied = premultiplied,
            ItemData = items?.Data ?? default,
        };
    }

    // Null for a track that is not AV1.
    private static Track? ReadTrack(ReadOnlyMemory<byte> trak)
    {
        ReadOnlyMemory<byte> media = Require(trak, "mdia"u8);
        ReadOnlyMemory<byte>? information = Find(media, Code("minf"u8));
        ReadOnlyMemory<byte>? samples = information is { } minf ? Find(minf, Code("stbl"u8)) : null;
        if (samples is not { } table || Find(table, Code("stsd"u8)) is not { } descriptions)
        {
            return null;
        }

        var d = new FieldReader(descriptions.Span);
        d.FullBox();
        if (d.U32() == 0)
        {
            return null;
        }

        ReadOnlyMemory<byte> entries = descriptions[8..];
        if (!Next(ref entries, out uint codec, out ReadOnlyMemory<byte> entry) || codec != Av01)
        {
            return null;
        }

        // A visual sample entry has 78 bytes of fields, the coded size among them, before its child boxes.
        var e = new FieldReader(entry.Span);
        e.Skip(24);
        var track = new Track { CodedWidth = e.U16(), CodedHeight = e.U16(), Media = media, Samples = table };
        e.Skip(50);
        track.Entry = entry[78..];

        var t = new FieldReader(Require(trak, "tkhd"u8).Span);
        int timeSize = t.FullBox().Version == 1 ? 8 : 4;
        t.Skip(2 * timeSize);
        track.Id = t.U32();
        t.Skip(4);
        track.Duration = t.UInt(timeSize);
        track.DurationKnown = track.Duration != (timeSize == 8 ? ulong.MaxValue : uint.MaxValue);
        t.Skip(52); // Reserved, layer, group, volume and the matrix.
        uint width = t.U32() >> 16; // 16.16 fixed point.
        uint height = t.U32() >> 16;
        (track.Width, track.Height) = ((int)width, (int)height);

        var h = new FieldReader(Require(media, "hdlr"u8).Span);
        h.Skip(8);
        track.Handler = h.U32();

        if (Find(trak, Code("tref"u8)) is { } references && Find(references, Code("auxl"u8)) is { } auxiliary)
        {
            var a = new FieldReader(auxiliary.Span);
            var ids = new uint[Math.Min(auxiliary.Length / 4, MaxTracks)];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = a.U32();
            }

            track.AuxiliaryOf = ids;
        }

        if (Find(trak, Code("edts"u8)) is { } edits)
        {
            track.Edits = Find(edits, Code("elst"u8)) ?? default;
        }

        return track;
    }

    private static bool IsAlphaTrack(Track track)
    {
        if (Find(track.Entry, Code("auxi"u8)) is not { } info)
        {
            return true;
        }

        var r = new FieldReader(info.Span);
        r.FullBox();
        return IsAlphaUrn(r.Rest);
    }

    private static TimeSpan[] ReadDelays(Track track, ImageLimits limits)
    {
        uint frames;
        if (Find(track.Samples, Code("stsz"u8)) is { } sizes)
        {
            var s = new FieldReader(sizes.Span);
            s.FullBox();
            uint each = s.U32();
            frames = s.U32();
            if (each == 0 && frames > s.Remaining / 4)
            {
                throw Bad("the sample size table is cut off");
            }
        }
        else
        {
            var s = new FieldReader(Require(track.Samples, "stz2"u8).Span);
            s.FullBox();
            int bits = (int)(s.U32() & 0xFF);
            frames = s.U32();
            if (bits is not (4 or 8 or 16) || frames > (long)s.Remaining * 8 / bits)
            {
                throw Bad("the sample size table is cut off");
            }
        }

        if (frames == 0)
        {
            throw Bad("the sequence has no frames");
        }

        if (frames > limits.MaxFrames || frames > MaxSequenceFrames)
        {
            throw new ImageLimitException($"Frame count {frames} exceeds the limit of {Math.Min(limits.MaxFrames, MaxSequenceFrames)}.");
        }

        var m = new FieldReader(Require(track.Media, "mdhd"u8).Span);
        int timeSize = m.FullBox().Version == 1 ? 8 : 4;
        m.Skip(2 * timeSize);
        uint timescale = m.U32();

        var t = new FieldReader(Require(track.Samples, "stts"u8).Span);
        t.FullBox();
        uint runs = t.U32();
        if (runs > t.Remaining / 8)
        {
            throw Bad("the sample time table is cut off");
        }

        var delays = new TimeSpan[frames];
        int done = 0;
        for (uint i = 0; i < runs && done < delays.Length; i++)
        {
            uint count = t.U32();
            uint duration = t.U32();
            TimeSpan delay = timescale == 0 ? default : TimeSpan.FromTicks((long)(((ulong)duration * TimeSpan.TicksPerSecond) + (timescale / 2)) / timescale);
            int n = (int)Math.Min(count, (uint)(delays.Length - done));
            delays.AsSpan(done, n).Fill(delay);
            done += n;
        }

        return done == delays.Length ? delays : throw Bad("the sample time table is too short");
    }

    // An edit list marked as repeating plays the track for its whole duration, one segment at a time.
    private static int ReadLoopCount(Track track)
    {
        if (track.Edits.IsEmpty)
        {
            return 1;
        }

        var r = new FieldReader(track.Edits.Span);
        (int version, int flags) = r.FullBox();
        if ((flags & 1) == 0 || r.U32() == 0)
        {
            return 1;
        }

        ulong segment = r.UInt(version == 1 ? 8 : 4);
        if (!track.DurationKnown)
        {
            return 0; // For ever.
        }

        if (segment == 0)
        {
            return 1;
        }

        ulong plays = (track.Duration / segment) + (track.Duration % segment == 0 ? 0UL : 1UL);
        return (int)Math.Clamp(plays, 1, int.MaxValue);
    }
}
