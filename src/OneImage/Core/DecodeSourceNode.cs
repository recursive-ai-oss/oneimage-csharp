using OneImage.Kernels;

namespace OneImage;

/// <summary>What the frames decoded from one image share: where the bytes are, who decodes them, and the parsed header.</summary>
internal sealed class DecodeSession
{
    public DecodeSession(ImageSource source, IImageDecoder decoder, ImageInfo info, ImageLimits limits)
    {
        Source = source;
        Decoder = decoder;
        Info = info;
        Limits = limits;
    }

    public ImageSource Source { get; }

    public IImageDecoder Decoder { get; }

    public ImageInfo Info { get; }

    public ImageLimits Limits { get; }

    // What the frames of a multi-frame file hold after they are read (decoded tiles, or the row window and decoder thread of a
    // large frame), oldest first. A file of a few KB can declare hundreds of full canvases, so what is kept grows with the
    // file: up to MaxExpansionRatio times its size, which covers any animation whose frames hold their own pixels (deflate
    // reaches 1032:1 at most), and never less than MinRetainedFrameBytes. Beyond that only the newest stay (two at least, for
    // encoders that compare a frame with the one before it).
    //
    // A frame that was let go is decoded again if it is read again, and animation frames build on the ones before them. A
    // caller who does that is not reading in one pass, so from then on up to RereadRetainedFrameBytes are kept, and the frames
    // let go before the wanted one are decoded along the way: one replay serves a whole backward or random pass.
    private const long MinRetainedFrameBytes = 128L << 20;
    private const long RereadRetainedFrameBytes = 1L << 30;
    private long _maxKeptBytes;
    private bool _rereading;
    private readonly HashSet<DecodeSourceNode> _dropped = [];

    // The frames to decode, in order, before a frame that was let go and is wanted again; empty for any other frame.
    public DecodeSourceNode[] BeforeRereading(DecodeSourceNode node)
    {
        lock (_kept)
        {
            if (!_dropped.Contains(node))
            {
                return [];
            }

            _rereading = true;
            long room = (Math.Max(_maxKeptBytes, RereadRetainedFrameBytes) / Math.Max(1, node.FrameBytes)) - 1;
            return [.. _dropped.Where(n => n.Frame < node.Frame).OrderByDescending(n => n.Frame).Take((int)Math.Min(room, int.MaxValue)).Reverse()];
        }
    }
    private readonly List<(DecodeSourceNode Node, long Bytes)> _kept = [];
    private long _keptBytes;

    public void Keep(DecodeSourceNode node, long bytes)
    {
        if (Info.Frames.Count < 2)
        {
            return;
        }

        long max = Volatile.Read(ref _maxKeptBytes);
        if (max == 0)
        {
            using Stream s = Source.Open();
            max = Math.Max(MinRetainedFrameBytes, Saturating.ToInt64(Limits.MaxExpansionRatio * s.Length));
            Volatile.Write(ref _maxKeptBytes, max);
        }

        List<DecodeSourceNode>? dropped = null;
        lock (_kept)
        {
            Forget(node);
            _dropped.Remove(node);
            _kept.Add((node, bytes));
            _keptBytes += bytes;
            if (_rereading)
            {
                max = Math.Max(max, RereadRetainedFrameBytes);
            }
            while (_keptBytes > max && _kept.Count > 2)
            {
                (dropped ??= []).Add(_kept[0].Node);
                _dropped.Add(_kept[0].Node);
                _keptBytes -= _kept[0].Bytes;
                _kept.RemoveAt(0);
            }
        }

        // Outside the lock: releasing takes the node's own lock.
        foreach (DecodeSourceNode old in dropped ?? [])
        {
            old.PlanesIfCreated?.Release();
            old.ReleaseDecoded();
        }
    }

    public void Forget(DecodeSourceNode node)
    {
        lock (_kept)
        {
            int i = _kept.FindIndex(k => ReferenceEquals(k.Node, node));
            if (i >= 0)
            {
                _keptBytes -= _kept[i].Bytes;
                _kept.RemoveAt(i);
            }
        }
    }
}

/// <summary>Marks a random-access decoder whose tiles cost about as much to produce again as to fetch from the tile cache, so they are not cached.</summary>
internal interface ICheapTileDecoder
{
}

