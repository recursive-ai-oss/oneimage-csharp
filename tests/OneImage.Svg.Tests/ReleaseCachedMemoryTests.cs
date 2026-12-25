using System.Text;
using OneImage.Svg.Dom;
using OneImage.Svg.Render;
using OneImage.Svg.Xml;
using Xunit;

namespace OneImage.Svg.Tests;

/// <summary>Empties process-wide caches, so it runs alone.</summary>
[Collection(SvgSerial.Name)]
public class ReleaseCachedMemoryTests
{
    private const int Size = 600;

    [Fact]
    public async Task FilterBlocksAreLetGoAndRendersDoNotChange()
    {
        string svg = $"<svg {SvgRenderTests.Ns} viewBox='0 0 600 600'><filter id='f' x='-1' y='-1' width='3' height='3'><feGaussianBlur stdDeviation='30'/></filter>"
            + "<rect x='100' y='100' width='300' height='300' fill='teal' filter='url(#f)'/></svg>";
        XmlDocument xml = XmlParser.Parse(Encoding.UTF8.GetBytes(svg), SvgLimits.Default);
        SvgScene scene = SceneBuilder.Build(SvgDocument.Build(xml), SvgLimits.Default, CancellationToken.None);

        Rgba32[] Render()
        {
            var target = new SvgFilterTests.Capture(Size, Size);
            SceneRenderer.Render(scene, Size, Size, new ImageRect(0, 0, Size, Size), target, new SvgLimits(), CancellationToken.None);
            return target.Pixels;
        }

        Rgba32[] expected = Render();
        Assert.True(FilterBlockCache.HeldBytes > 0);
        ImageEngine.ReleaseCachedMemory();
        Assert.Equal(0, FilterBlockCache.HeldBytes);
        Assert.Equal(expected, Render());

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
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Assert.Equal(expected, Render()))));
        }
        finally
        {
            await stop.CancelAsync();
            await releasing;
        }
    }
}
