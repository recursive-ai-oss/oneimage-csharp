using OneImage.Svg.Dom;
using OneImage.Svg.Render;
using OneImage.Svg.Xml;

namespace OneImage.Svg;

/// <summary>A rectangle in SVG user units: <see cref="X"/> and <see cref="Y"/> are the top-left corner, y grows downward.</summary>
/// <param name="X">The left edge.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width, never negative.</param>
/// <param name="Height">The height, never negative.</param>
public readonly record struct SvgRect(double X, double Y, double Width, double Height)
{
    /// <summary>Gets the right edge, <see cref="X"/> plus <see cref="Width"/>.</summary>
    public double Right => X + Width;

    /// <summary>Gets the bottom edge, <see cref="Y"/> plus <see cref="Height"/>.</summary>
    public double Bottom => Y + Height;
}

/// <summary>The bounding box of an element, in the two spaces a host usually needs.</summary>
/// <param name="User">
/// The box in the element's user space, as SVG's <c>getBBox()</c> reports it: the element's own <c>transform</c> is not applied. For a shape,
/// <c>image</c> or text that is the coordinate system its geometry is written in; for a <c>g</c>, <c>a</c> or <c>switch</c> the union of its
/// children's boxes, each through the child's <c>transform</c>; for a <c>use</c> the referenced content's box moved by the use's <c>x</c> and
/// <c>y</c>; for an <c>svg</c> (nested or root) and a <c>symbol</c> instance the union in the coordinate system inside its <c>x</c>, <c>y</c> and
/// <c>viewBox</c> mapping, so a root <c>svg</c> with a <c>viewBox</c> reports <c>viewBox</c> units.
/// </param>
/// <param name="Viewport">
/// The same box with every transform applied (the element's own and its ancestors', and the <c>viewBox</c> mappings), as the smallest
/// upright rectangle that contains it, in the coordinates of the outermost <c>svg</c> viewport at its natural size (CSS pixels, origin at
/// the viewport's top-left corner). A host adds the position of the <c>svg</c> on its page, and any scale it draws at, to get
/// <c>getBoundingClientRect()</c>. For a container it is its user-space box transformed as a whole, not the union of its children's
/// viewport boxes, so a rotated group's rectangle is the bounds of its rotated box.
/// </param>
public readonly record struct SvgBox(SvgRect User, SvgRect Viewport);

/// <summary>An element that has a box; see <see cref="SvgElementBounds.Elements"/>.</summary>
/// <param name="Node">The element's document-node handle; see <see cref="SvgElementBounds"/>.</param>
/// <param name="Name">The element's local name, for example <c>rect</c>, <c>g</c>, <c>use</c>, <c>svg</c> or <c>text</c>.</param>
/// <param name="Id">The element's <c>id</c>, or <see langword="null"/> when it has none.</param>
public readonly record struct SvgBoundedElement(int Node, string Name, string? Id);

/// <summary>
/// The bounding boxes of the elements of an SVG document, for hosts that draw SVG inline and answer <c>getBBox()</c> and
/// <c>getBoundingClientRect()</c> for shapes, groups, images and text.
/// </summary>
/// <remarks>
/// <para>
/// The document is parsed and laid out once by <see cref="Load(ReadOnlyMemory{byte}, SvgFormat?, ImageLimits?, CancellationToken)"/>, with the
/// fonts, limits and languages of the <see cref="SvgFormat"/> given, so the boxes match what that format draws. Nothing is rasterized.
/// </para>
/// <para>
/// <b>What the box is.</b> As in SVG 2, the object bounding box: fill geometry only, with no stroke, markers, filter or clip. Boxes exist for
/// <c>rect</c>, <c>circle</c>, <c>ellipse</c>, <c>line</c>, <c>polyline</c>, <c>polygon</c>, <c>path</c>, <c>image</c>, <c>g</c>, <c>a</c>,
/// <c>switch</c>, <c>use</c>, <c>svg</c> (root and nested), the <c>symbol</c> a <c>use</c> instantiates, and <c>text</c>, <c>tspan</c>,
/// <c>textPath</c>. An <c>image</c> is its <c>x</c>, <c>y</c>, <c>width</c> and <c>height</c> rectangle (the picture's own size when they are
/// missing); an unreadable picture still has a box when width and height are given. A container is the union of what is drawn under it. Text
/// is the union of the text cells of its characters, not the glyph ink: each cell is the glyph's advance wide (including
/// <c>letter-spacing</c> and <c>textLength</c> adjustment) and as tall as the font's ascent plus descent, on the character's baseline; rotated
/// or path-following cells contribute the bounds of their rotated rectangles, and characters on a <c>textPath</c> beyond the end of the path
/// do not count.
/// </para>
/// <para>
/// Elements hidden by <c>visibility</c> or with <c>opacity</c> 0 have boxes, and count in their containers, as geometry does. Elements whose
/// <c>display</c> is <c>none</c>, whose conditional attributes fail, whose <c>transform</c> is singular, that sit in <c>defs</c> (or any other
/// content that is not drawn) and are not referenced by a <c>use</c>, have none, and an element with a <c>display: contents</c> style has none
/// of its own (its children report to the container around it). A shape with no geometry (a zero-size <c>rect</c>, an empty path) has none, and
/// a container with nothing under it has none. Elements inside <c>clipPath</c>, <c>mask</c>, <c>pattern</c>, <c>marker</c> and
/// <c>symbol</c>s that nothing references have none either. An element instantiated by several <c>use</c> elements reports its first instance;
/// the boxes of the <c>use</c> elements themselves cover each instance.
/// </para>
/// <para>
/// <b>Handles.</b> A node handle is the element's position in a pre-order walk of the document's SVG-namespace elements, with the root
/// <c>svg</c> element as 0. Elements of other namespaces (and their descendants) are not counted. A handle is only meaningful for the
/// document it came from.
/// </para>
/// </remarks>
public sealed class SvgElementBounds
{
    private readonly Dictionary<string, int> _ids;
    private readonly Dictionary<int, SvgBox> _boxes;

