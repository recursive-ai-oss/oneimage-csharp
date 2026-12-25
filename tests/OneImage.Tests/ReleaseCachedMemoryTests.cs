using System.Security.Cryptography;
using OneImage.Codecs;
using OneImage.Drawing;

namespace OneImage.Tests;

/// <summary>Empties process-wide pools and caches, so it runs alone.</summary>
[Collection(MemoryMeasurement.Name)]
public class ReleaseCachedMemoryTests
{
    private const int Width = 1100;
    private const int Height = 900;

    private static byte[] Encoded(IImageFormat format)
    {
        var pixels = new Rgba32[Width * Height];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                pixels[(y * Width) + x] = new Rgba32((byte)x, (byte)y, (byte)((x * y) >> 7), 255);
            }
        }

        using var canvas = new Canvas(Width, Height, PixelFormat.Rgba8);
        canvas.CopyFrom<Rgba32>(pixels, new ImageRect(0, 0, Width, Height));
        var stream = new MemoryStream();
        canvas.Snapshot().Save(stream, format);
        return stream.ToArray();
    }

    private static readonly Lazy<byte[][]> Sources = new(() =>
        [Encoded(PngFormat.Instance), Encoded(JpegFormat.Instance), Encoded(WebPFormat.Instance), Encoded(TiffFormat.Instance), Encoded(GifFormat.Instance)]);

    // Decoding, resampling, drawing and encoding: most of what keeps memory for the next call.
    private static string Work(int source)
    {
        Image image = Image.Load(Sources.Value[source]);
        Image small = image.Resize(width: 400 + source);
        var output = new MemoryStream();
        small.Save(output, JpegFormat.Instance);
        small.Save(output, PngFormat.Instance);
        using Canvas canvas = small.ToCanvas();
        canvas.Fill(new Rgba32(200, 30, 60, 128), OneImage.Drawing.Path.Ellipse(200, 150, 180, 120));
        output.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(canvas.Snapshot().ToArray<Rgba32>().AsSpan()));
        output.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(image.ToArray<Rgba32>().AsSpan()));
        return Convert.ToHexString(SHA256.HashData(output.ToArray()));
    }

    [Fact]
    public void ThePoolsAndTheTileCacheAreEmptyAndResultsDoNotChange()
    {
        string[] before = [.. Enumerable.Range(0, 5).Select(Work)];
        Assert.True(PooledTileStore.Instance.PooledBytes > 0);

        ImageEngine.ReleaseCachedMemory();

        Assert.Equal(0, PooledTileStore.Instance.PooledBytes);
        Assert.Equal(0, FloatScratch.PooledBytes);
        Assert.Equal(0, TileCache.Global.Bytes);
        Assert.Equal(0, TileCache.Streaming.Bytes);
        Assert.Equal(before, Enumerable.Range(0, 5).Select(Work));
        Assert.True(PooledTileStore.Instance.PooledBytes > 0); // pooling goes on
    }

    [Fact]
    public void SpillTilesThatDieAfterAReleaseAreNotCountedAsResident()
    {
        using var store = new SpillTileStore(4 << 20, System.IO.Path.GetTempPath(), long.MaxValue);
        for (int round = 0; round < 3; round++)
        {
            var tiles = new Tile[64];
            for (int i = 0; i < tiles.Length; i++)
            {
                tiles[i] = Tile.Rent(Tile.ByteSize(PixelFormat.Rgba8), clear: true, store);
                tiles[i].Seal();
            }

            ImageEngine.ReleaseCachedMemory();
            foreach (Tile tile in tiles)
            {
                tile.Release();
            }

            Assert.Equal(0, store.Statistics.ResidentBytes);
        }

        Assert.Equal(0, store.Statistics.TilesWritten); // 4 MiB of live tiles at most: nothing had to go to disk
    }

    [Fact]
    public void LargeScratchArraysAreLetGoToo()
    {
        var pool = Assert.IsType<ReleasablePool<byte>>(Pools<byte>.Pool);
        byte[] large = pool.Rent(3_000_000);
        Assert.Equal(1 << 22, large.Length);
        pool.Return(large);
        Assert.True(pool.PooledElements >= large.Length);

        ImageEngine.ReleaseCachedMemory();

        Assert.Equal(0, pool.PooledElements);
        byte[] next = pool.Rent(3_000_000);
        Assert.NotSame(large, next);
        pool.Return(next);
        Assert.Equal(next.Length, pool.PooledElements);
    }

    [Fact]
    public void LargeArraysNobodyNeedsGoAfterAWhile()
    {
        var pool = new ReleasablePool<byte>(64 << 20); // a pool of its own: collections look at it too, but within the interval
        long start = Environment.TickCount64;
        byte[][] large = [.. Enumerable.Range(0, 4).Select(_ => pool.Rent(1 << 20))];
        foreach (byte[] array in large)
        {
            pool.Return(array);
        }

        pool.Age(start + 1000); // too soon to look
        pool.Age(start + 40_000); // the first look: they came back since the pool was made
        Assert.Equal(4 << 20, pool.PooledElements);

        pool.Return(pool.Rent(1 << 20)); // one of them is still in use
        pool.Age(start + 80_000);
        Assert.Equal(1 << 20, pool.PooledElements);

        pool.Age(start + 120_000);
        Assert.Equal(0, pool.PooledElements);
    }

    [Fact]
    public void WhatWasMadeBeforeAReleaseDoesNotRefillThePool()
    {
        var canvas = new Canvas(1000, 1000, PixelFormat.Rgba8);
        canvas.Clear(new Rgba32(1, 2, 3, 255));
        ImageEngine.ReleaseCachedMemory();
        Assert.Equal(new Rgba32(1, 2, 3, 255), canvas[999, 999]);
        canvas.Dispose();
        Assert.Equal(0, PooledTileStore.Instance.PooledBytes);
    }

    [Fact]
    public void AnotherThreadsWorkingMemoryIsLetGo()
    {
        using var kept = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        WeakReference? weak = null;
        var thread = new Thread(() =>
        {
            weak = Keep();
            kept.Set();
            released.Wait(); // the thread stays alive: only the release can have emptied its slot
        });
        thread.Start();
        kept.Wait();
        ImageEngine.ReleaseCachedMemory();
        GC.Collect();
        Assert.False(weak!.IsAlive);
        released.Set();
        thread.Join();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Keep()
        {
            var sink = new System.Buffers.ArrayBufferWriter<byte>();
            OneImage.Compression.Deflater coder = OneImage.Compression.CodecCache.RentDeflater(sink, 6, zlib: true);
            OneImage.Compression.CodecCache.Return(coder);
            return new WeakReference(coder);
        }
    }

    [Fact]
    public async Task ReleasingWhileOtherThreadsDecodeChangesNothing()
    {
        string[] expected = [.. Enumerable.Range(0, 5).Select(Work)];
        using var stop = new CancellationTokenSource();
        Task releasing = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    ImageEngine.ReleaseCachedMemory();
                    Thread.Sleep(1);
                }
            },
            TaskCreationOptions.LongRunning);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Assert.Equal(expected[i % 5], Work(i % 5)))));
        }
        finally
        {
            await stop.CancelAsync();
            await releasing;
        }
    }
}
