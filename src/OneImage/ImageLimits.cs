namespace OneImage;

/// <summary>
/// Bounds on what the library will accept from untrusted data. Checked against header values before the
/// allocation they guard. Defaults are conservative; <see cref="Unrestricted"/> opts out of the configurable
/// bounds (a hard engine cap on dimensions still applies).
/// </summary>
public sealed class ImageLimits
{
    /// <summary>Hard engine cap on one dimension; applies even to <see cref="Unrestricted"/>.</summary>
    public const int EngineMaxDimension = 1 << 24;

    /// <summary>Hard engine cap on the number of 128x128 tiles in one frame; applies even to <see cref="Unrestricted"/>.</summary>
    public const long EngineMaxTiles = 1 << 22;

    /// <summary>
    /// Gets the default limits: 2^28 pixels per frame, 65,535 per dimension, 1,000 frames, 2^30 total pixels, 16 MB metadata, 1,100:1 expansion.
    /// In the browser (WebAssembly) runtime the pixel bounds are lower, 2^26 per frame and 2^27 in total, because a tab has far less
    /// memory than a server and large frames are decoded whole there (see docs/browser.md); pass your own <see cref="ImageLimits"/> to change them.
    /// </summary>
    public static ImageLimits Default { get; } = new();

    /// <summary>Gets limits that accept everything except what the engine cannot represent.</summary>
    public static ImageLimits Unrestricted { get; } = new()
    {
        MaxPixelsPerFrame = long.MaxValue,
        MaxDimension = int.MaxValue,
        MaxFrames = int.MaxValue,
        MaxTotalPixels = long.MaxValue,
        MaxMetadataBytes = long.MaxValue,
        MaxExpansionRatio = double.PositiveInfinity,
        MaxJpegScanPasses = int.MaxValue,
    };

    // 2^26 pixels is an 8192 x 8192 frame: 256 MiB as Rgba8, and a decoded frame plus its output copy still fit a 32-bit WebAssembly heap.
    internal static long DefaultMaxPixelsPerFrame(bool browser) => browser ? 1L << 26 : 1L << 28;

    internal static long DefaultMaxTotalPixels(bool browser) => browser ? 1L << 27 : 1L << 30;

    /// <summary>Gets the maximum width times height of one frame (default 2^28; 2^26 in the browser runtime).</summary>
    public long MaxPixelsPerFrame { get; init; } = DefaultMaxPixelsPerFrame(OperatingSystem.IsBrowser());

    /// <summary>Gets the maximum width or height of a frame.</summary>
    public int MaxDimension { get; init; } = 65535;

    /// <summary>Gets the maximum number of frames in one image.</summary>
    public int MaxFrames { get; init; } = 1000;

    /// <summary>Gets the maximum sum of pixels over all frames (default 2^30; 2^27 in the browser runtime).</summary>
    public long MaxTotalPixels { get; init; } = DefaultMaxTotalPixels(OperatingSystem.IsBrowser());

    /// <summary>Gets the maximum bytes of metadata blobs (ICC, EXIF, XMP, IPTC) in one image.</summary>
    public long MaxMetadataBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// Gets the maximum ratio of decompressed to compressed bytes that deflate and LZW decoders may produce.
    /// Decoders enforce it as they inflate; the default is just above deflate's theoretical maximum of 1032:1.
    /// Decoded frames of an animation stay in memory up to this many times the file's size (and never less than 128 MB, or
    /// 1 GB once a frame is read again); frames beyond that are decoded again when they are read again.
    /// When infinite, TIFF also drops its bounds on strips and tiles that share data and on tiles that are mostly padding.
    /// </summary>
    public double MaxExpansionRatio { get; init; } = 1100;

    /// <summary>
    /// Gets the maximum number of times the scans of one JPEG may cover the image (default 100). The decoder counts the
    /// 8x8 blocks each scan walks, however few bytes it has, and throws <see cref="ImageLimitException"/> before decoding
    /// the scan that brings the total above this many times the blocks of the image (images small enough that the total
    /// stays within 2^22 blocks are never refused). Baseline files count 1 and common progressive files under 10. A valid
    /// file with an extreme scan script (up to 896 under the standard) can exceed the default when the image is large;
    /// raising this property decodes it.
    /// </summary>
    public int MaxJpegScanPasses { get; init; } = 100;

    /// <summary>Checks the size of one frame against the limits. Call it as soon as a header is parsed, before allocating.</summary>
    /// <param name="width">Frame width.</param>
    /// <param name="height">Frame height.</param>
    /// <exception cref="ImageFormatException">A dimension is not positive.</exception>
    /// <exception cref="ImageLimitException">A bound is exceeded.</exception>
    public void CheckFrame(long width, long height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ImageFormatException($"Invalid image size {width}x{height}.");
        }

        if (width > MaxDimension || height > MaxDimension)
        {
            throw new ImageLimitException($"Image size {width}x{height} exceeds the dimension limit of {MaxDimension}.");
        }

        if (width * height > MaxPixelsPerFrame)
        {
            throw new ImageLimitException($"Image size {width}x{height} exceeds the limit of {MaxPixelsPerFrame} pixels per frame.");
        }

        CheckEngine(width, height);
    }

    /// <summary>Checks a decoded header (frame count, every frame, total pixels, metadata size).</summary>
    /// <param name="info">The parsed header information.</param>
    /// <exception cref="ImageFormatException">The header is inconsistent.</exception>
    /// <exception cref="ImageLimitException">A bound is exceeded.</exception>
    public void Check(ImageInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Frames.Count == 0)
        {
            throw new ImageFormatException("Image has no frames.");
        }

        if (info.Frames.Count > MaxFrames)
        {
            throw new ImageLimitException($"Frame count {info.Frames.Count} exceeds the limit of {MaxFrames}.");
        }

        long total = 0;
        foreach (FrameInfo f in info.Frames)
        {
            CheckFrame(f.Width, f.Height);
            total += (long)f.Width * f.Height;
            if (total > MaxTotalPixels)
            {
                throw new ImageLimitException($"Total pixel count exceeds the limit of {MaxTotalPixels}.");
            }
        }

        if (info.Metadata.TotalBytes > MaxMetadataBytes)
        {
            throw new ImageLimitException($"Metadata of {info.Metadata.TotalBytes} bytes exceeds the limit of {MaxMetadataBytes}.");
        }
    }

    internal static void CheckEngine(long width, long height)
    {
        if (width > EngineMaxDimension || height > EngineMaxDimension
            || ((width + 127) >> 7) * ((height + 127) >> 7) > EngineMaxTiles)
        {
            throw new ImageLimitException($"Image size {width}x{height} exceeds what the engine can represent.");
        }
    }
}
