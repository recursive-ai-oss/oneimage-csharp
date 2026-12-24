using System.Numerics;

namespace OneImage.Metafile.Tests;

public sealed class MetafileCostTests
{
    private static byte[] Ellipses(int count)
    {
        var emf = new EmfBuilder().CreateBrush(1, 0, EmfBuilder.Rgb(255, 0, 0)).Select(1);
        for (int i = 0; i < count; i++)
        {
            emf.Ellipse(0, 0, 99, 99);
        }

        return emf.Build();
    }

    private static double Cost(byte[] emf, int size, MetafileLimits limits)
    {
        MetafileDocument doc = MetafileDocument.Parse(emf, new MetafileReadOptions { Limits = limits });
        RectD pic = doc.Info.PictureRectangle;
        Matrix3x2 whole = Matrix3x2.CreateTranslation((float)-pic.Left, (float)-pic.Top) * Matrix3x2.CreateScale((float)(size / pic.Width), (float)(size / pic.Height));
        return MetafilePaintCost.Check(doc, whole, size, size, new FontResolver(new MetafileFontOptions()), limits, default);
    }

    [Fact]
    public void PaintingTheSamePlaceAgainAndAgainIsRefusedBeforeDrawing()
    {
        var config = new ImageConfiguration().Add(new MetafileFormat());
        Image img = Image.Load(Ellipses(4000), new LoadOptions { Configuration = config }).Resize(width: 4000);
        ImageLimitException ex = Assert.Throws<ImageLimitException>(() => img.ToArray<Rgba32>());
        Assert.Contains("MaxPaintPasses", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PaintCostGrowsWithEveryShapeAndCanBeAllowed()
    {
        double one = Cost(Ellipses(1), 1000, MetafileLimits.Default);
        double ten = Cost(Ellipses(10), 1000, MetafileLimits.Default);
        Assert.InRange(ten, 9.9 * one, 10.1 * one);
        Assert.Throws<ImageLimitException>(() => Cost(Ellipses(2000), 1000, MetafileLimits.Default));
        Assert.True(Cost(Ellipses(2000), 1000, new MetafileLimits { MaxPaintPasses = 10_000 }) > 1e9);
    }
}