/// <summary>A random-access decoder that can fill a caller's whole-frame buffer in one parallel pass, without going through tiles.</summary>
internal interface IDirectFrameDecoder
{
    /// <summary>
    /// Decodes the whole frame straight into <paramref name="destination"/> (tightly packed rows in <paramref name="destinationFormat"/>, converted with
    /// <paramref name="converter"/> when it is not the frame format), using up to <paramref name="degree"/> threads. Returns false, touching nothing,
    /// when this frame is better read through tiles (small frames keep their blocks cached for later reads).
    /// </summary>
    bool TryDecodeInto(Func<Stream> openSource, ImageInfo info, int frameIndex, PinnedDestination destination, PixelFormat destinationFormat, ConvertRowKernel? converter, int degree, ImageLimits limits, CancellationToken cancellationToken);
}

/// <summary>Decoder state that holds reusable scratch (decoded blocks) which a finished one-shot read can give back.</summary>
internal interface IReleasableDecoderState
{
    /// <summary>Drops the scratch; it is rebuilt on demand.</summary>
    void ReleaseCached();
}

/// <summary>Decoder state that keeps something per frame for later reads, which a caller can ask to have back (see <see cref="ImageFrame.ReleaseDecodedPixels"/>).</summary>
internal interface IReleasableFrameState
{
    /// <summary>Drops what is kept for the frame; it is rebuilt on demand. Reads of the frame running at the time are not disturbed.</summary>
    void ReleaseFrame(int frame);
}

/// <summary>
/// A frame decoded on demand, in one of three modes picked from the decoder's capabilities and the frame size:
/// <list type="bullet">
/// <item><b>Random access</b> (<see cref="DecoderCapabilities.RandomAccess"/>): the decoder is asked for one tile at a time; tiles are cached and recomputed after eviction.</item>
/// <item><b>Streaming</b> (sequential decoder, frame of at least <see cref="StreamingMinBytes"/>): one decoder pass runs on its own thread in lock step
/// with the consumer and only a sliding window of tile rows is kept (see <see cref="StreamingSession"/>), so memory depends on width, not height.
/// A consumer that needs a row that already left the window starts a new pass from the top (the first <see cref="MaxRestarts"/> times);
/// after that the frame is decoded once into tiles this node keeps for its lifetime, like the next mode.</item>
/// <item><b>Materialized</b> (sequential decoder, small frame): decoded once into tiles kept for the node's lifetime, through the <see cref="StripToTileBuffer"/>.</item>
/// </list>
/// The node can be re-created with a region (crop push-down) or a scale (shrink-on-load) when the decoder supports them.
/// </summary>
internal sealed class DecodeSourceNode : Node
{
    /// <summary>Frames of at least this many bytes stream instead of materializing. Settable so tests can exercise streaming on small images.</summary>
    public static long StreamingMinBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>How many extra passes a streaming node starts for consumers that go back before it materializes the frame.</summary>
    public const int MaxRestarts = 2;

    /// <summary>
    /// The most bytes (in the frame's own format) a streaming node keeps decoded when a read asks it to retain rows (see
    /// <see cref="RenderContext.RetainDecode"/>). Bigger frames go back to restarting passes. Settable so tests can exercise the limit on small images.
    /// </summary>
    public static long RetainLimitBytes { get; set; } = 128L * 1024 * 1024;

    private readonly DecodeSession _session;
    private readonly int _frame;
    private readonly int _scale;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private readonly ImageRect _region;
    private readonly bool _randomAccess;
    private readonly bool _streaming;
    private readonly object _gate = new();
    private TileGrid? _grid;
    private StreamingSessionHandle? _stream;
    private int _restarts;
    private int _directPulled;
    private bool _retainNext;

    public DecodeSourceNode(DecodeSession session, int frame, int scale = 1, ImageRect? region = null)
        : this(session, frame, scale, region ?? FullRegion(session, frame, scale, 0, 0), 0, 0, 0)
    {
    }

