using System.Buffers.Binary;
using System.Text;
using OneImage.Codecs.Avif;

namespace OneImage.Tests.Avif;

public sealed class AvifTests
{
    private static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", "avif", name + ".avif");

    private static byte[] Bytes(string name) => File.ReadAllBytes(PathOf(name));

    // The sizes are those a web browser reports as naturalWidth and naturalHeight for the same files.
    public static TheoryData<string, int, int, string> Files => new()
    {
        { "still-420", 37, 23, "Rgb8" },
        { "still-422", 37, 23, "Rgb8" },
        { "still-444", 37, 23, "Rgb8" },
        { "still-400", 37, 23, "Gray8" },
        { "still-10bit", 38, 24, "Rgb16" },
        { "still-12bit", 38, 24, "Rgb16" },
        { "still-gray-10bit", 38, 24, "Gray16" },
        { "alpha", 40, 26, "Rgba8" },
        { "alpha-gray", 40, 26, "Rgba8" },
        { "icc", 32, 20, "Rgb8" },
        { "exif-orientation-as-irot", 32, 48, "Rgb8" },
        { "exif-orientation-only", 48, 32, "Rgb8" },
        { "irot90", 32, 48, "Rgb8" },
        { "irot180", 48, 32, "Rgb8" },
        { "irot270", 32, 48, "Rgb8" },
        { "imir-vertical-axis", 48, 32, "Rgb8" },
        { "imir-horizontal-axis", 48, 32, "Rgb8" },
        { "irot90-imir", 32, 48, "Rgb8" },
        { "clap", 48, 32, "Rgb8" }, // Not anchored at the top-left corner: ignored.
        { "clap-offset", 24, 16, "Rgb8" },
        { "clap-irot-imir", 32, 48, "Rgb8" },
        { "irot-then-clap", 32, 48, "Rgb8" },
        { "mif1-major", 48, 32, "Rgb8" },
        { "miaf-major", 48, 32, "Rgb8" },
        { "grid-2x2", 120, 100, "Rgb8" },
        { "grid-1x3", 190, 64, "Rgb8" },
        { "grid-rotated", 64, 128, "Rgb8" },
        { "grid-clap", 128, 128, "Rgb8" },
        { "grid-alpha", 64, 128, "Rgba8" },
        { "grid-tile-alpha", 128, 64, "Rgba8" },
        { "sequence", 36, 22, "Rgb8" },
        { "sequence-rotated", 22, 36, "Rgb8" },
        { "sequence-clap", 36, 22, "Rgb8" },
        { "sequence-alpha", 36, 22, "Rgba8" },
    };

    private static string Describe(ImageInfo info) =>
        $"{info.Format.Name} {info.Width}x{info.Height} {info.Frames[0].Format} frames={info.Frames.Count} loop={info.LoopCount} "
        + $"delays={string.Join(',', info.Frames.Select(f => f.Delay.TotalMilliseconds))} icc={Convert.ToHexString(info.Metadata.IccProfile.Span)}";

    [Theory]
    [MemberData(nameof(Files))]
    public void IdentifyReportsTheDisplayedSize(string name, int width, int height, string format)
    {
        ImageInfo info = Image.Identify(PathOf(name));

        Assert.Equal("avif", info.Format.Name);
        Assert.Equal((width, height), (info.Width, info.Height));
        Assert.Equal((PixelFormat)typeof(PixelFormat).GetProperty(format)!.GetValue(null)!, info.Frames[0].Format);
        Assert.Equal(1, info.Metadata.Orientation);
        Assert.All(info.Frames, f => Assert.Equal((width, height), (f.Width, f.Height)));
    }

