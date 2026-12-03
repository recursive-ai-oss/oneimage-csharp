using System.Text.RegularExpressions;
using OneImage.Tests.Gif;

namespace OneImage.Tests.Tone;

/// <summary>Graph descriptors use lower-case snake_case names and lower-case enumerated values; Threshold's linear mode compares linear light.</summary>
public class DescriptorNamingTests
{
    private static Image Photo() => Image.FromPixels<Rgba32>(GifTestUtil.SyntheticPhoto(48, 36), 48, 36).ConvertTo(PixelFormat.Rgb8);

    [Fact]
    public void EveryNodeNameParameterAndEnumeratedValueIsLowerSnakeCase()
    {
        Rgba32[] pal = [new Rgba32(0, 0, 0, 255), new Rgba32(255, 255, 255, 255)];
        Image[] images =
        [
            Photo().AutoLevel(),
            Photo().AdaptiveThreshold(),
            Photo().Dither(pal, Dither.Bayer4x4),
            Photo().Dither(pal, Dither.Bayer4x4, fastMatch: false),
            Photo().Quantize(4, Dither.Atkinson),
            Photo().Quantize(4, Dither.None, QuantizeAlpha.Full, Quantizer.Octree),
            Photo().DetectEdges(EdgeDetector.Kirsch),
            Photo().ConvertColor(ColorProfile.Srgb, RenderingIntent.Perceptual),
            Photo().ConvertTo(PixelFormat.Rgba16),
            Photo().Threshold(0.3, linear: true),
            Photo().Resize(20, 20).Sharpen().Grayscale(),
            Photo().Grayscale().Invert().Gamma(1.2).Posterize(4),
            Photo().GaussianBlur(2).Median(1).Sobel(),
        ];
        var name = new Regex("^[a-z][a-z0-9_]*$");
        foreach (Image img in images)
        {
            foreach (string line in img.DescribeGraph().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                Match m = Regex.Match(line, @"^\s*([A-Za-z_][A-Za-z0-9_]*)\((.*)\) ->");
                Assert.True(m.Success, line);
                Assert.Matches(name, m.Groups[1].Value);
                foreach (Match p in Regex.Matches(m.Groups[2].Value, @"([A-Za-z_][A-Za-z0-9_]*)="))
                {
                    Assert.Matches(name, p.Groups[1].Value);
                }

                foreach (Match v in Regex.Matches(m.Groups[2].Value, @"=([A-Za-z][A-Za-z0-9]*)"))
                {
                    string s = v.Groups[1].Value;
                    Assert.True(s is "True" or "False" || s.All(ch => !char.IsAsciiLetterUpper(ch)) || s.All(ch => !char.IsAsciiLetterLower(ch)), $"{s} in {line}");
                }
            }
        }
    }

    [Fact]
    public void LinearThresholdComparesLinearLightWithTheLevelAsGiven()
    {
        // sRGB 128 is linear 0.2158: below a linear level of 0.25 and above one of 0.2.
        Image gray = Image.FromPixels<Rgba32>([new Rgba32(128, 128, 128, 255)], 1, 1);
        Assert.Equal(0, gray.Threshold(0.25, linear: true).ToArray<Rgba32>()[0].R);
        Assert.Equal(255, gray.Threshold(0.20, linear: true).ToArray<Rgba32>()[0].R);
        // Encoded comparison is unchanged: 128/255 = 0.502.
        Assert.Equal(255, gray.Threshold(0.5).ToArray<Rgba32>()[0].R);
        Assert.Equal(0, gray.Threshold(0.51).ToArray<Rgba32>()[0].R);
    }
}
