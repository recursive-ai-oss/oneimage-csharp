using System;
using System.IO;
using OneImage;
using OneImage.Codecs.Avif;

/// <summary>AVIF headers: identify, the refusal to load, and the gathering of item data that a picture decoder would do.</summary>
internal static class AvifTarget
{
    public static void Run(ReadOnlySpan<byte> data)
    {
        byte[] file = data.ToArray();
        Targets.Guard(() => Image.Identify(file, new LoadOptions { Limits = Targets.Limits }));
        Targets.Guard(() => Image.Load(file, new LoadOptions { Limits = Targets.Limits }));

        // The container parser on its own, without the signature check in front of it.
        Targets.Guard(() =>
        {
            using var stream = new MemoryStream(file, writable: false);
            AvifFile parsed = AvifParser.Parse(stream, Targets.Limits);
            Read(parsed, stream, parsed.Primary);
            Read(parsed, stream, parsed.Alpha);
        });
    }

    private static void Read(AvifFile file, Stream stream, AvifImage? image)
    {
        if (image is null)
        {
            return;
        }

        if (image.Tiles is null)
        {
            file.ReadData(stream, image);
            return;
        }

        if (image.Location is not null)
        {
            file.ReadGrid(stream, image);
        }

        // A few tiles are enough: they all go through the same code.
        for (int i = 0; i < image.Tiles.Length && i < 4; i++)
        {
            file.ReadData(stream, image.Tiles[i]);
        }
    }
}
