namespace OneImage.Text.Fonts;

/// <summary>A picture for one glyph: the compressed image (PNG, JPEG or TIFF) and where it sits relative to the glyph origin at its strike's size.</summary>
/// <param name="Data">The image file.</param>
/// <param name="PixelsPerEm">The size, in pixels per em, the picture was drawn for.</param>
/// <param name="Left">The distance from the glyph origin to the picture's left edge, in picture pixels.</param>
/// <param name="Anchor">The height of the picture's top edge (<paramref name="AnchorIsTop"/>) or bottom edge above the baseline, in picture pixels.</param>
/// <param name="AnchorIsTop">Whether <paramref name="Anchor"/> is the top edge (CBDT bearings) rather than the bottom edge (sbix offsets).</param>
/// <param name="BoundsRelative">Whether <paramref name="Left"/> and <paramref name="Anchor"/> are offsets from the lower left corner of the glyph's outline (sbix) instead of from its origin.</param>
internal readonly record struct BitmapGlyph(ReadOnlyMemory<byte> Data, int PixelsPerEm, float Left, float Anchor, bool AnchorIsTop, bool BoundsRelative);

/// <summary>
/// Color bitmap glyphs: Google's CBLC/CBDT tables and Apple's sbix table. Lookups are bounds-checked against the table and return false for a
/// glyph without a picture or a damaged record; the picture itself is decoded by the caller.
/// </summary>
internal sealed class BitmapGlyphs
{
    private const int MaxStrikes = 256;

    private readonly ReadOnlyMemory<byte> _cblc;
    private readonly ReadOnlyMemory<byte> _cbdt;
    private readonly ReadOnlyMemory<byte> _sbix;
    private readonly int _glyphCount;
    private readonly (int Ppem, int Offset)[] _strikes;

    private BitmapGlyphs(ReadOnlyMemory<byte> cblc, ReadOnlyMemory<byte> cbdt, ReadOnlyMemory<byte> sbix, int glyphCount, (int, int)[] strikes)
    {
        _cblc = cblc;
        _cbdt = cbdt;
        _sbix = sbix;
        _glyphCount = glyphCount;
        _strikes = strikes;
    }

    /// <summary>Reads the strike lists of the tables a face has; null when it has no usable bitmap table.</summary>
    public static BitmapGlyphs? TryCreate(ReadOnlyMemory<byte> cblc, ReadOnlyMemory<byte> cbdt, ReadOnlyMemory<byte> sbix, int glyphCount)
    {
        try
        {
            if (cblc.Length >= 8 && cbdt.Length >= 4)
            {
                ReadOnlySpan<byte> t = cblc.Span;
                uint n = Be.U32(t, 4);
                if (n == 0 || n > MaxStrikes || 8L + (48L * n) > t.Length)
                {
                    return null;
                }

                var strikes = new (int, int)[n];
                for (int i = 0; i < n; i++)
                {
                    int at = 8 + (48 * i);
                    strikes[i] = (Be.U8(t, at + 45), at);
                }

                return new BitmapGlyphs(cblc, cbdt, default, glyphCount, strikes);
            }

            if (sbix.Length >= 8)
            {
                ReadOnlySpan<byte> t = sbix.Span;
                uint n = Be.U32(t, 4);
                if (n == 0 || n > MaxStrikes || 8L + (4L * n) > t.Length)
                {
                    return null;
                }

                var strikes = new (int, int)[n];
                for (int i = 0; i < n; i++)
                {
                    uint offset = Be.U32(t, 8 + (4 * i));
                    if (offset > t.Length)
                    {
                        return null;
                    }

                    strikes[i] = (Be.U16(t, (int)offset), (int)offset);
                }

                return new BitmapGlyphs(default, default, sbix, glyphCount, strikes);
            }
        }
        catch (FontFormatException)
        {
        }

        return null;
    }

    /// <summary>
    /// Finds the picture of a glyph in the largest strike that has one, so a picture is scaled down to the size it is drawn at.
    /// </summary>
    public bool TryGet(int glyph, out BitmapGlyph result)
    {
        result = default;
        int[] order = Order();
        foreach (int s in order)
        {
            try
            {
                if (_sbix.Length > 0 ? TrySbix(_strikes[s].Offset, _strikes[s].Ppem, glyph, 0, out result) : TryCbdt(_strikes[s].Offset, glyph, out result))
                {
                    return true;
                }
            }
            catch (FontFormatException)
            {
                // A damaged record: this glyph has no picture in this strike.
            }
        }

        return false;
    }

    // The largest strike first, then the smaller ones in descending order: a picture is always scaled down, never up, and the reference
    // renderers this is compared against pick the largest strike of the font whatever the size.
    private int[] Order()
    {
        var idx = new int[_strikes.Length];
        for (int i = 0; i < idx.Length; i++)
        {
            idx[i] = i;
        }

        Array.Sort(idx, (a, b) =>
        {
            int c = _strikes[b].Ppem.CompareTo(_strikes[a].Ppem);
            return c != 0 ? c : a.CompareTo(b);
        });
        return idx;
    }

