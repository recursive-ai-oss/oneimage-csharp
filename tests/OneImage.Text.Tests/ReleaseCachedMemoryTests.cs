namespace OneImage.Text.Tests;

/// <summary>Empties process-wide caches, so it runs alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ReleaseCachedMemorySerial
{
    public const string Name = "release cached memory";
}

[Collection(ReleaseCachedMemorySerial.Name)]
public sealed class ReleaseCachedMemoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oneimage-release-" + Guid.NewGuid().ToString("N"));

    public ReleaseCachedMemoryTests()
    {
        Directory.CreateDirectory(_root);
        File.Copy(TestFonts.PathOf(TestFonts.Regular), Path.Combine(_root, "NotoSans-Regular.ttf"));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static Rgba32[] Draw(Font font)
    {
        using var canvas = new Canvas(600, 120, PixelFormat.Rgba8);
        canvas.DrawText("Release, then draw again: fi AV To.", new TextOptions(font), new Rgba32(0, 0, 0, 255));
        return canvas.Snapshot().ToArray<Rgba32>();
    }

    [Fact]
    public async Task FontsAndTextSurviveReleasesFromAnotherThread()
    {
        var set = new SystemFontSet([_root]);
        Font font = set.CreateFont("Noto Sans", 24);
        Rgba32[] expected = Draw(font);
        set.ReleaseLoadedFonts();
        Assert.Equal(0, set.LoadedFileCount);
        Assert.Equal(expected, Draw(font));
        Assert.Equal(expected, Draw(set.CreateFont("Noto Sans", 24)));

        using var stop = new CancellationTokenSource();
        Task releasing = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    ImageEngine.ReleaseCachedMemory();
                    set.ReleaseLoadedFonts();
                }
            },
            TaskCreationOptions.LongRunning);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => Assert.Equal(expected, Draw(set.CreateFont("Noto Sans", 24))))));
        }
        finally
        {
            await stop.CancelAsync();
            await releasing;
        }
    }
}
