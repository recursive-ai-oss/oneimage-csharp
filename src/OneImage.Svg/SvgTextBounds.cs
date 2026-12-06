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

/// <summary>The bounding box of a text content element after layout, in the two spaces a host usually needs.</summary>
/// <param name="User">
/// The box in the user space of the element, the coordinate system <c>text</c> positions its characters in (the element's own
/// <c>transform</c> is not applied): what SVG's <c>getBBox()</c> returns.
/// </param>
/// <param name="Viewport">
/// The same box with every transform applied (the element's own and its ancestors', and the root <c>viewBox</c> mapping), as the smallest
/// upright rectangle that contains it, in the coordinates of the outermost <c>svg</c> viewport at its natural size (CSS pixels, origin at
/// the viewport's top-left corner). A host adds the position of the <c>svg</c> on its page, and any scale it draws at, to get
/// <c>getBoundingClientRect()</c>.
/// </param>
public readonly record struct SvgTextBox(SvgRect User, SvgRect Viewport);

/// <summary>A text content element that has a box; see <see cref="SvgTextBounds.Elements"/>.</summary>
/// <param name="Node">The element's document-node handle; see <see cref="SvgTextBounds"/>.</param>
/// <param name="Name">The element's local name: <c>text</c>, <c>tspan</c>, <c>textPath</c>, <c>tref</c> or <c>a</c>.</param>
/// <param name="Id">The element's <c>id</c>, or <see langword="null"/> when it has none.</param>
public readonly record struct SvgTextElement(int Node, string Name, string? Id);

/// <summary>
/// The laid-out bounding boxes of the text in an SVG document, for hosts that draw SVG inline and answer <c>getBBox()</c> and
/// <c>getBoundingClientRect()</c> on <c>text</c>, <c>tspan</c> and <c>textPath</c> elements.
/// </summary>
/// <remarks>
/// <para>
/// The document is parsed and laid out once by <see cref="Load(ReadOnlyMemory{byte}, SvgFormat?, ImageLimits?, CancellationToken)"/>, with the
/// fonts, limits and languages of the <see cref="SvgFormat"/> given, so the boxes match what that format draws. Nothing is rasterized.
/// </para>
/// <para>
/// <b>What the box is.</b> As in SVG 2 for text, the box is the union of the text cells of the element's characters, not the glyph ink: each
/// character cell is the glyph's advance wide (including <c>letter-spacing</c> and <c>textLength</c> adjustment) and as tall as the font's
/// ascent plus descent, placed on the character's baseline. A <c>text</c> element's box covers all its characters; a <c>tspan</c>'s covers
/// its own and its descendants'. Characters hidden by <c>visibility</c> count, as geometry does; characters on a <c>textPath</c> beyond the
/// end of the path, and elements whose <c>display</c> is <c>none</c> or whose conditional attributes fail, do not. Rotated or path-following
/// cells contribute the bounds of their rotated rectangles. An element with no characters has no box.
/// </para>
/// <para>
/// An element with <c>opacity</c> 0 still has a box. Text that is never drawn (for example inside <c>defs</c> and not referenced by a
/// <c>use</c>) has none; text instantiated by several <c>use</c> elements reports its first instance.
/// </para>
/// <para>
/// <b>Handles.</b> A node handle is the element's position in a pre-order walk of the document's SVG-namespace elements, with the root
/// <c>svg</c> element as 0. Elements of other namespaces (and their descendants) are not counted. A handle is only meaningful for the
/// document it came from.
/// </para>
/// </remarks>
public sealed class SvgTextBounds
{
    private readonly Dictionary<string, int> _ids;
    private readonly Dictionary<int, SvgTextBox> _boxes;

    private SvgTextBounds(Dictionary<string, int> ids, Dictionary<int, SvgTextBox> boxes, SvgTextElement[] elements)
    {
        _ids = ids;
        _boxes = boxes;
        Elements = elements;
    }

    /// <summary>Gets the text content elements that have a box, in document order.</summary>
    public IReadOnlyList<SvgTextElement> Elements { get; }

