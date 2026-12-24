namespace OneImage.Pdf;

/// <summary>
/// Bounds on what one PDF may cost to draw. Each bound is checked against the value the file states, before the memory it guards is
/// allocated, and a file that exceeds one fails with <see cref="ImageLimitException"/> (or, for a single image or pattern, is skipped
/// where the PDF specification asks readers to ignore what they cannot show: see each member).
/// These apply together with the <see cref="ImageLimits"/> of the load call (pixels per frame, dimension, frames) and with the
/// <see cref="OnePdf.PdfLimits"/> that bound parsing and content interpretation.
/// </summary>
public sealed class PdfRenderLimits
{
    /// <summary>Gets the default limits.</summary>
    public static PdfRenderLimits Default { get; } = new();

    /// <summary>Gets the largest file in bytes that is read into memory. Larger files fail with <see cref="ImageLimitException"/>. Default 1 GiB.</summary>
    public long MaxFileBytes { get; init; } = 1L << 30;

    /// <summary>
    /// Gets the largest image in pixels (width times height as the file states them) that is drawn. A larger image is skipped, not
    /// decoded, and the rest of the page is still drawn (set <see cref="PdfRenderOptions.OmittedContent"/> or
    /// <see cref="PdfRenderOptions.ThrowOnOmittedContent"/> to learn of it). Default 2^26 (67 million), which holds a 600 dpi scan of an A3 sheet.
    /// </summary>
    public long MaxImagePixels { get; init; } = 1L << 26;

    /// <summary>
    /// Gets the deepest nesting of transparency groups, soft masks and pattern cells being drawn at once. Deeper content fails with
    /// <see cref="ImageLimitException"/>. Default 24.
    /// </summary>
    public int MaxNesting { get; init; } = 24;

    /// <summary>
    /// Gets the deepest stack of clips (<c>W n</c> inside <c>q</c>) that is followed. Deeper content fails with
    /// <see cref="ImageLimitException"/>. Default 4,096.
    /// </summary>
    public int MaxClipDepth { get; init; } = 4096;

    /// <summary>
    /// Gets the largest side in pixels of the picture a tiling pattern's cell is drawn into. A cell that would need more is drawn at a
    /// lower resolution, so the pattern is softer but still shown. Default 2,048.
    /// </summary>
    public int MaxPatternTileSide { get; init; } = 2048;

    /// <summary>
    /// Gets how many copies of a pattern cell are drawn into one tile picture when the cell's box is larger than its step. More
    /// copies are not drawn. Default 64.
    /// </summary>
    public int MaxPatternCopies { get; init; } = 64;

    /// <summary>
    /// Gets the largest number of pixels of finished pictures (images as drawn, possibly reduced, and pattern tiles) kept for one page
    /// so that every part of the page that needs them shares them. When the pictures of a page together exceed the budget, the one used
    /// least recently is dropped and built again if it is needed later, which costs time but not memory. The decoded samples of an
    /// image are never kept once its picture is built. This bound applies to one page, while it is drawn and afterwards;
    /// <see cref="MaxDocumentCacheBytes"/> bounds what all pages of the document keep together.
    /// A single image picture is never larger than half the budget (at least 1,048,576 pixels): one that the page would show larger is
    /// built at that size, so it is a little softer but is decoded once and shared by every part of the page, instead of being decoded
    /// again for each 128-pixel cell that touches it. Pages whose images are shown below that size are not changed. Default 2^26.
    /// </summary>
    public long MaxCachedPixels { get; init; } = 1L << 26;

    /// <summary>
    /// Gets how many bytes one loaded document may keep between draws, so that drawing a page again costs no interpreting or image
    /// decoding. A quarter of it (at least 4 MiB, at most 64 MiB) goes to OnePDF's cache of parsed objects and decoded streams, which
    /// includes the samples of images stored without a picture codec; the rest is for the pages, each of which keeps its drawing commands
    /// (their size is estimated), its image pictures (4 bytes a pixel, at most <see cref="MaxCachedPixels"/> pixels of them and of
    /// pattern tiles for one page), its pattern tiles and its shading tables. Over the limit, the pages drawn longest ago are dropped,
    /// each as a whole; a dropped page is rebuilt when drawn again and gives the same pixels. The page drawn last is kept even when it
    /// alone is over the limit (so drawing it region by region does not rebuild it for every region), and so are pages being drawn at
    /// that moment, so the total can exceed the limit by those. The limit never changes pixels. Fonts and the file's own bytes are not
    /// counted. <see cref="ImageFrame.ReleaseDecodedPixels"/> drops one page at once, <see cref="Image.ReleaseDecodedPixels"/> all of
    /// them. Default 2^27 (128 MiB).
    /// </summary>
    public long MaxDocumentCacheBytes { get; init; } = 1L << 27;

    /// <summary>The share of <see cref="MaxDocumentCacheBytes"/> that OnePDF's document cache gets.</summary>
    internal long ParsedCacheBytes => Math.Clamp(MaxDocumentCacheBytes / 4, 4L << 20, 64L << 20);

    /// <summary>The rest of <see cref="MaxDocumentCacheBytes"/>, for what the pages keep.</summary>
    internal long PageCacheBytes => Math.Max(0, MaxDocumentCacheBytes - ParsedCacheBytes);

    /// <summary>
    /// Gets the largest number of image pixels that one read of a page (a whole render or a region) may decode in total. An image is
    /// counted each time it is decoded: once when it is shared by all its draws, and again whenever a picture dropped to stay
    /// within <see cref="MaxCachedPixels"/> is rebuilt. The count belongs to the read, so reads running at the same time do not share it. A read that goes past the limit fails with <see cref="ImageLimitException"/>, which
    /// stops a small file that shows thousands of large images from costing minutes of decoding. The decoded samples are released after
    /// each picture is built, so this bounds time; memory is bounded separately by <see cref="MaxCachedPixels"/> and
    /// <see cref="MaxImagePixels"/>. Default 2^29 (about 537 million pixels, for example 44 photographs of 12 megapixels on one page).
    /// </summary>
    public long MaxDecodedImagePixels { get; init; } = 1L << 29;

    /// <summary>
    /// Gets the longest <c>/Filter</c> chain a stream may name. The page's content streams and the form and image XObjects reachable
    /// from its resources are checked before the page is interpreted; a page with a longer chain fails with
    /// <see cref="ImageLimitException"/>. Real files use one to four filters. Decoding a chain costs time and allocation that grow faster
    /// than its length, so a short file naming a filter 100,000 times would otherwise keep the reader busy for minutes. Default 16.
    /// </summary>
    public int MaxFilterChain { get; init; } = 16;

    /// <summary>
    /// Gets how many times over a page may paint its own pixels: the area of everything drawn (shapes, images, patterns, shadings
    /// and layers, with a charge for long paths, clips and calculator shadings), added up, may be at most this many times the pixels
    /// of the render, and never has to be less than 2^29 pixels. It is counted before anything is drawn, so that a small file
    /// painting the same place thousands of times fails at once with <see cref="ImageLimitException"/>. Ordinary pages paint their
    /// pixels a few times. Default 1,000.
    /// </summary>
    public int MaxPaintPasses { get; init; } = 1000;
}
