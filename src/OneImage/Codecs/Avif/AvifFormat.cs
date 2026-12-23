using System.Buffers.Binary;
using OneImage.Codecs.Avif;

namespace OneImage;

/// <summary>
/// The AVIF format (AV1 Image File Format), <b>headers only</b>: <see cref="Image.Identify(string,LoadOptions?)"/> and
/// <c>TryIdentify</c> describe a file, but the pictures cannot be decoded yet, so <see cref="Decoder"/> and
/// <see cref="Encoder"/> are <see langword="null"/> and every <c>Load</c> of an AVIF file throws <see cref="ImageFormatException"/>.
/// A file is taken for AVIF when its <c>ftyp</c> box lists the brand <c>avif</c> or <c>avis</c>; HEIC files do not.
/// <para>
/// <b>Reported size:</b> the size as displayed, unlike JPEG, where Identify reports the stored size next to an EXIF orientation.
/// It is the image's spatial extent (the whole output of a grid, the track size of a sequence) with the file's clean aperture
/// (<c>clap</c>) applied first and then its rotation (<c>irot</c>); mirroring (<c>imir</c>) does not change a size. Following web
/// browsers, a clean aperture counts only when it starts at the top-left corner and lies inside the image (the only kind the AVIF
/// specification allows on its own), and is otherwise ignored. <see cref="ImageMetadata.Orientation"/> is always 1: there is
/// nothing left to apply. An orientation in an EXIF item is ignored, as the container's rotation and mirroring take its place.
/// </para>
/// <para>
/// <b>Pixel format:</b> gray or RGB, with alpha when the file has an alpha image; 8 bits, or 16 for 10- and 12-bit files.
/// <b>Metadata:</b> the ICC profile only (EXIF and XMP items are not read).
/// <b>Sequences:</b> a file whose major brand is <c>avis</c> reports one frame per sample with its delay and the loop count
/// (0 is forever; 1 when the file has no repeating edit list). Other files report their primary image, one frame.
/// </para>
/// <para>
/// Only the boxes that describe the image are read, so the first part of a file is enough once they are complete: the picture data
/// may be missing. A cut-off or damaged description throws <see cref="ImageFormatException"/>; a size, frame count or metadata
/// size over <see cref="ImageLimits"/> throws <see cref="ImageLimitException"/>. The frame and pixel limits also apply to the coded
/// size before cropping.
/// </para>
/// </summary>
public sealed class AvifFormat : IImageFormat, IHeaderOnlyFormat
{
    private AvifFormat()
    {
    }

    /// <summary>Gets the shared instance.</summary>
    public static AvifFormat Instance { get; } = new();

    /// <inheritdoc/>
    public string Name => "avif";

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions { get; } = [".avif", ".avifs"];

    /// <inheritdoc/>
    public string MimeType => "image/avif";

    /// <summary>Gets how many leading bytes <see cref="Matches"/> looks at: an <c>ftyp</c> box with up to 32 compatible brands.</summary>
    public int HeaderLength => 144;

    /// <summary>Gets <see langword="null"/>: AVIF pictures cannot be decoded yet.</summary>
    public IImageDecoder? Decoder => null;

    /// <summary>Gets <see langword="null"/>: AVIF is not written.</summary>
    public IImageEncoder? Encoder => null;

    string IHeaderOnlyFormat.CannotDecodeMessage => "AVIF pictures can't be decoded yet; only their size and properties can be read (Image.Identify).";

    /// <inheritdoc/>
    public bool Matches(ReadOnlySpan<byte> header)
    {
        if (header.Length < 16 || !header.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return false;
        }

        uint size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (size < 16)
        {
            return false;
        }

        int end = (int)Math.Min(size, (uint)header.Length);
        for (int i = 8; i + 4 <= end; i += 4)
        {
            // Offset 12 is the minor version, not a brand.
            if (i != 12 && (header.Slice(i, 4).SequenceEqual("avif"u8) || header.Slice(i, 4).SequenceEqual("avis"u8)))
            {
                return true;
            }
        }

        return false;
    }

    ImageInfo IHeaderOnlyFormat.ReadInfo(Stream source, ImageLimits limits)
    {
        AvifFile file = AvifParser.Parse(source, limits);
        var frames = new FrameInfo[file.FrameCount];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = new FrameInfo(file.Width, file.Height, file.Format, file.Delays is null ? default : file.Delays[i]);
        }

        var metadata = new ImageMetadata { IccProfile = file.Icc };
        return new ImageInfo(this, frames, file.LoopCount, metadata, file);
    }
}
