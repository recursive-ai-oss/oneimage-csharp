using System.Numerics;
using OneImage.Svg.Dom;
using OneImage.Text;
using OneImage.Text.Fonts;
using Path = OneImage.Drawing.Path;

namespace OneImage.Svg.Render;

// Text in color fonts: COLR version 1 paint graphs, OpenType SVG glyph documents and CBDT/sbix bitmaps take the place of the plain outline.
internal sealed partial class SceneBuilder
{
    private readonly Dictionary<(FontFace, int), SvgDocument?> _glyphDocuments = [];
    private readonly Dictionary<(FontFace, int, int), SvgScene?> _glyphScenes = [];
    private readonly Dictionary<(FontFace, int, int), RasterSource?> _glyphRasters = [];

    private static Affine FromMatrix(in Matrix3x2 m) => new(m.M11, m.M12, m.M21, m.M22, m.M31, m.M32);

    private static bool HasPictureGlyphs(FontFace face) => face.Bitmaps is not null || face.SvgGlyphs is not null || face.Color is { HasPaintGraphs: true };

    /// <summary>
    /// Draws a cluster from its color glyphs when its font has any for it: a paint graph first, then an SVG document, then a bitmap. Returns false
    /// (nothing added) when the cluster has none and is drawn from its outline.
    /// </summary>
    private bool TryAddColorGlyphs(Placed p, SpanPaint sp, Affine ctm, Path? clip, List<(TSpan, RNode)> into)
    {
        FontFace face = p.Font.Face.Data;
        if (!HasPictureGlyphs(face))
        {
            return false;
        }

        (int glyph, Matrix3x2 matrix)[] placements = p.Cluster.GetGlyphPlacements(p.Upright);
        bool any = false;
        Affine toScene = ctm.Multiply(p.Matrix);
        Rgba32 foreground = sp.HasFill && sp.FillServer is null ? sp.FillColor : new Rgba32(0, 0, 0, 255);
        foreach ((int glyph, Matrix3x2 m) in placements)
        {
            RNode? node = null;
            if (face.Color is { HasPaintGraphs: true } colors && colors.GetProgram(glyph) is { } program)
            {
                Affine ctmGlyph = toScene.Multiply(FromMatrix(m));
                (double x0, double y0, double x1, double y1) = ctmGlyph.TransformRect(-face.UnitsPerEm, -face.UnitsPerEm, 2 * face.UnitsPerEm, 2 * face.UnitsPerEm);
                node = new RColorGlyph { Face = face, GlyphId = glyph, Program = program, Ctm = ctmGlyph, Foreground = foreground, Clip = clip };
                Bound(node, x0, y0, x1, y1, clip);
            }
            else if (face.SvgGlyphs is not null && SvgGlyph(face, glyph, m, toScene, clip) is { } svgNode)
            {
                node = svgNode;
            }
            else if (face.Bitmaps is not null && BitmapGlyph(p, face, glyph, m, toScene, clip) is { } bitmapNode)
            {
                node = bitmapNode;
            }

            if (node is not null)
            {
                into.Add((p.Span, node));
                any = true;
                _hasContent = true;
            }
        }

        return any;
    }

    private static void Bound(RNode node, double x0, double y0, double x1, double y1, Path? clip)
    {
        node.ContentX1 = x1;
        node.ContentY1 = y1;
        node.X0 = x0 - 1;
        node.Y0 = y0 - 1;
        node.X1 = x1 + 1;
        node.Y1 = y1 + 1;
        if (clip is not null)
        {
            System.Drawing.RectangleF cb = clip.Bounds;
            node.X0 = Math.Max(node.X0, cb.Left - 1);
            node.Y0 = Math.Max(node.Y0, cb.Top - 1);
            node.X1 = Math.Min(node.X1, cb.Right + 1);
            node.Y1 = Math.Min(node.Y1, cb.Bottom + 1);
            if (node.X0 > node.X1)
            {
                node.X1 = node.X0;
            }

            if (node.Y0 > node.Y1)
            {
                node.Y1 = node.Y0;
            }
        }
    }