    private DecodeSourceNode(DecodeSession session, int frame, int scale, ImageRect region, int unused, int targetWidth, int targetHeight)
        : base(
            region.Width,
            region.Height,
            session.Info.Frames[frame].Format,
            new OpDescriptor(
                "decode",
                new OpParameter("format", session.Info.Format.Name),
                new OpParameter("frame", (long)frame),
                new OpParameter("scale", (long)scale),
                new OpParameter("target_width", (long)targetWidth),
                new OpParameter("target_height", (long)targetHeight),
                new OpParameter("x", (long)region.X),
                new OpParameter("y", (long)region.Y),
                new OpParameter("width", (long)region.Width),
                new OpParameter("height", (long)region.Height)))
    {
        _ = unused;
        _session = session;
        _frame = frame;
        _scale = scale;
        _targetWidth = targetWidth;
        _targetHeight = targetHeight;
        _region = region;
        DecoderCapabilities caps = session.Decoder.Capabilities;
        _randomAccess = (caps & DecoderCapabilities.RandomAccess) == DecoderCapabilities.RandomAccess;
        // The sliding window needs a decoder thread running beside the reader; the browser runtime has one thread, so large frames
        // there are decoded once into tiles like small ones (the pixels are the same, the memory is not bounded by the window).
        _streaming = !_randomAccess && !OperatingSystem.IsBrowser() && (long)region.Width * region.Height * Format.BytesPerPixel >= StreamingMinBytes;
    }

    // A decoder whose tiles are a plain copy out of state it already holds (a GIF canvas) says so: caching them would only keep a
    // second copy of every frame of an animation alive for as long as the image or a save in progress.
    public override bool Cacheable => _randomAccess && _session.Decoder is not ICheapTileDecoder;

    public override bool Streaming => _streaming;

    /// <summary>Gets a value indicating whether this node decodes through a sliding window (a sequential decoder and a frame of at least <see cref="StreamingMinBytes"/>).</summary>
    public bool IsStreamingDecode => _streaming;

    public long FrameBytes => (long)Width * Height * Format.BytesPerPixel;

    public int Frame => _frame;

    /// <summary>Gets a value indicating whether a pass that keeps every decoded row is running.</summary>
    public bool Retaining => Volatile.Read(ref _stream)?.Session.Retaining == true;

    private bool CanRetain => (long)Width * Height * Format.BytesPerPixel <= RetainLimitBytes;

    /// <summary>
    /// Prepares for a read that will work through its output from the top: a sliding-window pass that already moved on is dropped so
    /// the read starts a fresh one, instead of missing its first row and counting a restart. A pass that retains rows, or a window that still holds the top, is kept.
    /// With <paramref name="goesBack"/> (the read will return to decoded rows a window would have dropped, as for a rotated frame) any
    /// sliding window is dropped and the next pass retains from the start, so no pass is spent finding that out.
    /// </summary>
    public void BeginForwardPass(bool goesBack)
    {
        lock (_gate)
        {
            bool retain = goesBack && CanRetain;
            if (_grid == null && _stream != null && !_stream.Session.Retaining && (retain || !_stream.Session.HoldsTop))
            {
                _stream.Dispose();
                _stream = null;
            }

            _retainNext = retain;
        }
    }

    /// <summary>Gives back the decoded rows a pass holds (its window or everything it retained), and the frame if it was materialized: the caller keeps the pixels it needs elsewhere. A later read decodes again.</summary>
    public void ReleaseDecoded()
    {
        lock (_gate)
        {
            if (_stream != null)
            {
                _stream.Dispose();
                _stream = null;
            }

            _retainNext = false;
        }

        ReleaseMaterialized();
    }

    /// <summary>As <see cref="ReleaseDecoded"/>, and also gives back what the decoder keeps for this frame: what the caller asked for, not the engine's own housekeeping.</summary>
    public void ReleaseOnRequest()
    {
        ReleaseDecoded();
        (_session.Info.DecoderState as IReleasableFrameState)?.ReleaseFrame(_frame);
    }

    /// <summary>Why the decoder refused this frame on its own at load, or null.</summary>
    public string? Refusal => _session.Info.Frames[_frame].Refusal;

    private bool SupportsRegion => (_session.Decoder.Capabilities & DecoderCapabilities.Region) != 0;

    private bool SupportsScale => (_session.Decoder.Capabilities & DecoderCapabilities.Scale) != 0;

    private bool SupportsRenderAtSize => _randomAccess && (_session.Decoder.Capabilities & DecoderCapabilities.RenderAtSize) != 0;

    private bool IsFull => _region == FullRegion(_session, _frame, _scale, _targetWidth, _targetHeight);

    private DecodeRequest Request(ImageRect region) => new(region, _scale, _targetWidth, _targetHeight);

