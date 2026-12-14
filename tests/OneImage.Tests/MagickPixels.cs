using ImageMagick;

namespace OneImage.Tests;

/// <summary>Reads raw pixels into a Magick image. The netstandard build of Magick.NET (used on net8.0) has no constructor taking pixel settings, so both frameworks go through <c>ReadPixels</c>.</summary>
internal static class MagickPixels
{
    public static MagickImage Create(byte[] pixels, PixelReadSettings settings)
    {
        var image = new MagickImage();
        image.ReadPixels(pixels, settings);
        return image;
    }
}
