namespace OneImage;

/// <summary>
/// The set of image formats and the default limits used by load and save calls. <see cref="Default"/> has every
/// built-in codec; build your own with <c>new ImageConfiguration()</c> and <see cref="Add"/> to keep unused codecs
/// out of a trimmed or AOT-compiled app (nothing is discovered by reflection).
/// </summary>
public sealed class ImageConfiguration
{
    private readonly object _gate = new();
    private IImageFormat[] _formats = [];
    private int _headerLength;

    /// <summary>Initializes an empty configuration with <see cref="ImageLimits.Default"/>.</summary>
    public ImageConfiguration()
    {
    }

    /// <summary>
    /// Gets the shared configuration with all built-in codecs. Its <see cref="Limits"/> are the global default limits
    /// and can be changed once at startup.
    /// </summary>
    public static ImageConfiguration Default { get; } = CreateDefault();

    /// <summary>Gets or sets the limits applied when a call does not pass its own.</summary>
    public ImageLimits Limits { get; set; } = ImageLimits.Default;

    /// <summary>Gets the registered formats, in registration order.</summary>
    public IReadOnlyList<IImageFormat> Formats => Volatile.Read(ref _formats);

    /// <summary>Gets how many leading bytes format detection reads.</summary>
    internal int HeaderLength => Volatile.Read(ref _headerLength);

    /// <summary>
    /// Registers a format. When two formats match the same bytes, name or extension, the earlier registration wins, except that a
    /// built-in format whose headers only are read (AVIF) gives way to any other format, whenever that was registered.
    /// </summary>
    /// <param name="format">The format.</param>
    /// <returns>This configuration.</returns>
    public ImageConfiguration Add(IImageFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        lock (_gate)
        {
            IImageFormat[] next = [.. _formats, format];
            Volatile.Write(ref _headerLength, Math.Max(_headerLength, format.HeaderLength));
            Volatile.Write(ref _formats, next);
        }

        return this;
    }

    /// <summary>Finds the format whose signature matches.</summary>
    /// <param name="header">Leading bytes of the data.</param>
    /// <returns>The format, or <see langword="null"/> if none matches.</returns>
    public IImageFormat? Detect(ReadOnlySpan<byte> header)
    {
        IImageFormat? headerOnly = null;
        foreach (IImageFormat f in Formats)
        {
            if (f.Matches(header))
            {
                if (f is not IHeaderOnlyFormat)
                {
                    return f;
                }

                headerOnly ??= f;
            }
        }

        return headerOnly;
    }

    /// <summary>Finds a format by name (case-insensitive).</summary>
    /// <param name="name">For example <c>png</c>.</param>
    /// <returns>The format, or <see langword="null"/>.</returns>
    public IImageFormat? FindByName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        IImageFormat? headerOnly = null;
        foreach (IImageFormat f in Formats)
        {
            if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                if (f is not IHeaderOnlyFormat)
                {
                    return f;
                }

                headerOnly ??= f;
            }
        }

        return headerOnly;
    }

    /// <summary>Finds a format by file extension (case-insensitive, with or without the leading dot) or by a path ending in it.</summary>
    /// <param name="pathOrExtension">A path or an extension.</param>
    /// <returns>The format, or <see langword="null"/>.</returns>
    public IImageFormat? FindByExtension(string pathOrExtension)
    {
        ArgumentNullException.ThrowIfNull(pathOrExtension);
        string ext = pathOrExtension.Contains('.', StringComparison.Ordinal) ? Path.GetExtension(pathOrExtension) : "." + pathOrExtension;
        IImageFormat? headerOnly = null;
        foreach (IImageFormat f in Formats)
        {
            foreach (string e in f.Extensions)
            {
                if (string.Equals(e, ext, StringComparison.OrdinalIgnoreCase))
                {
                    if (f is not IHeaderOnlyFormat)
                    {
                        return f;
                    }

                    headerOnly ??= f;
                }
            }
        }

        return headerOnly;
    }

    private static ImageConfiguration CreateDefault()
    {
        var config = new ImageConfiguration();
        DefaultCodecs.Register(config);
        return config;
    }
}

/// <summary>The built-in codec list. Each codec adds one line here, so apps that avoid <see cref="ImageConfiguration.Default"/> never reference them.</summary>
internal static class DefaultCodecs
{
    public static void Register(ImageConfiguration configuration)
    {
        configuration.Add(TiffFormat.Instance);
        configuration.Add(JpegFormat.Instance);
        Codecs.Jpeg.JpegTiffBridge.Connect();
        configuration.Add(PngFormat.Instance);
        configuration.Add(BmpFormat.Instance);
        configuration.Add(IcoFormat.Instance);
        configuration.Add(WebPFormat.Instance);
        configuration.Add(GifFormat.Instance);
        configuration.Add(AvifFormat.Instance);
    }
}

