namespace OneImage.Svg;

/// <summary>
/// Bounds on what one SVG document may cost. Every bound is checked while reading, before the memory it guards is
/// allocated, and a document that exceeds one fails with <see cref="ImageLimitException"/>.
/// These apply together with the <see cref="ImageLimits"/> of the load call (pixels per frame, dimension, expansion ratio).
/// </summary>
public sealed class SvgLimits
{
    /// <summary>Gets the default limits.</summary>
    public static SvgLimits Default { get; } = new();

    /// <summary>
    /// Gets the largest document in bytes: the file itself, and the decompressed size of a gzip-compressed (<c>.svgz</c>) file.
    /// Default 32 MiB.
    /// </summary>
    public int MaxDocumentBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>Gets the largest number of elements. Default 500,000.</summary>
    public int MaxElements { get; init; } = 500_000;

    /// <summary>Gets the deepest element nesting. Default 256.</summary>
    public int MaxDepth { get; init; } = 256;

    /// <summary>Gets the largest number of attributes (namespace declarations included) on one element. Default 512.</summary>
    public int MaxAttributesPerElement { get; init; } = 512;

    /// <summary>Gets the longest element, attribute or prefix name in characters. Default 256.</summary>
    public int MaxNameLength { get; init; } = 256;

    /// <summary>Gets how many namespace declarations may be in scope at once. Default 256.</summary>
    public int MaxNamespaceBindings { get; init; } = 256;

    /// <summary>Gets how many bytes of a file are examined to find the root element's start tag when only the size is wanted. A start tag that does not end inside the window fails with <see cref="ImageLimitException"/>. Default 1 MiB.</summary>
    public int MaxRootTagScanBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Gets how many elements one render tree may instantiate in total, counting every copy made by <c>use</c>. A document whose
    /// references multiply past this (nested <c>use</c> fan-out) fails with <see cref="ImageLimitException"/> before the copies are drawn. Default 500,000.
    /// </summary>
    public int MaxInstances { get; init; } = 500_000;

    /// <summary>
    /// Gets how many pixels of embedded raster pictures one document may ask to have decoded: the width times the height of each
    /// distinct <c>data:</c> picture (the same data used by many elements is one picture), counted again for every further size
    /// it is drawn at; a picture an <c>feImage</c> enlarges counts at the enlarged size. Nested SVG images and color-glyph bitmaps
    /// share the total. It bounds both the decoding work and the memory the decoded pictures hold (4 bytes a pixel). A document
    /// past it fails with <see cref="ImageLimitException"/> before any picture is decoded. Default 268,435,456 (2^28).
    /// </summary>
    public long MaxTotalImagePixels { get; init; } = 1L << 28;

    // Small renders may paint this much whatever the multiple says.
    internal const long PaintFloor = 1L << 29;

    /// <summary>
    /// Gets how many times over a render may paint its own pixels. What is painted is estimated from the render tree before drawing:
    /// the box of each fill, the length times the width of each stroke (at most its box), each layer once and once more per filter
    /// primitive and merge input, masks, pattern tiles and nested documents, plus the edge work of the paths and 256 per shape.
    /// The allowance is this multiple of the pixels of the whole picture at the size asked for, and never less than 2^29, so a
    /// region read gets the same answer as a whole one. A document past it fails with <see cref="ImageLimitException"/> when its
    /// pixels are first asked for (not at identify). Default 1,000.
    /// </summary>
    public int MaxPaintPasses { get; init; } = 1000;

    /// <summary>
    /// Gets how much element content one render tree may read, counting it again every time it is read: the characters of an
    /// element's attributes and properties, plus 16 per property and per element, each time the element is instantiated, walked or
    /// referred to (by <c>use</c>, markers, masks, clips, patterns, gradients and filters). This bounds the work that
    /// <see cref="MaxInstances"/> does not see: a long attribute or skipped child elements behind many <c>use</c> copies. A
    /// document past it fails with <see cref="ImageLimitException"/>. Default 268,435,456 (2^28).
    /// </summary>
    public long MaxInstancedContent { get; init; } = 1L << 28;

    /// <summary>Gets how deep <c>use</c> references may chain (a <c>use</c> of a group containing a <c>use</c> ...). Default 32.</summary>
    public int MaxReferenceDepth { get; init; } = 32;

    /// <summary>Gets how deep isolated layers (groups with <c>opacity</c>) may nest. Default 32.</summary>
    public int MaxLayerDepth { get; init; } = 32;

    /// <summary>
    /// Gets the most pixels one pattern tile is rendered with, after scaling to the output. A pattern seen larger than this is
    /// rendered at a coarser resolution (nested patterns get half of their parent's share each), not refused. Default 16 megapixels.
    /// </summary>
    public int MaxPatternTilePixels { get; init; } = 16 * 1024 * 1024;

    /// <summary>
    /// Gets how many path segments (moves, lines, curves and arcs, and the points of <c>polyline</c> and <c>polygon</c>) all the shapes of one
    /// document may hold together, nested images included. A document past this fails with <see cref="ImageLimitException"/> while the path data
    /// is read. Default 4,000,000.
    /// </summary>
    public int MaxPathSegments { get; init; } = 4_000_000;

    /// <summary>Gets the largest total size in characters of all <c>&lt;style&gt;</c> elements and <c>style</c> attributes together. Default 2 MiB.</summary>
    public int MaxCssBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>Gets how many style rules (one per selector of a selector list) the style sheets may define. Default 20,000.</summary>
    public int MaxCssRules { get; init; } = 20_000;

    /// <summary>
    /// Gets how many selector matching steps (one per simple-selector test or ancestor/sibling move, eight per declaration a matched
    /// rule applies to an element, and one per 64 characters or attributes an attribute selector has to search) the cascade may spend
    /// on one document.
    /// Honest style sheets use a small fraction of this because rules are indexed by id, class and type; a hostile one is stopped with
    /// <see cref="ImageLimitException"/>. Default 100 million.
    /// </summary>
    public long MaxCssMatchSteps { get; init; } = 100_000_000;

    /// <summary>Gets how many levels of <c>image</c> elements may nest (an SVG image that itself contains an SVG image ...). Default 3.</summary>
    public int MaxImageDepth { get; init; } = 3;

    /// <summary>Gets the largest <c>data:</c> payload of one <c>image</c> in bytes. Default 16 MiB.</summary>
    public int MaxImageBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Gets the largest total of all <c>data:</c> image payloads in one document, nested images included, in bytes. Default 64 MiB.</summary>
    public long MaxTotalImageBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// Gets the most pixels one filter may work on at once, after cutting its region to what the requested output needs plus the margin its
    /// primitives read. A filter that needs more fails with <see cref="ImageLimitException"/> before any buffer is allocated. Default 64 megapixels.
    /// </summary>
    public long MaxFilterPixels { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets the most primitives one <c>filter</c> element may have. A filter with more fails the build with <see cref="ImageLimitException"/>. Default 256.</summary>
    public int MaxFilterPrimitives { get; init; } = 256;

    /// <summary>Gets how deep filters may nest (an <c>feImage</c> that draws an element which itself has a filter ...). Default 4.</summary>
    public int MaxFilterDepth { get; init; } = 4;

    /// <summary>
    /// Gets how many characters of text one document may hold in its text elements, counted as they are read and again for every copy
    /// <c>use</c> instantiates. A document past this fails with <see cref="ImageLimitException"/> before the text is laid out. Default 1,000,000.
    /// </summary>
    public int MaxTextCharacters { get; init; } = 1_000_000;
}
