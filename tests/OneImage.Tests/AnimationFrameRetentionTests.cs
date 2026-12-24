using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;

namespace OneImage.Tests;

/// <summary>
/// An animation of a few KB can declare hundreds of full canvases. Frames that have been read must not all stay decoded.
/// Each file here has 100 frames of 1000 x 1000 pixels: 400 MB if every one were kept.
/// </summary>
[Collection(MemoryMeasurement.Name)]
public sealed class AnimationFrameRetentionTests
{
    private const long Bound = 220L << 20;

    private static string Hash(Image image, int frame) =>
        Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes<Rgba32>(image.Frames[frame].ToArray<Rgba32>())));

    [Theory]
    [InlineData("png", "apng-100-frames.png")]
    [InlineData("webp", "anim-100-frames.webp")]
    public void FramesAlreadyReadAreLetGo(string folder, string file)
    {
        TileCounts.Isolate();
        long baseline = LiveHeap.Total(collect: true);
        Image image = Image.Load(Path.Combine(AppContext.BaseDirectory, "testdata", folder, file));
        Assert.Equal(100, image.FrameCount);

        // The first read of a frame decodes straight into the caller's buffer; the second keeps the frame as tiles.
        var first = new string[image.FrameCount];
        for (int i = 0; i < first.Length; i++)
        {
            first[i] = Hash(image, i);
        }

        for (int i = 0; i < first.Length; i++)
        {
            Assert.Equal(first[i], Hash(image, i));
        }

        TileCounts.Settle();
        long held = LiveHeap.Total(collect: true) - baseline;
        Assert.True(held < Bound, $"{held >> 20} MB held after reading every frame");

        // Frames that were let go decode again, to the same pixels, in any order.
        foreach (int i in new[] { 0, 99, 1, 50 })
        {
            Assert.Equal(first[i], Hash(image, i));
        }

        GC.KeepAlive(image);
    }

    [Theory]
    [InlineData("png", "apng-100-frames.png")]
    [InlineData("webp", "anim-100-frames.webp")]
    public void SavingAResizedAnimationLetsDecodedFramesGo(string folder, string file)
    {
        TileCounts.Isolate();
        long baseline = LiveHeap.Total(collect: true);
        Image image = Image.Load(Path.Combine(AppContext.BaseDirectory, "testdata", folder, file)).Resize(width: 100);
        using var output = new MemoryStream();
        image.Save(output, GifFormat.Instance);
        TileCounts.Isolate();
        long held = LiveHeap.Total(collect: true) - baseline;
        Assert.True(held < Bound, $"{held >> 20} MB held after saving");
        Assert.Equal(100, Image.Identify(output.ToArray()).Frames.Count);
        GC.KeepAlive(image);
    }

    // Animation frames build on earlier ones, so a reader that goes back must not replay from the start for every frame.
    [Fact]
    public void GoingBackDecodesTheEarlierFramesOnceAlongTheWay()
    {
        const int Frames = 200;
        const int Size = 512; // 1 MB per frame: 128 are kept in one pass, all of them once frames are read again
        byte[] file = new byte[21 + (Frames * (4 + (Size * Size * 4)))];
        "RAW1"u8.CopyTo(file);
        file[4] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(5), Size);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(9), Size);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(13), Frames);
        var format = new RawFormat();
        var options = new LoadOptions { Configuration = format.Configuration(), Limits = new ImageLimits { MaxExpansionRatio = 0.5 } };
        Image image = Image.Load(file, options);
        var pixels = new Rgba32[Size * Size];
        void Read(int frame) => image.Frames[frame].CopyPixelsTo(pixels.AsSpan(), new ImageRect(0, 0, Size, Size));

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < Frames; i++)
            {
                Read(i);
            }
        }

        // Frame 50 was let go: it and the 50 before it are decoded, and reading them afterwards costs nothing.
        int calls = format.DecodeCalls;
        Read(50);
        Assert.Equal(calls + 51, format.DecodeCalls);
        for (int i = 49; i >= 0; i--)
        {
            Read(i);
        }

        Assert.Equal(calls + 51, format.DecodeCalls);
        GC.KeepAlive(image);
    }
}