    // sbix: strike = ppem u16, ppi u16, glyphDataOffset u32 [numGlyphs + 1]; a record = originOffsetX i16, originOffsetY i16, graphicType tag, data.
    private bool TrySbix(int strikeOffset, int ppem, int glyph, int depth, out BitmapGlyph result)
    {
        result = default;
        ReadOnlySpan<byte> t = _sbix.Span;
        if (glyph < 0 || glyph >= _glyphCount || depth > 4)
        {
            return false;
        }

        uint start = Be.U32(t, strikeOffset + 4 + (4 * glyph));
        uint end = Be.U32(t, strikeOffset + 8 + (4 * glyph));
        if (end < start + 8 || end - start < 8)
        {
            return false;
        }

        ReadOnlySpan<byte> record = Be.Slice(t, (long)strikeOffset + start, end - start);
        uint type = Be.U32(record, 4);
        if (type == Be.Tag("dupe"))
        {
            return record.Length >= 10 && TrySbix(strikeOffset, ppem, Be.U16(record, 8), depth + 1, out result);
        }

        if (type is not (0x706E6720u or 0x6A706720u or 0x74696666u))
        {
            // png , jpg and tiff are the picture types; anything else (a PDF, a mask) is not drawn.
            return false;
        }

        result = new BitmapGlyph(_sbix.Slice((int)((long)strikeOffset + start + 8), (int)(end - start - 8)), ppem, Be.I16(record, 0), Be.I16(record, 2), false, true);
        return true;
    }

    // CBLC: header, then BitmapSize records of 48 bytes; each points at an array of index subtables that locate a glyph's data in CBDT.
    private bool TryCbdt(int sizeRecord, int glyph, out BitmapGlyph result)
    {
        result = default;
        ReadOnlySpan<byte> t = _cblc.Span;
        if ((uint)glyph > 0xFFFF)
        {
            return false;
        }

        uint arrayOffset = Be.U32(t, sizeRecord);
        uint subtables = Be.U32(t, sizeRecord + 8);
        int ppem = Be.U8(t, sizeRecord + 45);
        if (subtables > 65536)
        {
            return false;
        }

        for (uint i = 0; i < subtables; i++)
        {
            long entry = arrayOffset + (8L * i);
            int first = Be.U16(t, (int)entry);
            int last = Be.U16(t, (int)entry + 2);
            if (glyph < first || glyph > last)
            {
                continue;
            }

            long sub = arrayOffset + (long)Be.U32(t, (int)entry + 4);
            int format = Be.U16(t, (int)sub);
            int imageFormat = Be.U16(t, (int)sub + 2);
            uint dataOffset = Be.U32(t, (int)sub + 4);
            int k = glyph - first;
            long at;
            long length = -1;
            ReadOnlySpan<byte> bigMetrics = default;
            switch (format)
            {
                case 1:
                    at = dataOffset + Be.U32(t, (int)sub + 8 + (4 * k));
                    length = Be.U32(t, (int)sub + 12 + (4 * k)) - (long)Be.U32(t, (int)sub + 8 + (4 * k));
                    break;
                case 3:
                    at = dataOffset + (long)Be.U16(t, (int)sub + 8 + (2 * k));
                    length = Be.U16(t, (int)sub + 10 + (2 * k)) - (long)Be.U16(t, (int)sub + 8 + (2 * k));
                    break;
                case 2:
                {
                    uint size = Be.U32(t, (int)sub + 8);
                    at = dataOffset + (k * (long)size);
                    length = size;
                    bigMetrics = Be.Slice(t, sub + 12, 8);
                    break;
                }

                case 4:
                {
                    uint pairs = Be.U32(t, (int)sub + 8);
                    if (pairs > 65536)
                    {
                        continue;
                    }

                    bool found = false;
                    at = 0;
                    for (uint p = 0; p < pairs; p++)
                    {
                        if (Be.U16(t, (int)sub + 12 + (int)(4 * p)) == glyph)
                        {
                            at = dataOffset + (long)Be.U16(t, (int)sub + 14 + (int)(4 * p));
                            length = Be.U16(t, (int)sub + 18 + (int)(4 * p)) - (long)Be.U16(t, (int)sub + 14 + (int)(4 * p));
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        continue;
                    }

                    break;
                }

                case 5:
                {
                    uint size = Be.U32(t, (int)sub + 8);
                    bigMetrics = Be.Slice(t, sub + 12, 8);
                    uint count = Be.U32(t, (int)sub + 20);
                    if (count > 65536)
                    {
                        continue;
                    }

                    int slot = -1;
                    for (int p = 0; p < count; p++)
                    {
                        if (Be.U16(t, (int)sub + 24 + (2 * p)) == glyph)
                        {
                            slot = p;
                            break;
                        }
                    }

                    if (slot < 0)
                    {
                        continue;
                    }

                    at = dataOffset + (slot * (long)size);
                    length = size;
                    break;
                }

                default:
                    continue;
            }

            if (length < 4 || at < 0)
            {
                continue;
            }

            ReadOnlySpan<byte> d = _cbdt.Span;
            ReadOnlySpan<byte> record = Be.Slice(d, at, length);
            int metrics;
            int bearingX;
            int bearingY;
            switch (imageFormat)
            {
                case 17:
                    bearingX = Be.I8(record, 2);
                    bearingY = Be.I8(record, 3);
                    metrics = 5;
                    break;
                case 18:
                    bearingX = Be.I8(record, 2);
                    bearingY = Be.I8(record, 3);
                    metrics = 8;
                    break;
                case 19:
                    if (bigMetrics.Length < 8)
                    {
                        continue;
                    }

                    bearingX = Be.I8(bigMetrics, 2);
                    bearingY = Be.I8(bigMetrics, 3);
                    metrics = 0;
                    break;
                default:
                    // Formats 1, 2, 5, 6, 7 and 8/9 hold uncompressed or composite bitmaps; only the PNG formats are drawn.
                    continue;
            }

            uint dataLength = Be.U32(record, metrics);
            if (dataLength > record.Length - metrics - 4)
            {
                continue;
            }

            result = new BitmapGlyph(_cbdt.Slice((int)at + metrics + 4, (int)dataLength), ppem, bearingX, bearingY, true, false);
            return true;
        }

        return false;
    }
}