    // ---- bitmaps (CBDT/CBLC, sbix) ----

    private RImage? BitmapGlyph(Placed p, FontFace face, int glyph, in Matrix3x2 m, Affine toScene, Path? clip)
    {
        if (face.Bitmaps is not { } bitmaps || !bitmaps.TryGet(glyph, out BitmapGlyph picture))
        {
            return null;
        }

        (FontFace, int, int) key = (face, glyph, picture.PixelsPerEm);
        if (!_glyphRasters.TryGetValue(key, out RasterSource? raster))
        {
            raster = null;
            _budget.ImageBytes += picture.Data.Length;
            if (_budget.ImageBytes > _limits.MaxTotalImageBytes)
            {
                throw new ImageLimitException($"The embedded images of the document are larger than {_limits.MaxTotalImageBytes} bytes in total.");
            }

            if (picture.Data.Length <= _limits.MaxImageBytes)
            {
                try
                {
                    raster = new RasterSource(Image.Load(picture.Data, new LoadOptions { Limits = _imageLimits }));
                }
                catch (ImageFormatException)
                {
                    // A picture that does not decode: the glyph draws nothing.
                }
            }

            _glyphRasters[key] = raster;
        }

        if (raster is null)
        {
            return null;
        }

        double iw = raster.Image.Width;
        double ih = raster.Image.Height;
        double scale = m.M11 * face.UnitsPerEm / picture.PixelsPerEm;
        // sbix offsets are measured from the lower left corner of the glyph's outline, CBDT bearings from the glyph origin.
        float originX = 0;
        float originY = 0;
        if (picture.BoundsRelative && face.GetOutline(glyph) is { IsEmpty: false } outline)
        {
            (originX, originY, _, _) = outline.ControlBox();
            originX = originX * picture.PixelsPerEm / face.UnitsPerEm;
            originY = originY * picture.PixelsPerEm / face.UnitsPerEm;
        }

        double top = picture.AnchorIsTop ? picture.Anchor : picture.Anchor + originY + ih;
        var local = new Affine(scale, 0, 0, scale, m.M31 + ((picture.Left + originX) * scale), m.M32 - (top * scale));
        Affine full = toScene.Multiply(local);
        if (!full.IsFinite || Math.Abs(full.A) > Coord.Limit || Math.Abs(full.D) > Coord.Limit || Math.Abs(full.E) > Coord.Limit || Math.Abs(full.F) > Coord.Limit)
        {
            return null;
        }

        (int tw, int th) = ImageRenderer.SampleSize(raster.Image.Width, raster.Image.Height, full, pixelated: false, sampleDirectly: true);
        CountPixels(raster, tw, th);

        (double x0, double y0, double x1, double y1) = full.TransformRect(0, 0, iw, ih);
        var node = new RImage { Width = iw, Height = ih, Ctm = full, Raster = raster, Clip = clip, Opacity = 1, SampleDirectly = true };
        Bound(node, x0, y0, x1, y1, clip);
        return node;
    }

    // ---- OpenType SVG glyphs ----

    private RImage? SvgGlyph(FontFace face, int glyph, in Matrix3x2 m, Affine toScene, Path? clip)
    {
        if (face.SvgGlyphs is not { } glyphs || !glyphs.TryGet(glyph, out ReadOnlyMemory<byte> document, out int documentKey))
        {
            return null;
        }

        int upem = face.UnitsPerEm;
        (FontFace, int, int) key = (face, documentKey, glyph);
        if (!_glyphScenes.TryGetValue(key, out SvgScene? scene))
        {
            scene = LoadGlyphScene(face, documentKey, document, glyph, upem);
            _glyphScenes[key] = scene;
        }

        if (scene is null || !scene.HasContent)
        {
            return null;
        }

        // The glyph's own space has y pointing down; its scene is drawn with the origin moved to (upem, 2 upem) so that the part above the
        // baseline and left of the origin stays inside the picture's rectangle.
        Matrix3x2 down = Matrix3x2.CreateScale(1, -1) * m;
        Affine full = toScene.Multiply(FromMatrix(down)).Multiply(Affine.Translate(-GlyphOriginX(upem), -GlyphOriginY(upem)));
        if (!full.IsFinite || Math.Abs(full.A) > Coord.Limit || Math.Abs(full.D) > Coord.Limit || Math.Abs(full.E) > Coord.Limit || Math.Abs(full.F) > Coord.Limit)
        {
            return null;
        }

        (double x0, double y0, double x1, double y1) = full.TransformRect(0, 0, scene.Width, scene.Height);
        var node = new RImage { Width = scene.Width, Height = scene.Height, Ctm = full, Nested = scene, Clip = clip, Opacity = 1 };
        Bound(node, x0, y0, x1, y1, clip);
        return node;
    }