/// <summary>Process-wide scheduling and caching settings.</summary>
public static class ImageEngine
{
    private static int s_maxDegree = Environment.ProcessorCount;
    private static int s_callDegree = Math.Min(4, Environment.ProcessorCount);
    private static long s_regionCacheBytes = 64L * 1024 * 1024;

    /// <summary>Gets or sets the most threads any single call may use (default: processor count).</summary>
    public static int MaxDegree
    {
        get => Volatile.Read(ref s_maxDegree);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref s_maxDegree, value);
        }
    }

    /// <summary>
    /// Gets or sets the degree of parallelism a call uses when it does not pass its own (default: min(4, processor count),
    /// so a busy server is not oversubscribed by one request).
    /// </summary>
    public static int DefaultCallDegree
    {
        get => Volatile.Read(ref s_callDegree);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref s_callDegree, value);
        }
    }

    /// <summary>Gets or sets the byte budget of the global cache of computed tiles (default 256 MiB). Canvas tiles are not counted.</summary>
    public static long CacheBudgetBytes
    {
        get => TileCache.Global.Budget;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            TileCache.Global.Budget = value;
        }
    }

    /// <summary>
    /// Gets or sets the most memory one image frame keeps to make repeated region reads cheap (default 64 MiB; 0 turns it off).
    /// A frame decoded by a streaming sequential decoder (a JPEG or PNG whose pixels take 16 MiB or more in their own format)
    /// normally holds only a few rows, so reading a region it has already moved past would decode the image again. From the second
    /// region read on, <see cref="ImageFrame.CopyPixelsTo{T}(Span{T}, ImageRect, int, CancellationToken)"/> keeps the rows it has read, in the pixel format asked for, up to this
    /// many bytes per frame (least recently used format first). A frame whose plane would not fit keeps nothing and behaves as
    /// before. <see cref="Image.ReleaseDecodedPixels"/> gives the memory back.
    /// </summary>
    public static long RegionCacheBytes
    {
        get => Volatile.Read(ref s_regionCacheBytes);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref s_regionCacheBytes, value);
        }
    }

    /// <summary>
    /// Gives back the memory the library keeps only to make later calls faster, in this package and in the companion packages
    /// (Text, Svg, PDF, PSD, Metafile). Call it when the process should be small again: the last picture was closed, or the
    /// system is short of memory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It lets go of the pooled tile and scratch buffers (large and small), the cache of computed tiles (whatever
    /// <see cref="CacheBudgetBytes"/> says, which stays as set), the buffers, tables and coders that threads keep between calls,
    /// cached color transforms and resampling weights, cached SVG filter output and the fonts loaded through
    /// <c>SystemFonts.Installed</c>.
    /// </para>
    /// <para>
    /// It does not touch what belongs to an object the caller still holds: canvases, loaded images and the pixels decoded for
    /// them (see <see cref="Image.ReleaseDecodedPixels"/>), documents, font collections. Small tables built once per process stay.
    /// Smaller arrays (up to 65,536 elements) that the library rents from .NET's shared <see cref="System.Buffers.ArrayPool{T}"/>
    /// stay there: that pool cannot be emptied from outside, and the runtime trims it itself during garbage collections. Caches private to other libraries are not covered.
    /// </para>
    /// <para>
    /// Safe to call from any thread at any time, also while images are being processed: buffers in use stay valid, results do
    /// not change, and the next calls are slower while the pools fill again. Work that is running during the call may keep some
    /// of its working memory. The call frees nothing by itself; the garbage collector does, at its next collection. Images
    /// that were only dropped give their memory up once their finalizers have run, so it can take two collections; none of
    /// it goes back into the pools.
    /// </para>
    /// </remarks>
    public static void ReleaseCachedMemory() => CachedMemory.Release();

    /// <summary>Resolves a per-call request (0 or less means default) to an effective degree, capped by <see cref="MaxDegree"/>.</summary>
    internal static int ResolveDegree(int requested)
    {
        // The browser runtime has one thread: a task queued to the pool never runs while the caller waits for it, so every
        // call there is sequential whatever MaxDegree says.
        if (OperatingSystem.IsBrowser())
        {
            return 1;
        }

        int d = requested > 0 ? requested : DefaultCallDegree;
        return Math.Clamp(d, 1, MaxDegree);
    }
}