    /// <summary>Crop push-down: a node producing just <paramref name="rect"/> (this node's coordinates), or null if the decoder cannot or the frame is already decoded.</summary>
    public DecodeSourceNode? TryPushRegion(ImageRect rect)
    {
        if (!SupportsRegion || Volatile.Read(ref _grid) != null)
        {
            return null;
        }

        return new DecodeSourceNode(_session, _frame, _scale, rect.Offset(_region.X, _region.Y), 0, _targetWidth, _targetHeight);
    }

    /// <summary>Shrink-on-load: a node producing the frame at 1/<paramref name="denominator"/> size, or null if unsupported.</summary>
    public DecodeSourceNode? TryPushScale(int denominator)
    {
        int combined = _scale * denominator;
        if (!SupportsScale || !IsFull || Volatile.Read(ref _grid) != null || denominator is not (2 or 4 or 8) || combined > 8)
        {
            return null;
        }

        return new DecodeSourceNode(_session, _frame, combined);
    }

    /// <summary>
    /// Render-at-size: a node producing the whole frame at exactly <paramref name="width"/> x <paramref name="height"/> pixels, drawn at that size
    /// by a vector decoder, or null if the decoder cannot, or this node is already scaled, cropped or decoded.
    /// </summary>
    public DecodeSourceNode? TryPushRenderSize(int width, int height)
    {
        if (!SupportsRenderAtSize || !IsFull || _scale != 1 || _targetWidth != 0 || Volatile.Read(ref _grid) != null || width < 1 || height < 1)
        {
            return null;
        }

        return new DecodeSourceNode(_session, _frame, 1, FullRegion(_session, _frame, 1, width, height), 0, width, height);
    }

    /// <summary>Decodes everything now so errors surface (the fail-up-front mode of load). Small sequential frames keep the result; others decode once and discard it.</summary>
    public void Validate(CancellationToken cancellationToken)
    {
        if (!_randomAccess && !_streaming)
        {
            EnsureGrid(cancellationToken);
            return;
        }

        using Stream s = _session.Source.Open();
        var sink = new NullRowSink(Width, Height, Format);
        _session.Decoder.DecodeFrame(s, _session.Info, _frame, Request(RequestRegion()), sink, _session.Limits, cancellationToken);
        CheckComplete(sink.RowsWritten, Height);
    }

    /// <summary>
    /// The first whole-frame read of a small sequential decode: decodes straight into the caller's buffer (converting rows to
    /// <paramref name="destinationFormat"/>) so no tile storage is allocated for a frame that is read once. A frame big enough to
    /// stream keeps no tiles either, so every whole-frame read of it decodes straight out. Returns false, touching nothing, when
    /// this is not such a read (random access nodes already keep memory bounded; a small frame's second read goes through the
    /// tiles, which keeps it from decoding again); the caller then reads through the tiles.
    /// </summary>
    public override bool TryReadDirect(Span<byte> destination, PixelFormat destinationFormat, int degree, CancellationToken cancellationToken) =>
        TryDecodeInto(destination, destinationFormat, null, degree, cancellationToken);

    /// <summary>
    /// Like <see cref="TryReadDirect"/>, with a row-wise <paramref name="stage"/> (a color conversion) applied between the decoder and the
    /// destination, so a decode followed by that op streams rows from the decoder into the caller's buffer.
    /// </summary>
    public bool TryDecodeInto(Span<byte> destination, PixelFormat destinationFormat, IRowStage? stage, int degree, CancellationToken cancellationToken)
    {
        if (_randomAccess)
        {
            return stage == null && TryDecodeRandomAccessInto(destination, destinationFormat, degree, cancellationToken);
        }

        if (Volatile.Read(ref _grid) != null)
        {
            return false;
        }

        // A small frame decodes straight out once and then keeps tiles for later reads. A streaming frame never keeps tiles, so
        // every whole-frame read can decode straight into the caller's buffer: no window, no decoder thread, no tile memory.
        if (!_streaming && Interlocked.Exchange(ref _directPulled, 1) != 0)
        {
            return false;
        }

        ConvertRowKernel? converter = destinationFormat != (stage?.OutputFormat ?? Format) ? KernelRegistry.Get<ConvertRowKernel>("convert") : null;
        using Stream s = _session.Source.Open();
        PinnedDestination.Run(destination, 0, (pinned, _) =>
        {
            var sink = new DirectRowSink(pinned, Width, Height, Format, destinationFormat, converter, stage, degree);
            try
            {
                _session.Decoder.DecodeFrame(s, _session.Info, _frame, Request(RequestRegion()), sink, _session.Limits, cancellationToken);
                sink.Finish();
            }
            catch
            {
                sink.Abandon();
                throw;
            }

            CheckComplete(sink.RowsWritten, Height);
        });
        return true;
    }