    /// <summary>Parses a document and lays out its text.</summary>
    /// <param name="svg">The document: SVG, or gzip-compressed SVG (<c>.svgz</c>).</param>
    /// <param name="format">
    /// The registration whose limits, languages and fonts apply (<see cref="SvgFormat.Limits"/>, <see cref="SvgFormat.Languages"/> and its
    /// <see cref="SvgFontOptions"/>). <see langword="null"/> uses <see cref="SvgFormat.Instance"/>: default limits and installed fonts.
    /// </param>
    /// <param name="limits">The image limits that bound gzip expansion; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the layout.</param>
    /// <returns>The measured document.</returns>
    /// <exception cref="ImageFormatException">The document is not well-formed SVG.</exception>
    /// <exception cref="ImageLimitException">The document exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static SvgTextBounds Load(ReadOnlyMemory<byte> svg, SvgFormat? format = null, ImageLimits? limits = null, CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream(svg.ToArray());
        return Load(ms, format, limits, cancellationToken);
    }

    /// <summary>Reads a document from a stream, from its current position to its end, and lays out its text; see <see cref="Load(ReadOnlyMemory{byte}, SvgFormat?, ImageLimits?, CancellationToken)"/>.</summary>
    /// <param name="source">The stream.</param>
    /// <param name="format">The registration whose limits, languages and fonts apply; <see langword="null"/> uses <see cref="SvgFormat.Instance"/>.</param>
    /// <param name="limits">The image limits that bound gzip expansion; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the layout.</param>
    /// <returns>The measured document.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ImageFormatException">The document is not well-formed SVG.</exception>
    /// <exception cref="ImageLimitException">The document exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static SvgTextBounds Load(Stream source, SvgFormat? format = null, ImageLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        format ??= SvgFormat.Instance;
        limits ??= ImageLimits.Default;
        SvgLimits svg = format.Limits;
        byte[] bytes = SvgSource.Read(source, svg, limits, 0, out _);
        XmlDocument xml = XmlParser.Parse(bytes, svg);
        SvgDocument doc = SvgDocument.Build(xml, svg);
        SvgScene scene = SceneBuilder.Build(doc, svg, cancellationToken, limits, format.Languages, format.Fonts, measureText: true);

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var boxes = new Dictionary<int, SvgTextBox>();
        var elements = new List<SvgTextElement>();
        Dictionary<SvgElement, TextBoxRecord> records = scene.TextBoxes ?? [];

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

            if (records.TryGetValue(e, out TextBoxRecord r))
            {
                boxes[node] = new SvgTextBox(new SvgRect(r.X, r.Y, r.W, r.H), new SvgRect(r.VX, r.VY, r.VW, r.VH));
                elements.Add(new SvgTextElement(node, e.Name, e.Id));
            }

            for (int i = e.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(e.Children[i]);
            }
        }

        return new SvgTextBounds(ids, boxes, [.. elements]);
    }

    /// <summary>Looks up the document-node handle of the element with an <c>id</c>.</summary>
    /// <param name="id">The id; the first element with it wins when a document repeats one.</param>
    /// <param name="node">The element's handle when found.</param>
    /// <returns><see langword="true"/> when an element has that id (it need not be text).</returns>
    public bool TryGetNode(string id, out int node)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _ids.TryGetValue(id, out node);
    }

    /// <summary>Gets the box of the text content element with an <c>id</c>.</summary>
    /// <param name="id">The id.</param>
    /// <param name="box">The box when found.</param>
    /// <returns><see langword="false"/> when no element has the id, the element is not text, or it has no box (see the remarks of the type).</returns>
    public bool TryGetBox(string id, out SvgTextBox box)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_ids.TryGetValue(id, out int node))
        {
            return _boxes.TryGetValue(node, out box);
        }

        box = default;
        return false;
    }

    /// <summary>Gets the box of a text content element by its document-node handle.</summary>
    /// <param name="node">The handle, from <see cref="Elements"/> or <see cref="TryGetNode(string, out int)"/>, or counted the way the type's remarks describe.</param>
    /// <param name="box">The box when found.</param>
    /// <returns><see langword="false"/> when the handle is out of range, the element is not text, or it has no box.</returns>
    public bool TryGetBox(int node, out SvgTextBox box) => _boxes.TryGetValue(node, out box);
}