    [Fact]
    public async Task EverySourceGivesTheSameAnswer()
    {
        byte[] data = Bytes("sequence");
        string expected = Describe(Image.Identify(data));

        using var seekable = new MemoryStream(data);
        Assert.Equal(expected, Describe(Image.Identify(seekable)));
        Assert.Equal(0, seekable.Position);
        using var shortReads = new ShortReadStream(data, seed: 1, maxChunk: 5);
        Assert.Equal(expected, Describe(Image.Identify(shortReads)));
        Assert.Equal(expected, Describe(Image.Identify(PathOf("sequence"))));
        Assert.Equal(expected, Describe(await Image.IdentifyAsync(PathOf("sequence"))));
        Assert.Equal(expected, Describe(await Image.IdentifyAsync(new MemoryStream(data))));
        Assert.True(Image.TryIdentify(data, out ImageInfo? fromMemory));
        Assert.True(Image.TryIdentify(PathOf("sequence"), out ImageInfo? fromPath));
        Assert.Equal(expected, Describe(fromMemory));
        Assert.Equal(expected, Describe(fromPath));
    }

    [Fact]
    public void SequencesReportFramesDelaysAndLoopCount()
    {
        ImageInfo info = Image.Identify(PathOf("sequence"));

        Assert.Equal([100, 200, 300], info.Frames.Select(f => f.Delay.TotalMilliseconds));
        Assert.Equal(0, info.LoopCount);
        Assert.Equal(1, Image.Identify(PathOf("still-420")).LoopCount + 1);
    }

    [Fact]
    public void TheIccProfileIsReported()
    {
        ReadOnlyMemory<byte> icc = Image.Identify(PathOf("icc")).Metadata.IccProfile;

        Assert.Equal((uint)icc.Length, BinaryPrimitives.ReadUInt32BigEndian(icc.Span));
        Assert.True(icc.Span.Slice(36, 4).SequenceEqual("acsp"u8));
        Assert.True(Image.Identify(PathOf("still-420")).Metadata.IccProfile.IsEmpty);
    }

    [Theory]
    [InlineData("still-420")]
    [InlineData("alpha")]
    [InlineData("grid-2x2")]
    [InlineData("sequence")]
    public async Task LoadingForPixelsFailsAtLoad(string name)
    {
        byte[] data = Bytes(name);

        ImageFormatException error = Assert.Throws<ImageFormatException>(() => Image.Load(data));
        Assert.Contains("can't be decoded", error.Message);
        Assert.Throws<ImageFormatException>(() => Image.Load(PathOf(name)));
        Assert.Throws<ImageFormatException>(() => Image.Load(new MemoryStream(data)));
        await Assert.ThrowsAsync<ImageFormatException>(() => Image.LoadAsync(PathOf(name)));
        Assert.False(Image.TryLoad(data, out _));
        Assert.False(Image.TryLoad(PathOf(name), out _));

        // Damage and limits do not change the answer: nothing past the signature is read.
        Assert.Contains("can't be decoded", Assert.Throws<ImageFormatException>(() => Image.Load(data.AsMemory(0, 40))).Message);
        var tiny = new LoadOptions { Limits = new ImageLimits { MaxDimension = 1 } };
        Assert.Contains("can't be decoded", Assert.Throws<ImageFormatException>(() => Image.Load(data, tiny)).Message);
    }

    [Fact]
    public void AvifIsNeitherADecoderNorAnEncoder()
    {
        Assert.Same(AvifFormat.Instance, ImageConfiguration.Default.FindByName("avif"));
        Assert.Same(AvifFormat.Instance, ImageConfiguration.Default.FindByExtension("x.avif"));
        Assert.Null(AvifFormat.Instance.Decoder);
        Assert.Null(AvifFormat.Instance.Encoder);
        using var canvas = new Canvas(4, 4, PixelFormat.Rgb8);
        Assert.Throws<ImageOperationException>(() => canvas.Snapshot().Save(new MemoryStream(), AvifFormat.Instance));
    }

    [Fact]
    public void AnotherAvifFormatWinsEvenWhenRegisteredLater()
    {
        var other = new OtherAvif();
        ImageConfiguration configuration = new ImageConfiguration().Add(AvifFormat.Instance).Add(other);

        Assert.Same(other, configuration.Detect(Bytes("still-420")));
        Assert.Same(other, configuration.FindByName("avif"));
        Assert.Same(other, configuration.FindByExtension(".avif"));
    }