    private SvgElementBounds(Dictionary<string, int> ids, Dictionary<int, SvgBox> boxes, SvgBoundedElement[] elements)
    {
        _ids = ids;
        _boxes = boxes;
        Elements = elements;
    }

    /// <summary>Gets the elements that have a box, in document order.</summary>
    public IReadOnlyList<SvgBoundedElement> Elements { get; }

    /// <summary>Parses a document and measures its elements.</summary>
    /// <param name="svg">The document: SVG, or gzip-compressed SVG (<c>.svgz</c>).</param>
    /// <param name="format">
    /// The registration whose limits, languages and fonts apply (<see cref="SvgFormat.Limits"/>, <see cref="SvgFormat.Languages"/> and its
    /// <see cref="SvgFontOptions"/>). <see langword="null"/> uses <see cref="SvgFormat.Instance"/>: default limits and installed fonts.
    /// </param>
    /// <param name="limits">The image limits that bound gzip expansion; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    /// <returns>The measured document.</returns>
    /// <exception cref="ImageFormatException">The document is not well-formed SVG.</exception>
    /// <exception cref="ImageLimitException">The document exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static SvgElementBounds Load(ReadOnlyMemory<byte> svg, SvgFormat? format = null, ImageLimits? limits = null, CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream(svg.ToArray());
        return Load(ms, format, limits, cancellationToken);
    }

    /// <summary>Reads a document from a stream, from its current position to its end, and measures its elements; see <see cref="Load(ReadOnlyMemory{byte}, SvgFormat?, ImageLimits?, CancellationToken)"/>.</summary>
    /// <param name="source">The stream.</param>
    /// <param name="format">The registration whose limits, languages and fonts apply; <see langword="null"/> uses <see cref="SvgFormat.Instance"/>.</param>
    /// <param name="limits">The image limits that bound gzip expansion; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    /// <returns>The measured document.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ImageFormatException">The document is not well-formed SVG.</exception>
    /// <exception cref="ImageLimitException">The document exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static SvgElementBounds Load(Stream source, SvgFormat? format = null, ImageLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        format ??= SvgFormat.Instance;
        limits ??= ImageLimits.Default;
        SvgLimits svg = format.Limits;
        byte[] bytes = SvgSource.Read(source, svg, limits, 0, out _);
        XmlDocument xml = XmlParser.Parse(bytes, svg);
        SvgDocument doc = SvgDocument.Build(xml, svg);
        SvgScene scene = SceneBuilder.Build(doc, svg, cancellationToken, limits, format.Languages, format.Fonts, measureBoxes: true);

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var boxes = new Dictionary<int, SvgBox>();
        var elements = new List<SvgBoundedElement>();
        Dictionary<SvgElement, BoxRecord> records = scene.Boxes ?? [];

        // Pre-order numbering without recursion; the first element with an id owns it, as for the renderer.
        var stack = new Stack<SvgElement>();
        stack.Push(doc.Root);
        int next = 0;
        while (stack.Count > 0)
        {
            SvgElement e = stack.Pop();
            int node = next++;
            if (e.Id is { } id)
            {
                ids.TryAdd(id, node);
            }

            if (records.TryGetValue(e, out BoxRecord r))
            {
                boxes[node] = new SvgBox(new SvgRect(r.X, r.Y, r.W, r.H), new SvgRect(r.VX, r.VY, r.VW, r.VH));
                elements.Add(new SvgBoundedElement(node, e.Name, e.Id));
            }

            for (int i = e.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(e.Children[i]);
            }
        }

        return new SvgElementBounds(ids, boxes, [.. elements]);
    }

    /// <summary>Looks up the document-node handle of the element with an <c>id</c>.</summary>
    /// <param name="id">The id; the first element with it wins when a document repeats one.</param>
    /// <param name="node">The element's handle when found.</param>
    /// <returns><see langword="true"/> when an element has that id (it need not have a box).</returns>
    public bool TryGetNode(string id, out int node)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _ids.TryGetValue(id, out node);
    }

    /// <summary>Gets the box of the element with an <c>id</c>.</summary>
    /// <param name="id">The id.</param>
    /// <param name="box">The box when found.</param>
    /// <returns><see langword="false"/> when no element has the id, the element has no box (see the remarks of the type).</returns>
    public bool TryGetBox(string id, out SvgBox box)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_ids.TryGetValue(id, out int node))
        {
            return _boxes.TryGetValue(node, out box);
        }

        box = default;
        return false;
    }

    /// <summary>Gets the box of an element by its document-node handle.</summary>
    /// <param name="node">The handle, from <see cref="Elements"/> or <see cref="TryGetNode(string, out int)"/>, or counted the way the type's remarks describe.</param>
    /// <param name="box">The box when found.</param>
    /// <returns><see langword="false"/> when the handle is out of range or the element has no box.</returns>
    public bool TryGetBox(int node, out SvgBox box) => _boxes.TryGetValue(node, out box);
}