    /// <summary>A whole-frame read of a random-access decoder that can fill the buffer itself: blocks decode in parallel and convert straight into it.</summary>
    private bool TryDecodeRandomAccessInto(Span<byte> destination, PixelFormat destinationFormat, int degree, CancellationToken cancellationToken)
    {
        if (_session.Decoder is not IDirectFrameDecoder direct || !IsFull || _scale != 1 || _targetWidth != 0
            || destination.Length < (long)Width * Height * destinationFormat.BytesPerPixel)
        {
            return false;
        }

        ConvertRowKernel? converter = destinationFormat != Format ? KernelRegistry.Get<ConvertRowKernel>("convert") : null;
        bool done = false;
        PinnedDestination.Run(destination, 0, (pinned, _) =>
            done = direct.TryDecodeInto(_session.Source.Open, _session.Info, _frame, pinned, destinationFormat, converter, degree, _session.Limits, cancellationToken));
        return done;
    }

    protected override Tile ComputeTile(int tx, int ty, RenderContext context)
    {
        if (_randomAccess)
        {
            return DecodeOneTile(tx, ty, context);
        }

        if (_streaming)
        {
            return StreamTile(tx, ty, context);
        }

        return GridTile(tx, ty, context.CancellationToken);
    }

    /// <summary>A shrunk or cropped decode exists for one pipeline; a full-size decode may be shared by several.</summary>
    protected override bool PipelinePrivate => _scale > 1 || _targetWidth > 0 || !IsFull;

    protected override void ReleaseShared()
    {
        if (_randomAccess)
        {
            (_session.Info.DecoderState as IReleasableDecoderState)?.ReleaseCached();
        }
    }

    protected override void ReleaseMaterialized()
    {
        ReleaseShared();
        _session.Forget(this);
        TileGrid? grid;
        lock (_gate)
        {
            grid = _grid;
            _grid = null;
        }

        if (grid == null)
        {
            return;
        }

        // Readers that already hold a tile keep it; new readers decode again.
        foreach (Tile? t in grid.Tiles)
        {
            t?.Release();
        }
    }

    private Tile GridTile(int tx, int ty, CancellationToken cancellationToken)
    {
        while (true)
        {
            TileGrid grid = EnsureGrid(cancellationToken);
            if (grid.Tiles[(ty * grid.TilesX) + tx]!.TryRetain())
            {
                return grid.Tiles[(ty * grid.TilesX) + tx]!;
            }
        }
    }

    private static ImageRect FullRegion(DecodeSession session, int frame, int scale, int targetWidth, int targetHeight)
    {
        if (targetWidth > 0)
        {
            return new ImageRect(0, 0, targetWidth, targetHeight);
        }

        FrameInfo f = session.Info.Frames[frame];
        return new ImageRect(0, 0, (f.Width + scale - 1) / scale, (f.Height + scale - 1) / scale);
    }

    private static void CheckComplete(int delivered, int expected)
    {
        if (delivered != expected)
        {
            throw new ImageFormatException($"Image data ended after {delivered} of {expected} rows.");
        }
    }

    /// <summary>The region handed to a sequential decoder: only decoders that honor regions get anything but the whole frame.</summary>
    private ImageRect RequestRegion() => SupportsRegion ? _region : new ImageRect(0, 0, Width, Height);

    private Tile DecodeOneTile(int tx, int ty, RenderContext context)
    {
        ImageRect tr = TileRect(tx, ty);
        Tile tile = Tile.Rent(Tile.ByteSize(Format), clear: false);
        try
        {
            using Stream s = _session.Source.Open();
            var sink = new TileRowSink(tile, tr.Width, tr.Height, Format);
            _session.Decoder.DecodeFrame(s, _session.Info, _frame, Request(tr.Offset(_region.X, _region.Y)), sink, _session.Limits, context.CancellationToken);
            CheckComplete(sink.RowsWritten, tr.Height);
            return tile;
        }
        catch
        {
            tile.Release();
            throw;
        }
    }