    private static double GlyphOriginX(int upem) => upem;

    private static double GlyphOriginY(int upem) => 2.0 * upem;

    private SvgScene? LoadGlyphScene(FontFace face, int documentKey, ReadOnlyMemory<byte> data, int glyph, int upem)
    {
        if (_imageDepth >= _limits.MaxImageDepth)
        {
            throw new ImageLimitException($"Images are nested more than {_limits.MaxImageDepth} deep.");
        }

        try
        {
            if (!_glyphDocuments.TryGetValue((face, documentKey), out SvgDocument? doc))
            {
                _budget.ImageBytes += data.Length;
                if (_budget.ImageBytes > _limits.MaxTotalImageBytes)
                {
                    throw new ImageLimitException($"The embedded images of the document are larger than {_limits.MaxTotalImageBytes} bytes in total.");
                }

                using var stream = new MemoryStream(data.ToArray(), writable: false);
                byte[] bytes = SvgSource.Read(stream, _limits, _imageLimits, 0, out _);
                doc = SvgDocument.Build(Xml.XmlParser.Parse(bytes, _limits), _limits);
                _glyphDocuments[(face, documentKey)] = doc;
            }

            return doc is null ? null : new SceneBuilder(doc, _limits, _imageLimits, _languages, _imageDepth + 1, _budget, _fonts, _cancel).BuildGlyph(glyph, upem);
        }
        catch (ImageFormatException)
        {
            _glyphDocuments[(face, documentKey)] = null;
            return null;
        }
    }

    // The scene of one glyph of an OpenType SVG document: the element with id "glyph<id>" drawn in font units with the origin at (upem, 2 upem).
    private SvgScene BuildGlyph(int glyphId, int upem)
    {
        SvgElement root = _doc.Root;
        _rootFontSize = _fonts.MediumFontSize;
        SvgStyle st = SvgStyle.Compute(root, SvgStyle.WithMediumFontSize(_fonts.MediumFontSize), _rootFontSize);
        // A document of one glyph may carry the glyph id on its root element, whose children are then the glyph.
        IReadOnlyList<SvgElement> kids = root.Children;
        if (_doc.Ids.TryGetValue("glyph" + glyphId.ToString(System.Globalization.CultureInfo.InvariantCulture), out SvgElement? element) && !ReferenceEquals(element, root))
        {
            var chain = new List<SvgElement>();
            for (SvgElement? a = element.Parent; a is not null && !ReferenceEquals(a, root); a = a.Parent)
            {
                chain.Add(a);
            }

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                st = SvgStyle.Compute(chain[i], st, _rootFontSize);
            }

            kids = [element];
        }

        double extent = 4.0 * upem;
        var top = new List<RNode>();
        var stack = new Stack<Frame>();
        stack.Push(new Frame { Kids = kids, Style = st, Ctm = Affine.Translate(GlyphOriginX(upem), GlyphOriginY(upem)), Vp = new Viewport(upem, upem), Clip = null, Out = top, Layer = null, LayerParent = top, LayerDepth = 0, Deco = null });
        Run(stack);
        return new SvgScene(extent, extent, [.. top], _hasContent);
    }
}
