namespace OneImage.Metafile;

/// <summary>Large brush sources kept between the tiles of one picture, so that they are not converted and copied again for every tile.</summary>
internal sealed class SourceCache
{
    /// <summary>Sources of more pixels than this are worth keeping.</summary>
    public const long LargePixels = 1L << 20;

    /// <summary>The most pixels kept (256 MiB); a source that does not fit is built each time it is drawn, and counted so.</summary>
    public const long Capacity = 1L << 26;

    private readonly Dictionary<object, object> _kept = [];
    private long _pixels;

    /// <summary>Gets the pixels kept now.</summary>
    public long Pixels
    {
        get
        {
            lock (this)
            {
                return _pixels;
            }
        }
    }

    public void Clear()
    {
        lock (this)
        {
            _kept.Clear();
            _pixels = 0;
        }
    }

    public object? Get(object key)
    {
        lock (this)
        {
            return _kept.GetValueOrDefault(key);
        }
    }

    public void Add(object key, object source, long pixels)
    {
        lock (this)
        {
            if (_pixels + pixels <= Capacity && _kept.TryAdd(key, source))
            {
                _pixels += pixels;
            }
        }
    }
}