    private Tile StreamTile(int tx, int ty, RenderContext context)
    {
        while (true)
        {
            // Re-read every time round: a read that keeps no rows starts retaining once it has missed twice.
            bool retain = context.RetainDecode && CanRetain && (context.Misses == null || context.Misses.Count >= 2);
            TileGrid? grid = Volatile.Read(ref _grid);
            if (grid != null)
            {
                return GridTile(tx, ty, context.CancellationToken);
            }

            StreamingSessionHandle? handle = CurrentSession(ty, retain);
            if (handle == null)
            {
                continue;
            }

            Tile? tile = handle.Session.TryGetTile(tx, ty, context.CancellationToken);
            if (tile != null)
            {
                return tile;
            }

            Recover(handle, retain, context);
        }
    }

    private StreamingSessionHandle? CurrentSession(int startRow, bool retain)
    {
        StreamingSessionHandle? h = Volatile.Read(ref _stream);
        if (h != null)
        {
            return h;
        }

        lock (_gate)
        {
            h = _stream;
            if (h != null)
            {
                return h;
            }

            // Null once the frame has been materialized: the caller then reads the grid.
            // A reader that retains gets a retaining pass once it has missed (a read that goes back up: a rotated image, a second look
            // at the top). A reader that only moves down never misses, so it never pays for the rows it leaves behind.
            if (_grid != null)
            {
                return null;
            }

            h = _stream = StartPass(startRow, retain && _retainNext);
        }

        // A pass holds a window of tile rows, or the whole frame when it keeps what it decodes.
        _session.Keep(this, h.Session.Retaining ? FrameBytes : Math.Min(FrameBytes, 6L * Tile.Size * Width * Format.BytesPerPixel));
        return h;
    }

    private StreamingSessionHandle StartPass(int startRow, bool retain) =>
        new(new StreamingSession(_session, _frame, _scale, RequestRegion(), Width, Height, Format, startRow, retain));

    /// <summary>A consumer needed a row that left the window: decode again from the top, or keep the whole frame once restarts run out.</summary>
    private void Recover(StreamingSessionHandle failed, bool retain, RenderContext context)
    {
        bool materialized = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_stream, failed))
            {
                return;
            }

            failed.Dispose();
            _stream = null;
            if (retain)
            {
                // The next pass keeps what it decodes, so this reader (and the ones after it) never miss again: no restart is counted.
                _retainNext = true;
            }
            else if (context.Misses != null && CanRetain)
            {
                // A read that keeps no rows: another pass starts at the row it needs and the restart budget (which ends in keeping the
                // whole frame) is left alone. If this same call misses again, its next pass retains instead.
                context.Misses.Add();
            }
            else if (++_restarts > MaxRestarts)
            {
                MaterializeLocked(context.CancellationToken);
                materialized = true;
            }
        }

        if (materialized)
        {
            _session.Keep(this, FrameBytes);
        }
    }

    private TileGrid EnsureGrid(CancellationToken cancellationToken)
    {
        TileGrid? g = Volatile.Read(ref _grid);
        if (g != null)
        {
            return g;
        }

        foreach (DecodeSourceNode earlier in _session.BeforeRereading(this))
        {
            earlier.MaterializeAndKeep(cancellationToken);
        }

        return MaterializeAndKeep(cancellationToken);
    }

    private TileGrid MaterializeAndKeep(CancellationToken cancellationToken)
    {
        TileGrid g;
        lock (_gate)
        {
            g = MaterializeLocked(cancellationToken);
        }

        _session.Keep(this, FrameBytes);
        return g;
    }

    private TileGrid MaterializeLocked(CancellationToken cancellationToken)
    {
        if (_grid != null)
        {
            return _grid;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using Stream s = _session.Source.Open();
        var grid = new TileGrid(Width, Height, Format, null);
        using var sink = new StripToTileBuffer(grid);
        _session.Decoder.DecodeFrame(s, _session.Info, _frame, Request(RequestRegion()), sink, _session.Limits, cancellationToken);
        CheckComplete(sink.RowsWritten, Height);
        _stream?.Dispose();
        _stream = null;
        Volatile.Write(ref _grid, grid);
        return grid;
    }
}
