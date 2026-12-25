using OneImage.Drawing;

namespace OneImage.Tests;

/// <summary>Work that runs beside the caller's thread reports cancellation and damage with the same exceptions as work on it.</summary>
public class ParallelDecodeErrorTests
{
    private static readonly Lazy<byte[]> Lossless = new(() =>
    {
        var pixels = new Rgba32[1200 * 900];
        var random = new Random(1);
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = new Rgba32((byte)(i % 251), (byte)(i / 1200), (byte)random.Next(64), 255);
        }

        var stream = new MemoryStream();
        Image.FromPixels<Rgba32>(pixels, 1200, 900).Save(stream, WebPFormat.Instance, new SaveOptions { EncoderOptions = new WebPEncoderOptions { Lossless = true } });
        return stream.ToArray();
    });

    // The first part of the file, with the two lengths in its header rewritten to match.
    private static byte[] CutShort(int parts, int of)
    {
        byte[] file = Lossless.Value[..((Lossless.Value.Length / of * parts) & ~1)];
        Assert.Equal("VP8L"u8.ToArray(), file[12..16]);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), file.Length - 20);
        return file;
    }

    [Fact]
    public void CancellingALosslessWebPDecodeThrowsOnlyCancellation()
    {
        var random = new Random(7);
        for (int n = 0; n < 150; n++)
        {
            using var cancel = new CancellationTokenSource();
            cancel.CancelAfter(TimeSpan.FromMicroseconds(random.Next(100, 30_000)));
            try
            {
                Image.Load(Lossless.Value).ToArray<Rgba32>(cancellationToken: cancel.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public void ADamagedLosslessWebPThrowsTheDocumentedExceptions()
    {
        var random = new Random(3);
        for (int n = 0; n < 150; n++)
        {
            byte[] file = [.. Lossless.Value];
            for (int i = 0; i < 4; i++)
            {
                file[random.Next(file.Length / 4, file.Length)] ^= (byte)(1 + random.Next(255));
            }

            try
            {
                Image.Load(file).ToArray<Rgba32>();
            }
            catch (ImageException)
            {
            }
        }

        // Data that ends early is found while the second thread is at work.
        Image cut = Image.Load(CutShort(3, 4));
        Assert.ThrowsAny<ImageException>(() => cut.ToArray<Rgba32>());
    }

    [Fact]
    public void AFillOrClipThatReadsADamagedImageThrowsItsOwnError()
    {
        Image cut = Image.Load(CutShort(1, 2)); // the headers are whole, so the damage shows when the pixels are read
        using var canvas = new Canvas(1000, 800, PixelFormat.Rgba8);
        OneImage.Drawing.Path all = OneImage.Drawing.Path.Rectangle(0, 0, 1000, 800);
        Assert.ThrowsAny<ImageException>(() => canvas.Fill(Brush.FromImage(cut), all));
        Assert.ThrowsAny<ImageException>(() => canvas.Clip(all, i => i.Composite(cut, 0, 0)));
    }
}
