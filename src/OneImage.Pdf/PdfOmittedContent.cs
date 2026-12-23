namespace OneImage.Pdf;

/// <summary>Why an image of a PDF page was left out, or drawn incompletely.</summary>
public enum PdfOmittedReason
{
    /// <summary>
    /// The image is over a limit and is not drawn: <see cref="PdfRenderLimits.MaxImagePixels"/>, a limit of
    /// <see cref="PdfRenderOptions.DocumentLimits"/> (image pixels, decoded stream size, expansion ratio), or the
    /// <see cref="ImageLimits.Default"/> bounds of this package's JPEG, JPEG 2000 and JBIG2 decoders.
    /// </summary>
    OverImageLimit,

    /// <summary>
    /// The image is not drawn because it cannot be decoded: its decoder rejected the data (a damaged or truncated JPEG, a damaged JPEG 2000
    /// or JBIG2 stream, or a variant the decoder does not support), or its dictionary has no usable size or color space.
    /// </summary>
    Damaged,

    /// <summary>
    /// The image is not drawn because no decoder exists for its filter: an unknown filter, or <see cref="PdfImageCodecs.Jpx"/> or
    /// <see cref="PdfImageCodecs.Jbig2"/> set to <see langword="null"/>.
    /// </summary>
    NoDecoder,

    /// <summary>
    /// The image is drawn, but something of it is missing or wrong: a Flate, LZW, CCITT, run-length or ASCII stream was damaged or cut
    /// short and only what could be read is shown, the data holds fewer samples than the image declares (the rest read as zero), or its
    /// soft mask or stencil mask could not be decoded and is ignored. These filters never make an image <see cref="Damaged"/>: even when
    /// nothing at all could be read, the image is drawn (typically as a solid block) and reported here.
    /// <para>
    /// Detection relies on the diagnostics of the PDF reader, so it is not exhaustive: a stream that decodes to the full size with a wrong
    /// or missing checksum or end marker is not reported, and nothing is reported once a document has produced more than 10,000
    /// diagnostics.
    /// </para>
    /// </summary>
    PartiallyDecoded,
}

/// <summary>One image that was left out of a page, or drawn incompletely.</summary>
/// <param name="PageIndex">The zero-based index of the page in the document (not in the range selected by <see cref="PdfRenderOptions.FirstPage"/>).</param>
/// <param name="Reason">Why.</param>
/// <param name="Filter">
/// The image's filter under its full name, for example <c>DCTDecode</c> or <c>CCITTFaxDecode</c>; the last one of a chain, or the one that
/// could not be decoded. Empty for an unfiltered image.
/// </param>
/// <param name="Width">The width the image dictionary declares, or 0 when it declares none.</param>
/// <param name="Height">The height the image dictionary declares, or 0 when it declares none.</param>
/// <param name="ObjectNumber">The object number of the image XObject, or 0 for an inline image.</param>
/// <param name="Message">Detail in plain English. The wording may change between versions.</param>
public sealed record PdfOmittedContent(
    int PageIndex,
    PdfOmittedReason Reason,
    string Filter,
    int Width,
    int Height,
    int ObjectNumber,
    string Message);

/// <summary>
/// Collects the images left out of PDF pages: create one and pass it in <see cref="PdfRenderOptions.OmittedContent"/>. It fills while pixels
/// are rendered (<c>Save</c>, <c>CopyPixelsTo</c>, a region read and so on), not at load, and only with images the rendered area draws.
/// <para>
/// An image is recorded once per page of a loaded image, however many tiles, pattern cells or regions touch it (at most 4,096 images per
/// page). Entries are never removed, and every image loaded with the same <see cref="PdfFormat"/> adds to the same log, so use one log (and
/// one format) per document to tell documents apart. All members are safe to use from several threads.
/// </para>
/// </summary>
public sealed class PdfOmittedContentLog
{
    private readonly object _gate = new();
    private readonly List<PdfOmittedContent> _items = new();

    /// <summary>Gets a snapshot of the entries, ordered by page and, within a page, in the order first seen. Empty until something is left out.</summary>
    public IReadOnlyList<PdfOmittedContent> Items
    {
        get
        {
            lock (_gate)
            {
                // OrderBy is stable, so entries of one page keep the order they were added in.
                return _items.OrderBy(i => i.PageIndex).ToArray();
            }
        }
    }

    /// <summary>Gets whether anything has been recorded.</summary>
    public bool HasItems
    {
        get
        {
            lock (_gate)
            {
                return _items.Count > 0;
            }
        }
    }

    /// <summary>Returns a snapshot of the entries of one page, in the order first seen.</summary>
    /// <param name="pageIndex">The zero-based index of the page in the document.</param>
    /// <returns>The entries; empty when nothing was recorded for the page, including for an index the document does not have.</returns>
    public IReadOnlyList<PdfOmittedContent> ForPage(int pageIndex)
    {
        lock (_gate)
        {
            return _items.Where(i => i.PageIndex == pageIndex).ToArray();
        }
    }

    internal void Add(PdfOmittedContent item)
    {
        lock (_gate)
        {
            _items.Add(item);
        }
    }
}
