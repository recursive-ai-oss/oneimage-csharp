namespace OneImage;

/// <summary>
/// The integer arithmetic of Normal source-over on 8-bit pixels (see <see cref="Image.Composite(Image, SrcOverArithmetic, int, int, float, bool, BlendMode, AlphaComposition)"/>,
/// the drawing calls and <see cref="Layers.DocumentOptions.SrcOverArithmetic"/>). It never changes any other blend mode, any pixel format that is not 8-bit RGB/RGBA, or linear-light blending.
/// </summary>
public enum SrcOverArithmetic
{
    /// <summary>
    /// The default: the result is the real-valued source-over (<c>out = src + dst · (1 − αs)</c> on premultiplied values) rounded half up to 8 bits, within 1 of exact.
    /// </summary>
    Rounded = 0,

    /// <summary>
    /// The shift form used by common 8-bit browser rasterizers, on premultiplied integers: with <c>sa</c> the source alpha (0..255) after opacity,
    /// <c>src = round(c · sa / 255)</c> for each color channel and <c>out = src + ((dst · (256 − sa)) &gt;&gt; 8)</c> for every channel including alpha,
    /// clamped to 255. The destination term is rounded down, so black with <c>sa</c> 3 over 200 gives 197 where the default gives 198.
    /// <para>
    /// <b>Where it applies.</b> Straight RGBA over straight RGBA, straight RGBA over opaque RGB, and premultiplied RGBA over premultiplied RGBA, all 8-bit, Normal blend,
    /// source-over, encoded (not linear) space. Every other combination uses <see cref="Rounded"/>. Straight pixels with alpha below 255 are premultiplied with
    /// rounding, composed, and divided by the result alpha with rounding; a source alpha of 0 leaves the pixel untouched.
    /// </para>
    /// <para>
    /// <b>Opacity and coverage.</b> <c>sa = (alpha · opacity16 + 32768) &gt;&gt; 16</c> with opacity as 16.16 fixed point. In drawing, a solid-color fill uses <c>sa = round(alpha · opacity · coverage)</c>;
    /// fully covered pixels follow the formula exactly (checked against a browser's canvas output over every source color, alpha and a spread of backdrops), while the partial coverage
    /// of antialiased edges is quantized by this library's rasterizer and is not claimed to match a browser's. Non-solid brushes use <see cref="Rounded"/>.
    /// </para>
    /// </summary>
    Shift = 1,
}

internal static class SrcOverArithmeticNames
{
    public static string Name(SrcOverArithmetic a) => a == SrcOverArithmetic.Shift ? "shift-256" : "rounded";

    public static bool IsDefined(SrcOverArithmetic a) => a is SrcOverArithmetic.Rounded or SrcOverArithmetic.Shift;
}
