namespace OneImage;

/// <summary>
/// Whether the canvas behind the views handed out by <see cref="Canvas.AsImage"/> is still as it was. The canvas sets it before
/// it changes or gives up anything; a reader takes its reference on a tile first and looks here second, so one of the two sees
/// the other: either the reader finds the view stale, or the canvas finds the tile held and writes a copy.
/// </summary>
internal sealed class CanvasViewState
{
    private int _stale;

    public void Invalidate() => Interlocked.Exchange(ref _stale, 1);

    public void ThrowIfStale()
    {
        if (Volatile.Read(ref _stale) != 0)
        {
            throw Stale();
        }
    }

    public static ImageOperationException Stale() =>
        new("The canvas has been written to or disposed since this view of it was taken. Take a new view, or a Snapshot() to keep the pixels.");
}

/// <summary>Reads a canvas's tiles in place, for as long as its <see cref="CanvasViewState"/> holds.</summary>
internal sealed class CanvasViewNode(TileGrid grid, CanvasViewState state) : GridSourceNode(grid)
{
    public CanvasViewState State { get; } = state;

    protected override Tile ComputeTile(int tx, int ty, RenderContext context)
    {
        State.ThrowIfStale();
        Tile tile;
        Tile? own = Volatile.Read(ref Grid.Tiles[(ty * Grid.TilesX) + tx]);
        if (own != null)
        {
            // A tile whose last reference is gone has left the canvas, which only a write or disposal does.
            tile = own.TryRetain() ? own : throw CanvasViewState.Stale();
        }
        else
        {
            tile = base.ComputeTile(tx, ty, context);
        }

        try
        {
            State.ThrowIfStale();
        }
        catch
        {
            tile.Release();
            throw;
        }

        GC.KeepAlive(Grid);
        return tile;
    }
}
