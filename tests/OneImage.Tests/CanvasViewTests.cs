using OneImage.Drawing;

namespace OneImage.Tests;

[Collection(MemoryMeasurement.Name)]
public class CanvasViewTests
{
    private static readonly Rgba32 A = new(10, 200, 30, 255);
    private static readonly Rgba32 B = new(220, 20, 90, 255);

    private static Canvas Painted(Rgba32 color, int width = 500, int height = 150)
    {
        var canvas = new Canvas(width, height, PixelFormat.Rgba8);
        canvas.Fill(color);
        return canvas;
    }

    private static Rgba32[] OntoWhite(Image layer)
    {
        using var target = new Canvas(600, 200, PixelFormat.Rgba8);
        target.Fill(new Rgba32(255, 255, 255, 255));
        target.Fill(Brush.FromImage(layer, ImageSampling.Nearest, null, 20, 10, null, false), OneImage.Drawing.Path.Rectangle(20, 10, layer.Width, layer.Height), opacity: 0.5f);
        return target.Snapshot().ToArray<Rgba32>();
    }

    [Fact]
    public void AViewReadsAndCompositesLikeASnapshot()
    {
        using Canvas layer = Painted(A);
        layer.Fill(B, OneImage.Drawing.Path.Ellipse(250, 70, 200, 60));
        Image view = layer.AsImage();
        Assert.Equal(layer.Snapshot().ToArray<Rgba32>(), view.ToArray<Rgba32>());
        Assert.Equal(OntoWhite(layer.Snapshot()), OntoWhite(view));
        Assert.Equal(view.ToArray<Rgba32>(), layer.AsImage().ToArray<Rgba32>()); // reading writes nothing
    }

    public static TheoryData<string> Writes => ["copy", "indexer", "fill", "linear fill", "clip", "lock", "staged lock", "dispose"];

    [Theory]
    [MemberData(nameof(Writes))]
    public void AfterAWriteOrDisposalTheViewThrows(string write)
    {
        var canvas = new Canvas(300, 300, write == "linear fill" ? PixelFormat.Rgba16 : PixelFormat.Rgba8);
        canvas.Fill(A);
        Image view = canvas.AsImage();
        Image derived = view.Resize(width: 100);
        Brush brush = Brush.FromImage(view);
        OntoWhite(view);
        view.ToArray<Rgba32>();

        switch (write)
        {
            case "copy": canvas.CopyFrom<Rgba32>([B], new ImageRect(0, 0, 1, 1)); break;
            case "indexer": canvas[299, 299] = B; break;
            case "fill": canvas.Fill(B, OneImage.Drawing.Path.Rectangle(5, 5, 9, 9)); break;
            case "linear fill": canvas.Fill(new Rgba32(1, 2, 3, 100), OneImage.Drawing.Path.Rectangle(5, 5, 9, 9), linear: true); break;
            case "clip": canvas.Clip(OneImage.Drawing.Path.Rectangle(5, 5, 9, 9), i => i.Invert()); break;
            case "lock":
                using (canvas.Lock<Rgba32>(new ImageRect(0, 0, 10, 10), LockAccess.ReadWrite)) { }
                break;
            case "staged lock":
                using (canvas.Lock<Rgba32>(new ImageRect(100, 100, 100, 100), LockAccess.Write)) { }
                break;
            default: canvas.Dispose(); break;
        }

        Assert.Throws<ImageOperationException>(() => view.ToArray<Rgba32>());
        Assert.Throws<ImageOperationException>(() => view.ToArray<Rgba32>());
        Assert.Throws<ImageOperationException>(() => derived.ToArray<Rgba32>());
        Assert.Throws<ImageOperationException>(() => OntoWhite(view));
        using var other = new Canvas(300, 300, PixelFormat.Rgba8);
        Assert.Throws<ImageOperationException>(() => other.Fill(brush, OneImage.Drawing.Path.Rectangle(0, 0, 50, 50)));
        if (write != "dispose")
        {
            canvas.AsImage().ToArray<Rgba32>();
            canvas.Dispose();
        }
    }

    [Fact]
    public void ACanvasCannotBePaintedWithItsOwnView()
    {
        using Canvas canvas = Painted(A);
        Assert.Throws<ImageOperationException>(() => canvas.Fill(Brush.FromImage(canvas.AsImage()), OneImage.Drawing.Path.Rectangle(0, 0, 50, 50)));
    }

    [Theory]
    [InlineData(8)] // inside one tile: the lock writes the tile itself
    [InlineData(150)] // across tiles: the lock writes a copy, committed when disposed
    public void NoViewWhileAWriteLockIsOpen(int size)
    {
        using Canvas canvas = Painted(A);
        PixelLock<Rgba32> open = canvas.Lock<Rgba32>(new ImageRect(0, 0, size, size), LockAccess.Write);
        Assert.Throws<InvalidOperationException>(() => canvas.AsImage());
        using (canvas.Lock<Rgba32>(new ImageRect(0, 0, 8, 8), LockAccess.Read))
        {
        }

        open.Dispose();
        open.Dispose();
        canvas.AsImage().ToArray<Rgba32>();
    }

    [Fact]
    public void ReadsOnOtherThreadsGiveTheViewedPixelsOrThrow()
    {
        var rect = new ImageRect(0, 0, 640, 640);
        int good = 0, refused = 0;
        for (int round = 0; round < 60; round++)
        {
            Canvas canvas = Painted(A, 640, 640);
            Image view = canvas.AsImage();
            using var go = new ManualResetEventSlim();
            Task[] readers = [.. Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(
                () =>
                {
                    var pixels = new Rgba32[640 * 640];
                    go.Wait();
                    for (int i = 0; i < 4; i++)
                    {
                        try
                        {
                            view.CopyPixelsTo<Rgba32>(pixels, rect);
                            Assert.Equal(-1, pixels.AsSpan().IndexOfAnyExcept(A));
                            Interlocked.Increment(ref good);
                        }
                        catch (ImageOperationException)
                        {
                            Interlocked.Increment(ref refused);
                        }
                    }
                },
                TaskCreationOptions.LongRunning))];
            go.Set();
            Thread.SpinWait(round * 3000);
            if (round % 2 == 0)
            {
                canvas.Fill(B); // in place, unless a reader holds the tile
            }

            canvas.Dispose();
            using Canvas another = Painted(B, 640, 640); // takes the tiles the first one gave back
            Task.WaitAll(readers);
        }

        Assert.Equal(60 * 12, good + refused);
        Assert.True(refused > 0);
    }

    [Fact]
    public void DisposingAViewedCanvasReturnsItsTilesAtOnce()
    {
        var canvas = new Canvas(1000, 1000, PixelFormat.Rgba8);
        canvas.Fill(A);
        OntoWhite(canvas.AsImage());
        Image view = canvas.AsImage();
        view.ToArray<Rgba32>();
        long returned = Tile.ReturnedCount;
        canvas.Dispose();
        Assert.True(Tile.ReturnedCount - returned >= 64);
        GC.KeepAlive(view);
    }
}