    [Theory]
    [InlineData("heic", "mif1,heic")]
    [InlineData("heix", "mif1,heix")]
    [InlineData("mif1", "mif1,heic,miaf")]
    [InlineData("isom", "isom,mp41")]
    public void OtherBrandsAreNotAvif(string major, string compatible)
    {
        byte[] file = [.. Box("ftyp", Ascii(major), new byte[4], Ascii(compatible.Replace(",", string.Empty, StringComparison.Ordinal))), .. Bytes("still-420").AsSpan(32)];

        Assert.False(AvifFormat.Instance.Matches(file));
        Assert.False(Image.TryIdentify(file, out _));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void TheDescriptionAloneIsEnough(string name, int width, int height, string format)
    {
        byte[] data = Bytes(name);
        string expected = Describe(Image.Identify(data));
        _ = (width, height, format);

        // A sequence is complete with its moov box, anything else with its meta box.
        int end = TopLevel(data).Single(b => b.Type == (name.StartsWith("sequence", StringComparison.Ordinal) ? "moov" : "meta")).End;
        Assert.True(end < data.Length);
        for (int length = 0; length <= data.Length; length++)
        {
            if (length >= end)
            {
                Assert.Equal(expected, Describe(Image.Identify(data.AsMemory(0, length))));
            }
            else
            {
                Assert.Throws<ImageFormatException>(() => Image.Identify(data.AsMemory(0, length)));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void DamagedFilesGiveOnlyTypedErrors(string name, int width, int height, string format)
    {
        byte[] original = Bytes(name);
        _ = (width, height, format);
        var options = new LoadOptions { Limits = new ImageLimits { MaxPixelsPerFrame = 1 << 20, MaxFrames = 16 } };
        byte[] data = (byte[])original.Clone();
        for (int at = 0; at < data.Length; at++)
        {
            foreach (byte value in (ReadOnlySpan<byte>)[0, 1, 0x7F, 0x80, 0xFF, (byte)(original[at] + 1)])
            {
                data[at] = value;
                try
                {
                    ImageInfo info = Image.Identify(data, options);
                    ReadAll((AvifFile)info.DecoderState!, data);
                }
                catch (ImageException)
                {
                }
            }

            data[at] = original[at];
        }
    }

    private static void ReadAll(AvifFile file, byte[] data)
    {
        using var source = new MemoryStream(data);
        foreach (AvifImage? image in (AvifImage?[])[file.Primary, file.Alpha])
        {
            if (image?.Tiles is { } tiles)
            {
                if (image.Location is not null)
                {
                    file.ReadGrid(source, image);
                }

                foreach (AvifImage tile in tiles)
                {
                    file.ReadData(source, tile);
                }
            }
            else if (image is not null)
            {
                file.ReadData(source, image);
            }
        }
    }

    [Fact]
    public void TheCodedDataCanBeGathered()
    {
        byte[] data = Bytes("alpha");
        var file = (AvifFile)Image.Identify(data).DecoderState!;
        using var source = new MemoryStream(data);

        byte[] color = file.ReadData(source, file.Primary!);
        byte[] alpha = file.ReadData(source, file.Alpha!);
        Assert.True(data.AsSpan().IndexOf(color) > 0);
        Assert.True(data.AsSpan().IndexOf(alpha) > 0);
        Assert.False(file.Primary!.Monochrome);
        Assert.True(file.Alpha!.Monochrome);
        Assert.Equal(0x81, file.Primary.Av1Config.Span[0]);
        Assert.NotNull(file.Primary.Nclx);
        Assert.False(file.Premultiplied);

        using var cut = new MemoryStream(data, 0, data.Length - 1);
        Assert.Throws<ImageFormatException>(() =>
        {
            file.ReadData(cut, file.Primary);
            file.ReadData(cut, file.Alpha);
        });
    }

    [Theory]
    [InlineData("grid-2x2", 2, 2, 120, 100, false)]
    [InlineData("grid-1x3", 1, 3, 190, 64, false)]
    [InlineData("grid-alpha", 2, 1, 64, 128, true)]
    [InlineData("grid-tile-alpha", 1, 2, 128, 64, true)]
    public void GridsListTheirTiles(string name, int rows, int columns, int width, int height, bool alpha)
    {
        byte[] data = Bytes(name);
        var file = (AvifFile)Image.Identify(data).DecoderState!;
        using var source = new MemoryStream(data);

        Assert.Equal((rows, columns, width, height), file.ReadGrid(source, file.Primary!));
        Assert.Equal(rows * columns, file.Primary!.Tiles!.Length);
        Assert.All(file.Primary.Tiles, t => Assert.Equal((64, 64), (t.Width, t.Height)));
        Assert.All(file.Primary.Tiles, t => Assert.NotEmpty(file.ReadData(source, t)));
        Assert.Equal(alpha, file.Alpha is not null);
        if (alpha)
        {
            Assert.All(file.Alpha!.Tiles!, t => Assert.NotEmpty(file.ReadData(source, t)));
        }
    }

    [Fact]
    public void LimitsApplyToTheReportedAndTheCodedSize()
    {
        static void Refused(string name, ImageLimits limits)
        {
            Assert.Throws<ImageLimitException>(() => Image.Identify(PathOf(name), new LoadOptions { Limits = limits }));
            Assert.False(Image.TryIdentify(PathOf(name), out _, new LoadOptions { Limits = limits }));
        }

        Refused("still-420", new ImageLimits { MaxDimension = 36 });
        Refused("still-420", new ImageLimits { MaxPixelsPerFrame = (37 * 23) - 1 });
        Refused("clap-offset", new ImageLimits { MaxDimension = 47 }); // 24x16 cropped out of 48x32.
        Refused("grid-2x2", new ImageLimits { MaxTotalPixels = (4 * 64 * 64) - 1 });
        Refused("sequence", new ImageLimits { MaxFrames = 2 });
        Refused("sequence", new ImageLimits { MaxTotalPixels = (3 * 36 * 22) - 1 });
        Refused("icc", new ImageLimits { MaxMetadataBytes = 100 });
    }

    [Fact]
    public void AHugeDeclaredSizeIsRefused()
    {
        Assert.Throws<ImageLimitException>(() => Image.Identify(Still(width: 100_000, height: 100_000)));
        Assert.Throws<ImageLimitException>(() => Image.Identify(Still(width: int.MaxValue, height: int.MaxValue)));
        Assert.Throws<ImageLimitException>(() => Image.Identify(Still(width: int.MaxValue, height: int.MaxValue), new LoadOptions { Limits = ImageLimits.Unrestricted }));
        Assert.Throws<ImageFormatException>(() => Image.Identify(Still(width: uint.MaxValue, height: 1)));
        Assert.Throws<ImageFormatException>(() => Image.Identify(Still(width: 0, height: 1)));
    }

    [Fact]
    public void TheBuiltFileIsValid()
    {
        ImageInfo info = Image.Identify(Still());
        Assert.Equal((8, 6), (info.Width, info.Height));
        var file = (AvifFile)info.DecoderState!;
        Assert.Equal([1, 2, 3, 4], file.ReadData(new MemoryStream(Still()), file.Primary!));
    }

    public static TheoryData<string> Damage =>
    [
        "box smaller than its header", "box larger than its parent", "64-bit box size", "meta to end of file", "too many top-level boxes",
        "no hdlr", "wrong handler", "no pitm", "no iloc", "no iinf", "no iprp", "two iloc", "primary not listed", "primary not av01",
        "item listed twice", "item located twice", "item without location", "iloc item count", "iloc extent count", "iloc field size",
        "iloc offset overflow", "too many extents of no bytes", "property index out of range", "too many properties", "ipma entry count",
        "iref count", "no av1C", "bad av1C", "no ispe", "short ispe", "unknown essential property", "clap not essential",
        "short clap", "bad rotation", "bad mirror", "grid without tiles", "grid of itself", "missing grid tile",
    ];

    [Theory]
    [MemberData(nameof(Damage))]
    public void EachKindOfDamageIsATypedError(string kind)
    {
        byte[] ispe = Full("ispe", 0, 0, U32(8), U32(6));
        byte[] av1c = Box("av1C", [0x81, 0, 0, 0]);
        byte[] file = kind switch
        {
            "box smaller than its header" => Still(extraMeta: [.. U32(4), .. Ascii("free")]),
            "box larger than its parent" => Still(extraMeta: [.. U32(1000), .. Ascii("free")]),
            "64-bit box size" => Still(extraMeta: [.. U32(1), .. Ascii("free"), .. U32(uint.MaxValue), .. U32(uint.MaxValue)]),
            "meta to end of file" => Patch(Still(), "meta", -4, U32(0)),
            "too many top-level boxes" => [.. Brands(), .. Enumerable.Repeat(Box("free"), 5000).SelectMany(b => b)],
            "no hdlr" => Patch(Still(), "hdlr", 0, Ascii("free")),
            "wrong handler" => Patch(Still(), "pict", 0, Ascii("vide")),
            "no pitm" => Patch(Still(), "pitm", 0, Ascii("free")),
            "no iloc" => Patch(Still(), "iloc", 0, Ascii("free")),
            "no iinf" => Patch(Still(), "iinf", 0, Ascii("free")),
            "no iprp" => Patch(Still(), "iprp", 0, Ascii("free")),
            "two iloc" => Still(extraMeta: Full("iloc", 0, 0, [0x44, 0], U16(0))),
            "primary not listed" => Still(primary: 9),
            "primary not av01" => Patch(Still(), "av01", 0, Ascii("hvc1")),
            "item listed twice" => Still(entries: [Infe(1, "av01"), Infe(1, "av01")]),
            "item located twice" => Still(locations: [Location(1), Location(1)]),
            "item without location" => Still(locations: []),
            "iloc item count" => Still(iloc: Full("iloc", 2, 0, [0x44, 0], U32(uint.MaxValue))),
            "iloc extent count" => Still(iloc: Full("iloc", 0, 0, [0x44, 0], U16(1), U16(1), U16(0), U16(ushort.MaxValue))),
            "iloc field size" => Still(iloc: Full("iloc", 0, 0, [0x33, 0], U16(0))),
            "iloc offset overflow" => Still(iloc: Full("iloc", 0, 0, [0x88, 0x80], U16(1), U16(1), U16(0), U64(ulong.MaxValue >> 1), U16(1), U64(2), U64(1))),
            "too many extents of no bytes" => Still(iloc: Full("iloc", 0, 0, [0x00, 0], U16(1), U16(1), U16(0), U16(2))),
            "property index out of range" => Still(associations: [3]),
            "too many properties" => Still(properties: [ispe, av1c, .. Enumerable.Repeat(Box("free"), 0x8000)]),
            "ipma entry count" => Still(ipma: Full("ipma", 0, 0, U32(uint.MaxValue))),
            "iref count" => Still(extraMeta: Full("iref", 0, 0, Box("dimg", U16(1), U16(ushort.MaxValue)))),
            "no av1C" => Still(properties: [ispe], associations: [1]),
            "bad av1C" => Still(properties: [ispe, Box("av1C", [1, 0, 0, 0])]),
            "no ispe" => Still(properties: [av1c], associations: [1]),
            "short ispe" => Still(properties: [Full("ispe", 0, 0, U32(8)), av1c]),
            "unknown essential property" => Still(properties: [ispe, av1c, Box("zzzz")], associations: [1, 2, 0x83]),
            "clap not essential" => Still(properties: [ispe, av1c, Box("clap", new byte[32])], associations: [1, 2, 3]),
            "short clap" => Still(properties: [ispe, av1c, Box("clap", new byte[31])], associations: [1, 2, 0x83]),
            "bad rotation" => Still(properties: [ispe, av1c, Box("irot", [4])], associations: [1, 2, 0x83]),
            "bad mirror" => Still(properties: [ispe, av1c, Box("imir", [2])], associations: [1, 2, 0x83]),
            "grid without tiles" => Still(entries: [Infe(1, "grid")]),
            "grid of itself" => Still(entries: [Infe(1, "grid")], extraMeta: Full("iref", 0, 0, Box("dimg", U16(1), U16(1), U16(1)))),
            "missing grid tile" => Still(entries: [Infe(1, "grid")], extraMeta: Full("iref", 0, 0, Box("dimg", U16(1), U16(1), U16(7)))),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        Assert.Throws<ImageFormatException>(() => Image.Identify(file));
        Assert.False(Image.TryIdentify(file, out _));
    }

    [Fact]
    public void OversizedDescriptionsAreRefusedBeforeAllocation()
    {
        byte[] file = [.. Brands(), .. U32(AvifParser.MaxDescriptionBytes + 9), .. Ascii("meta"), .. new byte[AvifParser.MaxDescriptionBytes + 1]];

        Assert.Throws<ImageLimitException>(() => Image.Identify(file));
    }

    [Theory]
    [InlineData("stsz", 8, 0u)] // Sample count 0: no frames.
    [InlineData("stsz", 8, uint.MaxValue)] // A table that is not there.
    [InlineData("stts", 4, uint.MaxValue)]
    [InlineData("stts", 4, 1u)] // Times for too few samples.
    [InlineData("stsd", 4, 0u)]
    [InlineData("trak", -4, 4u)]
    public void DamagedSampleTablesAreTypedErrors(string box, int offset, uint value)
    {
        byte[] file = Patch(Bytes("sequence"), box, offset + (box == "trak" ? 0 : 4), U32(value));
        Assert.Throws<ImageFormatException>(() => Image.Identify(file));
    }

    [Fact]
    public void AHugeFrameCountIsRefused()
    {
        // A fixed sample size needs no table, so only the limit stands between the count and the allocation.
        byte[] file = Patch(Patch(Bytes("sequence"), "stsz", 8, U32(1)), "stsz", 12, U32(uint.MaxValue));

        Assert.Throws<ImageLimitException>(() => Image.Identify(file));
        Assert.Throws<ImageLimitException>(() => Image.Identify(file, new LoadOptions { Limits = ImageLimits.Unrestricted }));
    }

    [Theory]
    [InlineData(100UL, 1UL)] // Beyond the file.
    [InlineData(0UL, 1UL << 40)]
    public void ItemDataOutsideTheFileIsATypedError(ulong offset, ulong length)
    {
        byte[] data = Still(iloc: Full("iloc", 0, 0, [0x88, 0], U16(1), U16(1), U16(0), U16(1), U64(1000 + offset), U64(length)));
        var file = (AvifFile)Image.Identify(data).DecoderState!;

        Assert.Throws<ImageFormatException>(() => file.ReadData(new MemoryStream(data), file.Primary!));
    }

    [Fact]
    public void OverlappingExtentsCannotAmplify()
    {
        byte[] extent = [.. U32(0), .. U32(64)];
        byte[] data = Still(iloc: Full("iloc", 0, 0, [0x44, 0], U16(1), U16(1), U16(0), U16(1000), [.. Enumerable.Repeat(extent, 1000).SelectMany(e => e)]));
        var file = (AvifFile)Image.Identify(data).DecoderState!;

        Assert.Throws<ImageFormatException>(() => file.ReadData(new MemoryStream(data), file.Primary!));
    }

    [Fact]
    public void ItemIdsChosenToCollideAreSpreadOverTheTable()
    {
        // As plain numbers all of these fall in one bucket of a table with 75431 buckets.
        var buckets = new HashSet<uint>();
        for (uint k = 1; k <= 1000; k++)
        {
            buckets.Add((uint)AvifParser.ItemIds.GetHashCode(k * 75431) % 75431);
        }

        Assert.InRange(buckets.Count, 900, 1000);
    }

    [Fact]
    public void ATileListedManyTimesDoesNotRereadItsLongProperties()
    {
        // 4000 tiles, each naming a 1 MB auxiliary type with no NUL 253 times: a search of the whole box each time
        // would read a terabyte.
        const int Tiles = 4000;
        byte[] associations = [1, 2, .. Enumerable.Repeat((byte)3, 253)];
        byte[] file = Still(
            entries: [Infe(1, "grid"), Infe(2, "av01")],
            locations: [Location(1), Location(2)],
            properties: [Full("ispe", 0, 0, U32(8), U32(6)), Box("av1C", [0x81, 0, 0, 0]), Full("auxC", 0, 0, Enumerable.Repeat((byte)'u', 1 << 20).ToArray())],
            ipma: Full("ipma", 0, 0, U32(2), U16(1), [1, 1], U16(2), [(byte)associations.Length], associations),
            extraMeta: Full("iref", 0, 0, Box("dimg", [U16(1), U16(Tiles), .. Enumerable.Repeat(U16(2), Tiles)])));

        var parsed = (AvifFile)Image.Identify(file).DecoderState!;

        Assert.Equal(Tiles, parsed.Primary!.Tiles!.Length);
    }

    // ---- A minimal file built box by box ----

    private static byte[] Still(
        uint width = 8,
        uint height = 6,
        ushort primary = 1,
        byte[][]? entries = null,
        byte[][]? locations = null,
        byte[]? iloc = null,
        byte[][]? properties = null,
        byte[]? associations = null,
        byte[]? ipma = null,
        byte[]? extraMeta = null)
    {
        properties ??= [Full("ispe", 0, 0, U32(width), U32(height)), Box("av1C", [0x81, 0, 0, 0])];
        associations ??= [1, 2];
        entries ??= [Infe(1, "av01")];
        locations ??= [Location(1)];
        byte[] Meta(uint data)
        {
            byte[][] placed = [.. locations.Select(l => (byte[])[.. l[..^8], .. U32(data), .. l[^4..]])];
            return Full(
                "meta", 0, 0,
                Full("hdlr", 0, 0, U32(0), Ascii("pict"), new byte[13]),
                Full("pitm", 0, 0, U16(primary)),
                iloc ?? Full("iloc", 0, 0, [[0x44, 0], U16((ushort)placed.Length), .. placed]),
                Full("iinf", 0, 0, [U16((ushort)entries.Length), .. entries]),
                Box("iprp", Box("ipco", properties), ipma ?? Full("ipma", 0, 0, U32(1), U16(1), [(byte)associations.Length], associations)),
                extraMeta ?? []);
        }

        byte[] brands = Brands();
        return [.. brands, .. Meta((uint)(brands.Length + Meta(0).Length + 8)), .. Box("mdat", [1, 2, 3, 4])];
    }

    private static byte[] Brands() => Box("ftyp", Ascii("avif"), U32(0), Ascii("mif1avif"));

    private static byte[] Infe(ushort id, string type) => Full("infe", 2, 0, U16(id), U16(0), Ascii(type), [0]);

    // Item, data reference, one extent: offset (filled in by Still) and length.
    private static byte[] Location(ushort id) => [.. U16(id), .. U16(0), .. U16(1), .. U32(0), .. U32(4)];

    private static byte[] Box(string type, params byte[][] parts)
    {
        byte[] body = [.. parts.SelectMany(p => p)];
        return [.. U32((uint)(body.Length + 8)), .. Ascii(type), .. body];
    }

    private static byte[] Full(string type, byte version, int flags, params byte[][] parts) =>
        Box(type, [U32(((uint)version << 24) | (uint)flags), .. parts]);

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] U16(ushort v) => [(byte)(v >> 8), (byte)v];

    private static byte[] U32(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

    private static byte[] U64(ulong v) => [.. U32((uint)(v >> 32)), .. U32((uint)v)];

    // Overwrites bytes at an offset from the first occurrence of a four-character code.
    private static byte[] Patch(byte[] file, string code, int offset, byte[] value)
    {
        byte[] copy = (byte[])file.Clone();
        int at = copy.AsSpan().IndexOf(Ascii(code));
        Assert.True(at >= 0);
        value.CopyTo(copy, at + offset);
        return copy;
    }

    private static IEnumerable<(string Type, int End)> TopLevel(byte[] data)
    {
        for (int at = 0; at < data.Length;)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
            yield return (Encoding.ASCII.GetString(data, at + 4, 4), at + size);
            at += size;
        }
    }

    private sealed class OtherAvif : IImageFormat
    {
        public string Name => "avif";

        public IReadOnlyList<string> Extensions => [".avif"];

        public string MimeType => "image/avif";

        public int HeaderLength => 32;

        public IImageDecoder? Decoder => null;

        public IImageEncoder? Encoder => null;

        public bool Matches(ReadOnlySpan<byte> header) => AvifFormat.Instance.Matches(header);
    }
}
