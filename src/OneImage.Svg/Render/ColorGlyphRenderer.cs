using OneImage.Drawing;
using OneImage.Text.Layout;
using Path = OneImage.Drawing.Path;

namespace OneImage.Svg.Render;

/// <summary>A COLR version 1 glyph: painted from its paint graph at the scale it is drawn at.</summary>
internal sealed class RColorGlyph : RNode
{
    public required OneImage.Text.Fonts.FontFace Face { get; init; }

    public required int GlyphId { get; init; }

    public required OneImage.Text.Fonts.ColrProgram Program { get; init; }

    /// <summary>Maps the glyph's font units (y up) to scene space.</summary>
    public required Dom.Affine Ctm { get; init; }

    /// <summary>The color the graph's foreground entries take (the text fill).</summary>
    public Rgba32 Foreground { get; init; }

    public Path? Clip { get; init; }
}

/// <summary>Draws <see cref="RColorGlyph"/> nodes through the text package's paint-graph painter.</summary>
internal static class ColorGlyphRenderer
{
    public static void Draw(Canvas canvas, RColorGlyph g, Dom.Affine dev)
    {
        Dom.Affine full = dev.Multiply(g.Ctm);
        if (!full.IsFinite || !dev.IsFinite)
        {
            return;
        }

        var glyph = new ColorGlyph(g.Face, g.GlyphId, g.Program, full.ToMatrix3x2(), 0, Path.Empty);
        if (ColrPainter.TryCreateFill(glyph, Brush.Solid(g.Foreground), out Brush brush, out Path area))
        {
            canvas.Fill(brush, area, antialias: true, clip: g.Clip?.Transform(dev.ToMatrix3x2()));
        }
    }
}
