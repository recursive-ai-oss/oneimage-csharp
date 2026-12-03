namespace OneImage.Text.Fonts;

/// <summary>
/// The SVG table (OpenType SVG glyphs): a list of documents, each covering a range of glyph ids. The documents are returned as stored (plain or
/// gzip); rendering them is the SVG package's job.
/// </summary>
internal sealed class OpenTypeSvgGlyphs
{
    private const int MaxDocuments = 1 << 17;

    private readonly ReadOnlyMemory<byte> _table;
    private readonly long _list;
    private readonly int _count;

    private OpenTypeSvgGlyphs(ReadOnlyMemory<byte> table, long list, int count)
    {
        _table = table;
        _list = list;
        _count = count;
    }

    /// <summary>Reads the table header; null when the table is missing or its document list is damaged.</summary>
    public static OpenTypeSvgGlyphs? TryCreate(ReadOnlyMemory<byte> table)
    {
        try
        {
            ReadOnlySpan<byte> t = table.Span;
            if (t.Length < 10 || Be.U16(t, 0) != 0)
            {
                return null;
            }

            uint list = Be.U32(t, 2);
            int count = Be.U16(t, (int)list);
            if (count == 0 || count > MaxDocuments || list + 2 + (12L * count) > t.Length)
            {
                return null;
            }

            return new OpenTypeSvgGlyphs(table, list, count);
        }
        catch (FontFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Finds the document that holds a glyph: its bytes (an SVG file, possibly gzip) and the id of the glyph's element, <c>glyph</c> plus the
    /// glyph id. Documents are sorted by glyph id, so this is a binary search. Returns false when the glyph has no document.
    /// </summary>
    public bool TryGet(int glyph, out ReadOnlyMemory<byte> document, out int documentKey)
    {
        document = default;
        documentKey = 0;
        try
        {
            ReadOnlySpan<byte> t = _table.Span;
            int lo = 0;
            int hi = _count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                long entry = _list + 2 + (12L * mid);
                int start = Be.U16(t, (int)entry);
                int end = Be.U16(t, (int)entry + 2);
                if (glyph < start)
                {
                    hi = mid - 1;
                }
                else if (glyph > end)
                {
                    lo = mid + 1;
                }
                else
                {
                    uint offset = Be.U32(t, (int)entry + 4);
                    uint length = Be.U32(t, (int)entry + 8);
                    ReadOnlySpan<byte> doc = Be.Slice(t, _list + offset, length);
                    if (doc.IsEmpty)
                    {
                        return false;
                    }

                    document = _table.Slice((int)(_list + offset), (int)length);
                    documentKey = (int)(_list + offset);
                    return true;
                }
            }
        }
        catch (FontFormatException)
        {
        }

        return false;
    }
}
